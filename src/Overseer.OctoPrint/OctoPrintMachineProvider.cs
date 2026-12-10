using System.Diagnostics;
using log4net;
using System.Timers;
using Overseer.OctoPrint.Models;
using Overseer.Server.Integration.Machines;
using Timer = System.Timers.Timer;

namespace Overseer.OctoPrint;

public sealed class OctoPrintMachineProvider(Func<HttpClient> httpClientFactory)
  : OctoPrintApiClient(httpClientFactory),
    IMachineProvider
{
  static readonly ILog Log = LogManager.GetLogger(typeof(OctoPrintMachineProvider));

  const int MaxExceptionCount = 5;

  const int ExceptionTimeout = 2;

  readonly Stopwatch _stopwatch = new();

  readonly SemaphoreSlim _pollSemaphore = new(1, 1);

  Timer? _timer;

  IMachineStatusSink? _sink;

  int _exceptionCount;

  bool _stopped = true;

  public string MachineType => "OctoPrint";

  public async ValueTask PauseJobAsync(CancellationToken cancellationToken = default) =>
    await Send("api/job", method: "POST", body: new { command = "pause", action = "pause" });

  public async ValueTask ResumeJobAsync(CancellationToken cancellationToken = default) =>
    await Send("api/job", method: "POST", body: new { command = "pause", action = "resume" });

  public async ValueTask CancelJobAsync(CancellationToken cancellationToken = default) =>
    await Send("api/job", method: "POST", body: new { command = "cancel" });

  public ValueTask StartAsync(Machine machine, int intervalMs, IMachineStatusSink sink, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(machine);
    ArgumentNullException.ThrowIfNull(sink);

    Machine = machine as OctoPrintMachine ?? new OctoPrintMachine(machine);
    _sink = sink;

    StopTimer();
    _timer = new Timer(intervalMs) { AutoReset = true };
    _timer.Elapsed += OnTimerElapsed;
    _timer.Start();

    _stopped = false;
    _ = SafePollAsync();

    return ValueTask.CompletedTask;
  }

  public ValueTask StopAsync(CancellationToken cancellationToken = default)
  {
    if (_stopped)
      return ValueTask.CompletedTask;

    _stopped = true;
    StopTimer();
    _sink = null;
    return ValueTask.CompletedTask;
  }

  void OnTimerElapsed(object? sender, ElapsedEventArgs e)
  {
    // The timer callback is the one place an exception could still reach the host, so contain it.
    _ = SafePollAsync();
  }

  async Task SafePollAsync()
  {
    try
    {
      await Poll();
    }
    catch (Exception ex)
    {
      Log.Error("OctoPrint poll failed", ex);
    }
  }

  void StopTimer()
  {
    if (_timer is null)
      return;

    _timer.Elapsed -= OnTimerElapsed;
    _timer.Dispose();
    _timer = null;
  }

  async Task Poll()
  {
    if (Machine is null)
      return;

    if (!await _pollSemaphore.WaitAsync(0))
      return;

    try
    {
      if (_stopwatch.IsRunning && _stopwatch.Elapsed.TotalMinutes < ExceptionTimeout)
      {
        await PublishAsync(new MachineStatus { MachineId = Machine.Id });
        return;
      }

      try
      {
        var printerStatus = await Retrieve<Status>("api/printer");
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
          var jobStatus = await Retrieve<Job>("api/job");
          status = status with
          {
            ElapsedJobTime = jobStatus.Progress?.PrintTime ?? 0,
            EstimatedTimeRemaining = jobStatus.Progress?.PrintTimeLeft ?? 0,
            Progress = Math.Round(jobStatus.Progress?.Completion ?? 0, 1),
          };
        }

        _exceptionCount = 0;
        _stopwatch.Stop();

        await PublishAsync(status);
      }
      catch (Exception ex)
      {
        if (++_exceptionCount >= MaxExceptionCount)
        {
          _stopwatch.Restart();
          Log.Error("Max consecutive failure count reached, throttling updates", ex);
        }

        await PublishAsync(new MachineStatus { MachineId = Machine.Id });
      }
    }
    finally
    {
      _pollSemaphore.Release();
    }
  }

  async Task PublishAsync(MachineStatus status)
  {
    var sink = _sink;
    if (sink is null)
      return;

    try
    {
      await sink.PublishAsync(status);
    }
    catch
    {
      // A failed publish must not break polling; the next tick re-emits.
    }
  }

  public override void Dispose()
  {
    StopTimer();
    _pollSemaphore.Dispose();
    base.Dispose();
  }

  public async ValueTask DisposeAsync()
  {
    await StopAsync();
    Dispose();
  }
}
