using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace AgentExchange.Hub.Context;

/// <summary>
/// A source could not be read. The message is safe to store and show to agents: it names the status or failure
/// kind, never response bodies, credentials or account emails.
/// </summary>
public sealed class SourceFetchException(string message, Exception? inner = null, HttpStatusCode? status = null) : Exception(message, inner)
{
    /// <summary>The HTTP status that caused the failure, when there was one.</summary>
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>
/// Shared HTTP plumbing for the Jira and Confluence Cloud clients: Basic auth from the configured email and the
/// token read from the named environment variable at call time, a per-request timeout, and retries with
/// backoff on 429 (honouring <c>Retry-After</c>), 5xx and transport failures.
/// </summary>
public sealed class AtlassianHttp(HttpClient http, string email, string apiTokenEnv, AtlassianRetryPolicy retry)
{
    /// <summary>Named client registered in DI (timeout, response size cap).</summary>
    public const string ClientName = "atlassian";

    public const long MaxResponseBytes = 8 * 1024 * 1024;

    /// <param name="retrySafe">
    /// False for requests that must not run twice (posting a comment): then only <c>429</c>, which Atlassian sends
    /// before doing anything, is retried. A 5xx or a timeout may already have created the comment.
    /// </param>
    public async Task<string> SendAsync(Func<HttpRequestMessage> build, string what, CancellationToken ct, bool retrySafe = true)
    {
        var token = Environment.GetEnvironmentVariable(apiTokenEnv);
        if (string.IsNullOrEmpty(token))
        {
            throw new SourceFetchException($"Environment variable {apiTokenEnv} is not set.");
        }

        var auth = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(email + ":" + token)));
        for (var attempt = 1; ; attempt++)
        {
            TimeSpan? wait;
            string failure;
            using (var request = build())
            {
                request.Headers.Authorization = auth;
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(retry.RequestTimeout);
                try
                {
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    if (response.IsSuccessStatusCode)
                    {
                        return await response.Content.ReadAsStringAsync(timeout.Token);
                    }

                    var status = (int)response.StatusCode;
                    failure = $"{what} answered {status} {response.ReasonPhrase}".TrimEnd();
                    if (response.StatusCode != HttpStatusCode.TooManyRequests && status < 500)
                    {
                        // 401/403/404/400: retrying will not help.
                        throw new SourceFetchException(failure + Hint(response.StatusCode), status: response.StatusCode);
                    }

                    wait = RetryAfter(response);
                    if (!retrySafe && response.StatusCode != HttpStatusCode.TooManyRequests)
                    {
                        throw new SourceFetchException(failure + " (not retried: it may have been applied)", status: response.StatusCode);
                    }
                }
                catch (HttpRequestException ex)
                {
                    failure = $"{what} unreachable ({ex.HttpRequestError})";
                    wait = null;
                    if (!retrySafe)
                    {
                        throw new SourceFetchException(failure + " (not retried: it may have been applied)", ex);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    failure = $"{what} timed out after {retry.RequestTimeout.TotalSeconds:0} s";
                    wait = null;
                    if (!retrySafe)
                    {
                        throw new SourceFetchException(failure + " (not retried: it may have been applied)");
                    }
                }
            }

            if (attempt >= retry.MaxAttempts)
            {
                throw new SourceFetchException(failure + (attempt > 1 ? $" (after {attempt} attempts)" : string.Empty));
            }

            var delay = wait ?? TimeSpan.FromTicks(retry.BaseDelay.Ticks * (1L << (attempt - 1)));
            await Task.Delay(delay < retry.MaxDelay ? delay : retry.MaxDelay, ct);
        }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is { } header)
        {
            if (header.Delta is { } delta)
            {
                return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
            }

            if (header.Date is { } date)
            {
                var delta2 = date - DateTimeOffset.UtcNow;
                return delta2 < TimeSpan.Zero ? TimeSpan.Zero : delta2;
            }
        }

        return response.Headers.TryGetValues("Retry-After", out var values)
            && int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            ? TimeSpan.FromSeconds(Math.Max(0, seconds))
            : null;
    }

    private static string Hint(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => " (check Email and the API token)",
        HttpStatusCode.Forbidden => " (the account lacks permission)",
        HttpStatusCode.NotFound => " (check the URL, project or page id; Atlassian also answers 404 for private content when the credentials are not accepted)",
        _ => string.Empty,
    };
}

/// <summary>Retry and timeout knobs; the defaults suit production, tests shorten them.</summary>
public sealed record AtlassianRetryPolicy(int MaxAttempts, TimeSpan BaseDelay, TimeSpan MaxDelay, TimeSpan RequestTimeout)
{
    public static AtlassianRetryPolicy Default { get; } = new(3, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(20));
}
