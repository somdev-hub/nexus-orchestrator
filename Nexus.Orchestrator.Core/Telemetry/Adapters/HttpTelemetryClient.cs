using System.Net;

namespace Nexus.Orchestrator.Core.Telemetry.Adapters;

/// <summary>Response from a telemetry probe. Created for every scrape, success or not.</summary>
public sealed record HttpTelemetryPayload(HttpStatusCode StatusCode, string Body)
{
    public bool IsSuccess => (int)StatusCode is >= 200 and < 300;

    public bool IsNotFound => StatusCode == HttpStatusCode.NotFound;
}

/// <summary>
/// One connection-pooled <see cref="HttpClient"/> for every telemetry probe. The shared client has
/// no timeout of its own; each request uses the service's <c>timeoutSeconds</c>, so one slow
/// service cannot delay the next service in the poller loop.
/// </summary>
internal static class HttpTelemetryClient
{
    private static readonly HttpClient Client = CreateClient();

    public static async Task<HttpTelemetryPayload?> GetAsync(
        string url,
        TelemetryDefinition definition,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        foreach (var header in definition.Headers)
        {
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(definition.Timeout);

        try
        {
            using var response = await Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);

            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return new HttpTelemetryPayload(response.StatusCode, body);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(2)
        };

        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }
}
