using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Overseer.Server.Integration.Common;

namespace Overseer.OctoPrint;

/// <summary>
/// Provides HTTP communication functionality for interacting with the OctoPrint API.
/// Handles authentication, certificate management, and request/response processing.
/// </summary>
public abstract class OctoPrintApiClient : IDisposable
{
  readonly Func<string?, HttpClient> _namedHttpClientFactory;
  readonly bool _supportsNamedClientCerts;

  // Guards the client cache. Polling and job commands reach this concurrently, so the cache check, the
  // creation of a replacement, and the retirement of the previous client must be one atomic step:
  // otherwise two callers can both miss the cache and each dispose the client the other just took.
  readonly Lock _clientLock = new();

  HttpClient? _activeHttpClient;

  // Requests currently using a client. A retired client cannot be disposed until this drains, or an
  // in-flight request would be cancelled mid-flight.
  int _clientLeases;
  readonly List<HttpClient> _retiredHttpClients = [];

  string? _lastClientCertificateThumbprint;

  X509Certificate2Collection? _clientCertificateChain;

  protected OctoPrintMachine? Machine { get; set; }

  protected OctoPrintApiClient(Func<HttpClient> httpClientFactory)
  {
    _namedHttpClientFactory = _ => httpClientFactory();
    _supportsNamedClientCerts = false;
  }

  protected OctoPrintApiClient(Func<string?, HttpClient> httpClientFactory)
  {
    _namedHttpClientFactory = httpClientFactory;
    _supportsNamedClientCerts = true;
  }

  /// <summary>
  /// Sends an HTTP request to the OctoPrint API without expecting a response body.
  /// </summary>
  protected async Task Send(
    string resource,
    string method = "GET",
    object? body = null,
    Dictionary<string, string>? query = null,
    Dictionary<string, string>? headers = null,
    CancellationToken cancellationToken = default
  )
  {
    using var response = await ExecuteRequestAsync(resource, method, body, query, headers, cancellationToken);

    if (!response.IsSuccessStatusCode)
    {
      if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        throw new OverseerException("octoprint_invalid_key");

      var content = await response.Content.ReadAsStringAsync(cancellationToken);
      throw new HttpRequestException($"Request failed with status code {(int)response.StatusCode}. Content: {content}");
    }
  }

  /// <summary>
  /// Sends an HTTP request to the OctoPrint API and deserializes the response to the specified type.
  /// </summary>
  protected async Task<T> Retrieve<T>(
    string resource,
    string method = "GET",
    object? body = null,
    Dictionary<string, string>? query = null,
    Dictionary<string, string>? headers = null,
    CancellationToken cancellationToken = default
  )
  {
    using var response = await ExecuteRequestAsync(resource, method, body, query, headers, cancellationToken);

    if (!response.IsSuccessStatusCode)
    {
      if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        throw new OverseerException("octoprint_invalid_key");

      var content = await response.Content.ReadAsStringAsync(cancellationToken);
      throw new HttpRequestException($"Request failed with status code {(int)response.StatusCode}. Content: {content}");
    }

    // Handle successful responses with no content explicitly (e.g., HTTP 204).
    if (response.StatusCode == HttpStatusCode.NoContent)
    {
      return default!;
    }

    // For other successful responses, we expect JSON; treat unexpected content types as errors.
    if (response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
    {
      var contentType = response.Content.Headers.ContentType?.ToString() ?? "<unknown>";
      throw new InvalidOperationException($"Unexpected content type: {contentType}. Expected JSON response.");
    }

    return (
      await response.Content.ReadFromJsonAsync<T>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, cancellationToken)
    )!;
  }

  /// <summary>
  /// Executes an HTTP request to the OctoPrint API with the specified parameters.
  /// </summary>
  async Task<HttpResponseMessage> ExecuteRequestAsync(
    string resource,
    string method,
    object? body,
    Dictionary<string, string>? query,
    Dictionary<string, string>? headers,
    CancellationToken cancellationToken
  )
  {
    if (Machine == null)
    {
      throw new InvalidOperationException("Machine configuration is not set.");
    }

    headers ??= [];
    headers.TryAdd("X-Api-Key", Machine.ApiKey!);

    var uri = BuildUri(resource, query);

    var httpMethod = new HttpMethod(method);
    using var request = new HttpRequestMessage(httpMethod, uri);

    if (body != null)
    {
      request.Content = JsonContent.Create(body);
    }

    foreach (var header in headers)
    {
      request.Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    // Lease the client for the duration of the send. SendAsync buffers the response content by default,
    // so once it completes the response no longer needs the client and the lease can be handed back even
    // if a certificate change has since retired that client.
    var client = AcquireHttpClient();
    try
    {
      return await client.SendAsync(request, cancellationToken);
    }
    finally
    {
      ReleaseHttpClient();
    }
  }

  /// <summary>
  /// Builds a complete URI from the base machine URL, resource path, and optional query parameters.
  /// </summary>
  Uri BuildUri(string resource, Dictionary<string, string>? query)
  {
    var uri = new Uri(new Uri(Machine!.Url!), resource);

    if (query?.Count > 0)
    {
      var queryBuilder = new StringBuilder();
      var hasQuery = uri.Query.Length > 1;
      queryBuilder.Append(uri.Query);

      foreach (var kvp in query)
      {
        if (hasQuery)
          queryBuilder.Append('&');
        else
          queryBuilder.Append('?');
        hasQuery = true;

        queryBuilder.Append(Uri.EscapeDataString(kvp.Key));
        queryBuilder.Append('=');
        queryBuilder.Append(Uri.EscapeDataString(kvp.Value));
      }

      var uriBuilder = new UriBuilder(uri) { Query = queryBuilder.ToString() };
      uri = uriBuilder.Uri;
    }

    return uri;
  }

  /// <summary>
  /// Gets an HttpClient configured with the appropriate certificate, and marks it in use for the
  /// duration of one request. Callers must pair this with <see cref="ReleaseHttpClient"/>.
  /// </summary>
  HttpClient AcquireHttpClient()
  {
    var currentThumbprint = string.IsNullOrWhiteSpace(Machine?.ClientCertificate) ? null : Machine.ClientCertificate.Trim();

    HttpClient? retired = null;
    try
    {
      lock (_clientLock)
      {
        if (_activeHttpClient != null && currentThumbprint == _lastClientCertificateThumbprint)
        {
          _clientLeases++;
          return _activeHttpClient;
        }

        // Retire rather than dispose: another request may already hold this client and be mid-send.
        // With no leases held, nothing can be, so it is freed as soon as the lock is released.
        retired = TakeRetirementLocked(_activeHttpClient);
        _activeHttpClient = null;

        // Cleared before the replacement is built. If creation throws, the cache must not keep claiming
        // the new certificate is already in use, or every retry would be handed the retired client and
        // polling could never recover after a transient factory failure.
        _lastClientCertificateThumbprint = null;

        // Assigned only after creation succeeds, so a failure leaves the cache empty and retryable.
        var replacement = CreateHttpClient(currentThumbprint);
        _activeHttpClient = replacement;
        _lastClientCertificateThumbprint = currentThumbprint;
        _clientLeases++;
        return replacement;
      }
    }
    finally
    {
      // Disposed after the lock is released, as ReleaseHttpClient does, so a slow Dispose cannot block
      // every other request. Runs even when building the replacement threw, because the retired client
      // is already out of the cache and nothing else would ever free it.
      retired?.Dispose();
    }
  }

  /// <summary>
  /// Returns a lease obtained from <see cref="AcquireHttpClient"/> and disposes any client that was
  /// waiting for the last request to finish.
  /// </summary>
  void ReleaseHttpClient()
  {
    HttpClient[] readyToDispose;
    lock (_clientLock)
    {
      if (_clientLeases > 0)
        _clientLeases--;

      // Only safe once nothing is in flight; otherwise a retired client could be disposed under an
      // active request.
      if (_clientLeases > 0 || _retiredHttpClients.Count == 0)
        return;

      readyToDispose = [.. _retiredHttpClients];
      _retiredHttpClients.Clear();
    }

    foreach (var client in readyToDispose)
    {
      // HttpClient.Dispose does not throw for a client with completed requests; nothing is actionable
      // here during a cache rotation anyway.
      client.Dispose();
    }
  }

  /// <summary>
  /// Creates a client for the given certificate thumbprint. Called while <see cref="_clientLock"/> is
  /// held, so it must not perform any I/O beyond the certificate lookup.
  /// </summary>
  HttpClient CreateHttpClient(string? currentThumbprint)
  {
    if (currentThumbprint != null)
    {
      if (_supportsNamedClientCerts)
        return _namedHttpClientFactory($"client-cert:{currentThumbprint}");

      var handler = new HttpClientHandler();
      var certs = GetClientCertificate(currentThumbprint);
      if (certs?.Count > 0)
        handler.ClientCertificates.AddRange(certs);

      // HttpClient takes ownership of the handler, so it must not be disposed here.
      return new HttpClient(handler);
    }

    return _namedHttpClientFactory(null);
  }

  /// <summary>
  /// Decides what to do with a client leaving the cache. Caller holds <see cref="_clientLock"/>.
  /// </summary>
  /// <returns>
  /// The client if it must be disposed by the caller, otherwise <see langword="null"/> when it was
  /// queued for <see cref="ReleaseHttpClient"/> to free later.
  /// </returns>
  HttpClient? TakeRetirementLocked(HttpClient? client)
  {
    if (client is null)
      return null;

    // With no leases outstanding, no request can still be mid-send, so the client is dead weight now.
    // Queueing it instead would strand it: the drain only runs from ReleaseHttpClient, and a caller that
    // retires a client and then fails to build a replacement never reaches a send, so nothing would ever
    // call ReleaseHttpClient to free it.
    if (_clientLeases == 0)
      return client;

    _retiredHttpClients.Add(client);
    return null;
  }

  /// <summary>
  /// Retrieves a client certificate from the certificate store by thumbprint.
  /// </summary>
  X509Certificate2Collection? GetClientCertificate(string? thumbprint)
  {
    if (string.IsNullOrWhiteSpace(thumbprint))
      return null;

    // Normalize thumbprint by removing spaces that are often present when copied from UI tools
    var normalizedThumbprint = thumbprint.Replace(" ", string.Empty);

    if (_clientCertificateChain?.Find(X509FindType.FindByThumbprint, normalizedThumbprint, false).Count > 0)
      return _clientCertificateChain;

    var certificateStore = new X509Store(StoreName.My, StoreLocation.CurrentUser);
    certificateStore.Open(OpenFlags.ReadOnly);

    _clientCertificateChain = certificateStore.Certificates.Find(X509FindType.FindByThumbprint, normalizedThumbprint, false);
    certificateStore.Close();

    return _clientCertificateChain;
  }

  public virtual void Dispose()
  {
    List<HttpClient> toDispose;
    lock (_clientLock)
    {
      toDispose = [.. _retiredHttpClients];
      _retiredHttpClients.Clear();

      if (_activeHttpClient is not null)
      {
        toDispose.Add(_activeHttpClient);
        _activeHttpClient = null;
      }

      _lastClientCertificateThumbprint = null;
    }

    foreach (var client in toDispose)
    {
      client.Dispose();
    }
  }
}
