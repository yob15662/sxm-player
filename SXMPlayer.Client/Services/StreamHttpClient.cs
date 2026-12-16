using Microsoft.Extensions.Logging;
using Polly;
using Polly.Retry;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace SXMPlayer;

/// <summary>
/// Raw HTTP send with the Polly resilience pipeline and the 403/404/non-OK translation.
/// Moved verbatim from <c>SiriusXMPlayer.GetHttpResponseMessage</c>/<c>ConfigureRequest</c>/
/// <c>getQueryParameters()</c>/the <c>httpRetryPipeline</c> build.
/// </summary>
public class StreamHttpClient : IStreamHttpClient
{
    private readonly APISession session;
    private readonly CancellationTokenSource tokenSource;
    private readonly ILogger<StreamHttpClient> logger;
    private readonly ResiliencePipeline<HttpResponseMessage> httpRetryPipeline;

    public StreamHttpClient(APISession session, CancellationTokenSource tokenSource, ILogger<StreamHttpClient> logger)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        this.tokenSource = tokenSource ?? throw new ArgumentNullException(nameof(tokenSource));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // Configure Polly resilience pipeline for HTTP retries
        httpRetryPipeline = new ResiliencePipelineBuilder<HttpResponseMessage>()
            .AddRetry(new RetryStrategyOptions<HttpResponseMessage>
            {
                MaxRetryAttempts = 3,
                Delay = TimeSpan.FromSeconds(10),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                    .HandleResult(response => !response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.Forbidden && response.StatusCode != System.Net.HttpStatusCode.NotFound)
                    .Handle<TaskCanceledException>(ex => ex.InnerException is TimeoutException)
                    .Handle<HttpRequestException>(),
                OnRetry = args =>
                {
                    logger.LogWarning($"HTTP request retry attempt {args.AttemptNumber} after {args.RetryDelay.TotalSeconds:F1}s delay. Outcome: {args.Outcome.Exception?.Message ?? args.Outcome.Result?.StatusCode.ToString()}");
                    return ValueTask.CompletedTask;
                }
            })
            .Build();
    }

    public async Task<HttpResponseMessage?> GetAsync(string url)
    {
        var parameters = getQueryParameters();
        var builder = new UriBuilder(url);
        builder.Query = string.Join("&", parameters.Select(kvp => $"{kvp.Key}={Uri.EscapeDataString(kvp.Value)}"));

        return await httpRetryPipeline.ExecuteAsync(async ct =>
        {
            var request = new HttpRequestMessage() { RequestUri = builder.Uri, Method = HttpMethod.Get };
            ConfigureRequest(request);

            var response = await session.GetHttpClient().SendAsync(request, ct);

            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                var responseData_ = response.Content == null ? null : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                throw new ApiException("Unexpected error", (int)response.StatusCode, responseData_, null, null);
            }
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                await LogNotFoundDiagnosticsAsync(url, response);
                throw new SegmentNotFoundException(url);
            }
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
            {
                throw new InvalidOperationException($"Received status code {response.StatusCode} for url \'{url}\'");
            }

            return response;
        }, tokenSource.Token);
    }

    /// <summary>
    /// Logs what the CDN actually returned for a 404 (headers and a short body snippet) so a stale
    /// playlist can be told apart from an auth/geo/edge rejection. The host and last two path
    /// segments are logged instead of the full URL to keep the stream token out of the logs.
    /// </summary>
    private async Task LogNotFoundDiagnosticsAsync(string url, HttpResponseMessage response)
    {
        try
        {
            string body = string.Empty;
            if (response.Content is not null)
            {
                body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (body.Length > 300) body = body[..300];
            }

            var headers = string.Join("; ", response.Headers
                .Where(h => h.Key is "Date" or "Age" or "Server" or "Via" or "X-Cache" or "X-Served-By" or "Cache-Control" or "Retry-After")
                .Select(h => $"{h.Key}={string.Join(",", h.Value)}"));

            logger.LogWarning(
                "HTTP 404 diagnostics - target={Target} reason={Reason} headers=[{Headers}] contentType={ContentType} body='{Body}'",
                RedactUrl(url),
                response.ReasonPhrase,
                headers,
                response.Content?.Headers.ContentType?.ToString(),
                body);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to capture 404 diagnostics");
        }
    }

    internal static string RedactUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "<invalid url>";
        var segs = uri.Segments;
        var tail = string.Concat(segs.Skip(Math.Max(0, segs.Length - 3)));
        return $"{uri.Host}/.../{tail}";
    }

    private static void ConfigureRequest(HttpRequestMessage request)
    {
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Mozilla", "5.0"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("(Windows NT 10.0; Win64; x64)"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("AppleWebKit", "537.36"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("(KHTML, like Gecko)"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Chrome", "101.0.4911.0"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Safari", "537.36"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Edg", "101.0.1193.0"));
    }

    private Dictionary<string, string> getQueryParameters() => new Dictionary<string, string> { };
}
