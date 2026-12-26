using System.Net;
using Overseer.Server.Integration.Machines;

namespace Overseer.OctoPrint.IntegrationTests;

/// <summary>
/// Covers client-cache rotation in <see cref="OctoPrintApiClient"/>: concurrent first requests must not
/// dispose each other's client, and a failed replacement must not leave a disposed client cached.
///
/// Behaviour is observed through the handlers the factory hands out. <see cref="HttpClient"/> disposes
/// its handler, so a disposed handler means the client was retired.
/// </summary>
public class OctoPrintApiClientCacheTests
{
  sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
  {
    public bool Disposed { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      send(request, cancellationToken);

    protected override void Dispose(bool disposing)
    {
      if (disposing)
        Disposed = true;

      base.Dispose(disposing);
    }
  }

  sealed class TestApiClient(Func<string?, HttpClient> factory) : OctoPrintApiClient(factory)
  {
    public void SetMachine(OctoPrintMachine machine) => Machine = machine;

    public Task SendRequest(CancellationToken cancellationToken = default) =>
      Send("api/version", "GET", cancellationToken: cancellationToken);
  }

  static OctoPrintMachine MakeMachine(string? certificate = null) =>
    new() { Id = 1, Url = "http://printer.local", ApiKey = "key", ClientCertificate = certificate };

  static HttpClient OkClient(List<RecordingHandler> handlers)
  {
    var handler = new RecordingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
    handlers.Add(handler);
    return new HttpClient(handler);
  }

  [Fact]
  public async Task Concurrent_first_requests_share_one_client_instead_of_disposing_each_ones()
  {
    // With an empty cache and no certificate, both callers used to pass the cache check; the second then
    // disposed the client it had just handed to the first, cancelling its request.
    var handlers = new List<RecordingHandler>();
    var created = 0;
    var inFlight = 0;
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    var api = new TestApiClient(_ =>
    {
      Interlocked.Increment(ref created);
      var handler = new RecordingHandler(async (_, ct) =>
      {
        Interlocked.Increment(ref inFlight);
        try
        {
          await gate.Task.WaitAsync(ct);
          return new HttpResponseMessage(HttpStatusCode.OK);
        }
        finally
        {
          Interlocked.Decrement(ref inFlight);
        }
      });
      lock (handlers)
        handlers.Add(handler);
      return new HttpClient(handler);
    });
    api.SetMachine(MakeMachine());

    var first = api.SendRequest();
    var second = api.SendRequest();

    Assert.Equal(1, Volatile.Read(ref created));
    Assert.Equal(2, Volatile.Read(ref inFlight));

    gate.SetResult();

    // Neither send may surface ObjectDisposedException.
    await first;
    await second;

    Assert.Equal(1, Volatile.Read(ref created));
    Assert.All(handlers, h => Assert.False(h.Disposed));
  }

  [Fact]
  public async Task A_failed_replacement_leaves_the_cache_retryable()
  {
    // The certificate changed and building the replacement threw. The old code kept the disposed client
    // cached while recording the new thumbprint as satisfied, so every later request was handed the
    // disposed client and polling never recovered after the factory recovered.
    var handlers = new List<RecordingHandler>();
    var failNext = false;

    var api = new TestApiClient(_ =>
    {
      if (failNext)
        throw new InvalidOperationException("certificate store unavailable");

      return OkClient(handlers);
    });

    api.SetMachine(MakeMachine());
    await api.SendRequest();
    Assert.Single(handlers);

    // Point at a certificate, forcing a replacement whose creation fails.
    failNext = true;
    api.SetMachine(MakeMachine("ABCDEF"));
    await Assert.ThrowsAsync<InvalidOperationException>(() => api.SendRequest());

    // The factory recovers; polling must succeed rather than reuse a disposed client.
    failNext = false;
    await api.SendRequest();

    Assert.Equal(2, handlers.Count);
    Assert.True(handlers[0].Disposed);
    Assert.False(handlers[1].Disposed);
  }

  [Fact]
  public async Task A_certificate_change_replaces_the_client_once()
  {
    var handlers = new List<RecordingHandler>();
    var api = new TestApiClient(_ => OkClient(handlers));

    api.SetMachine(MakeMachine());
    await api.SendRequest();
    await api.SendRequest();
    Assert.Single(handlers);

    api.SetMachine(MakeMachine("ABCDEF"));
    await api.SendRequest();
    Assert.Equal(2, handlers.Count);

    // Unchanged certificate must reuse the client.
    await api.SendRequest();
    Assert.Equal(2, handlers.Count);
  }

  [Fact]
  public async Task Dispose_disposes_the_cached_client_and_is_idempotent()
  {
    var handlers = new List<RecordingHandler>();
    var api = new TestApiClient(_ => OkClient(handlers));
    api.SetMachine(MakeMachine());

    await api.SendRequest();
    Assert.Single(handlers);

    api.Dispose();
    api.Dispose();

    Assert.True(handlers[0].Disposed);
  }
}
