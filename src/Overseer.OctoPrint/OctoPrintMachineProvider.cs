using System.Diagnostics;
using Overseer.OctoPrint.Models;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Machines;

namespace Overseer.OctoPrint;

public sealed class OctoPrintMachineProvider(Func<HttpClient> httpClientFactory, IPluginLogger log)
  : OctoPrintApiClient(httpClientFactory),
    IMachineProvider
{
  readonly IPluginLogger _log = log;

  const int MaxExceptionCount = 5;

  const int ExceptionTimeout = 2;

  readonly Stopwatch _stopwatch = new();

  readonly object _gate = new();

  IMachineStatusSink? _sink;

  CancellationTokenSource? _loopCts;

  Task _loopTask = Task.CompletedTask;

  int _exceptionCount;

  bool _stopped = true;

  public string MachineType => "OctoPrint";

  public async ValueTask PauseJobAsync(CancellationToken cancellationToken = default) =>
    await Send("api/job", method: "POST", body: new { command = "pause", action = "pause" }, cancellationToken: cancellationToken);

  public async ValueTask ResumeJobAsync(CancellationToken cancellationToken = default) =>
    await Send("api/job", method: "POST", body: new { command = "pause", action = "resume" }, cancellationToken: cancellationToken);

  public async ValueTask CancelJobAsync(CancellationToken cancellationToken = default) =>
    await Send("api/job", method: "POST", body: new { command = "cancel" }, cancellationToken: cancellationToken);

  public async ValueTask StartAsync(
    Machine machine,
    int intervalMs,
    IMachineStatusSink sink,
    CancellationToken cancellationToken = default
  )
  {
    ArgumentNullException.ThrowIfNull(machine);
    ArgumentNullException.ThrowIfNull(sink);

    // Drain whatever the previous run left behind before touching state, so a cancelled start can
    // never leave background work running.
    await StopAsync(cancellationToken);
    cancellationToken.ThrowIfCancellationRequested();

    Machine = machine as OctoPrintMachine ?? new OctoPrintMachine(machine);

    var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

    lock (_gate)
    {
      _sink = sink;
      _loopCts = loopCts;
      _stopped = false;
      _loopTask = PollLoopAsync(intervalMs, loopCts.Token);
    }
  }

  public async ValueTask StopAsync(CancellationToken cancellationToken = default)
  {
    CancellationTokenSource? loopCts;
    Task loopTask;

    lock (_gate)
    {
      if (_stopped)
        return;

      _stopped = true;
      loopCts = _loopCts;
      _loopCts = null;
      loopTask = _loopTask;
      _loopTask = Task.CompletedTask;
      _sink = null;
    }

    // Cancel first so an in-flight request or sink publication abandons, then await the loop so no
    // publication can outlive shutdown.
    loopCts?.Cancel();

    try
    {
      await loopTask.ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
    }
    catch (Exception ex)
    {
      _log.Error("OctoPrint polling loop did not complete cleanly during shutdown", ex);
    }
    finally
    {
      loopCts?.Dispose();
    }
  }

  async Task PollLoopAsync(int intervalMs, CancellationToken cancellationToken)
  {
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(1, intervalMs)));

    // Poll immediately so the host gets a status without waiting a full interval, then keep polling
    // so an idle machine is not marked offline.
    do
    {
      try
      {
        await Poll(cancellationToken);
      }
      catch (OperationCanceledException)
      {
        throw;
      }
      catch (Exception ex)
      {
        _log.Error("OctoPrint poll failed", ex);
      }
    } while (await timer.WaitForNextTickAsync(cancellationToken));
  }

  async Task Poll(CancellationToken cancellationToken)
  {
    if (Machine is null)
      return;

    if (_stopwatch.IsRunning && _stopwatch.Elapsed.TotalMinutes < ExceptionTimeout)
    {
      await PublishAsync(new MachineStatus { MachineId = Machine.Id }, cancellationToken);
      return;
    }

    try
    {
      var printerStatus = await Retrieve<Status>("api/printer", cancellationToken: cancellationToken);
      var status = new MachineStatus { MachineId = Machine.Id };
      Machine
        .Tools.Where(t => t.ToolType == MachineToolType.Heater)
        .ToList()
        .ForEach(t =>
        {
          var key = t.Index == -1 ? "bed" : $"tool{t.Index}";
          if (printerStatus.Temperature?.TryGetValue(key, out var temp) == true)
          {
            status.Temperatures.Add(
              t.Index,
              new()
              {
                HeaterIndex = t.Index,
                Actual = temp.Actual ?? 0,
                Target = temp.Target ?? 0,
              }
            );
          }
        });

      status = status with
      {
        State = printerStatus.State?.Flags switch
        {
          { Paused: true } or { Pausing: true } => MachineState.Paused,
          { Printing: true } or { Resuming: true } => MachineState.Operational,
          _ => MachineState.Idle,
        }
      };

      if (status.State == MachineState.Operational || status.State == MachineState.Paused)
      {
        var jobStatus = await Retrieve<Job>("api/job", cancellationToken: cancellationToken);
        status = status with
        {
          ElapsedJobTime = jobStatus.Progress?.PrintTime ?? 0,
          EstimatedTimeRemaining = jobStatus.Progress?.PrintTimeLeft ?? 0,
          Progress = Math.Round(jobStatus.Progress?.Completion ?? 0, 1),
        };
      }

      _exceptionCount = 0;
      _stopwatch.Stop();

      await PublishAsync(status, cancellationToken);
    }
    catch (OperationCanceledException)
    {
      throw;
    }
    catch (Exception ex)
    {
      if (++_exceptionCount >= MaxExceptionCount)
      {
        _stopwatch.Restart();
        _log.Error("Max consecutive failure count reached, throttling updates", ex);
      }

      await PublishAsync(new MachineStatus { MachineId = Machine.Id }, cancellationToken);
    }
  }

  async Task PublishAsync(MachineStatus status, CancellationToken cancellationToken)
  {
    var sink = _sink;
    if (sink is null)
      return;

    try
    {
      await sink.PublishAsync(status, cancellationToken);
    }
    catch when (!cancellationToken.IsCancellationRequested)
    {
      // A failed publish must not break polling; the next tick re-emits.
    }
  }

  public override void Dispose()
  {
    base.Dispose();
  }

  public async ValueTask DisposeAsync()
  {
    await StopAsync();
    Dispose();
  }
}
