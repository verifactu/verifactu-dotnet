namespace Verifactu;

/// <summary>Optional settings of <see cref="Client"/>.</summary>
public sealed class ClientOptions
{
    /// <summary>Default <c>https://api.verifactu.com</c>. The client appends <c>/v1/...</c>.</summary>
    public string BaseUrl { get; set; } = "https://api.verifactu.com";
    /// <summary>Per attempt. Default 30 s.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>Retries after the first attempt (429, 503, 409 <c>vf.idempotency.in_progress</c>, network errors). Default 2.</summary>
    public int MaxRetries { get; set; } = 2;
    /// <summary>Your own <see cref="System.Net.Http.HttpClient"/> (proxy, handler, DI). It is not disposed by the SDK. Disable <c>AllowAutoRedirect</c> on its handler: the SDK never follows redirects, and a following handler would send the API key to another host.</summary>
    public HttpClient? HttpClient { get; set; }
    /// <summary>First backoff step; doubles on each retry. Default 0.5 s.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(0.5);
}

/// <summary>Metadata of the last completed response.</summary>
public sealed record ResponseInfo(int StatusCode, string RequestId, bool IdempotentReplayed);
