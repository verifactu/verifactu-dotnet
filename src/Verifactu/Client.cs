using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Verifactu;

/// <summary>Thin client of the verifactu.com API. Bodies and responses are <see cref="JsonObject"/>s with the API's field names.</summary>
public sealed class Client : IDisposable
{
    public const string Version = "0.1.0";

    private readonly string _apiKey;
    private readonly string _baseUrl;
    private readonly TimeSpan _timeout;
    private readonly int _maxRetries;
    private readonly TimeSpan _baseDelay;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private volatile ResponseInfo? _last;

    /// <summary>Metadata (status, <c>X-Request-Id</c>, <c>Idempotent-Replayed</c>) of the last completed response.
    /// With concurrent calls on one client it is the last one that finished.</summary>
    public ResponseInfo? LastResponse => _last;

    /// <param name="apiKey">API key; falls back to the <c>VERIFACTU_API_KEY</c> environment variable.</param>
    public Client(string? apiKey = null, ClientOptions? options = null)
    {
        options ??= new ClientOptions();
        var key = !string.IsNullOrEmpty(apiKey) ? apiKey : Environment.GetEnvironmentVariable("VERIFACTU_API_KEY");
        if (string.IsNullOrEmpty(key)) throw new ArgumentException("No API key: pass one or set VERIFACTU_API_KEY.", nameof(apiKey));
        _apiKey = key;
        _baseUrl = options.BaseUrl.TrimEnd('/');
        _timeout = options.Timeout;
        _maxRetries = Math.Max(0, options.MaxRetries);
        _baseDelay = options.RetryBaseDelay;
        _ownsHttp = options.HttpClient is null;
        _http = options.HttpClient ?? new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Never includes the API key.</summary>
    public override string ToString() => $"Verifactu.Client(baseUrl={_baseUrl})";

    public void Dispose() { if (_ownsHttp) _http.Dispose(); }

    // ---- issuers
    public Task<JsonObject> CreateIssuerAsync(JsonObject body, string? idempotencyKey = null, CancellationToken ct = default)
        => Req(HttpMethod.Post, "/v1/issuers", null, body, idempotencyKey, ct);
    public Task<JsonObject> ListIssuersAsync(JsonObject? query = null, string? cursor = null, int? limit = null, CancellationToken ct = default)
        => Req(HttpMethod.Get, "/v1/issuers", Page(query, cursor, limit), null, null, ct);
    public IAsyncEnumerable<JsonObject> ListIssuersAllAsync(JsonObject? query = null, int? limit = null, CancellationToken ct = default)
        => Iterate((c, t) => ListIssuersAsync(query, c, limit, t), ct);
    public Task<JsonObject> GetIssuerAsync(string id, CancellationToken ct = default)
        => Req(HttpMethod.Get, $"/v1/issuers/{Esc(id)}", null, null, null, ct);
    public Task<JsonObject> UpdateIssuerAsync(string id, JsonObject body, CancellationToken ct = default)
        => Req(HttpMethod.Patch, $"/v1/issuers/{Esc(id)}", null, body, null, ct);

    // ---- records
    public Task<JsonObject> CreateRecordsAsync(string issuerId, JsonObject body, string? idempotencyKey = null, CancellationToken ct = default)
        => Req(HttpMethod.Post, $"/v1/issuers/{Esc(issuerId)}/records", null, body, idempotencyKey, ct);
    public Task<JsonObject> ListRecordsAsync(string issuerId, JsonObject? query = null, string? cursor = null, int? limit = null, CancellationToken ct = default)
        => Req(HttpMethod.Get, $"/v1/issuers/{Esc(issuerId)}/records", Page(query, cursor, limit), null, null, ct);
    public IAsyncEnumerable<JsonObject> ListRecordsAllAsync(string issuerId, JsonObject? query = null, int? limit = null, CancellationToken ct = default)
        => Iterate((c, t) => ListRecordsAsync(issuerId, query, c, limit, t), ct);
    public Task<JsonObject> GetRecordAsync(string id, CancellationToken ct = default)
        => Req(HttpMethod.Get, $"/v1/records/{Esc(id)}", null, null, null, ct);

    // ---- webhooks
    public Task<JsonObject> CreateWebhookAsync(JsonObject body, string? idempotencyKey = null, CancellationToken ct = default)
        => Req(HttpMethod.Post, "/v1/webhooks", null, body, idempotencyKey, ct);
    public Task<JsonObject> ListWebhooksAsync(string? cursor = null, int? limit = null, CancellationToken ct = default)
        => Req(HttpMethod.Get, "/v1/webhooks", Page(null, cursor, limit), null, null, ct);
    public IAsyncEnumerable<JsonObject> ListWebhooksAllAsync(int? limit = null, CancellationToken ct = default)
        => Iterate((c, t) => ListWebhooksAsync(c, limit, t), ct);
    public async Task DeleteWebhookAsync(string id, CancellationToken ct = default)
        => await Req(HttpMethod.Delete, $"/v1/webhooks/{Esc(id)}", null, null, null, ct).ConfigureAwait(false);
    public Task<JsonObject> ListDeliveriesAsync(string webhookId, string? cursor = null, int? limit = null, CancellationToken ct = default)
        => Req(HttpMethod.Get, $"/v1/webhooks/{Esc(webhookId)}/deliveries", Page(null, cursor, limit), null, null, ct);
    public IAsyncEnumerable<JsonObject> ListDeliveriesAllAsync(string webhookId, int? limit = null, CancellationToken ct = default)
        => Iterate((c, t) => ListDeliveriesAsync(webhookId, c, limit, t), ct);
    public Task<JsonObject> RedeliverAsync(string deliveryId, string? idempotencyKey = null, CancellationToken ct = default)
        => Req(HttpMethod.Post, $"/v1/webhooks/deliveries/{Esc(deliveryId)}/redeliver", null, null, idempotencyKey, ct);

    // ---- usage
    /// <param name="from">First day, <c>yyyy-MM-dd</c>.</param>
    /// <param name="to">Last day, <c>yyyy-MM-dd</c>.</param>
    public Task<JsonObject> GetUsageAsync(string from, string to, string? issuerId = null, CancellationToken ct = default)
    {
        var q = new JsonObject { ["from"] = from, ["to"] = to };
        if (issuerId is not null) q["issuer_id"] = issuerId;
        return Req(HttpMethod.Get, "/v1/usage", q, null, null, ct);
    }

    // ---- internals
    /// <summary>Percent-encodes an id as one path segment; rejects empty, "." and "..".</summary>
    private static string Esc(string id)
    {
        if (string.IsNullOrEmpty(id) || id == "." || id == "..")
            throw new ArgumentException("Invalid id: must not be empty, \".\" or \"..\".", nameof(id));
        return Uri.EscapeDataString(id);
    }

    private static JsonObject Page(JsonObject? query, string? cursor, int? limit)
    {
        var q = new JsonObject();
        if (query is not null) foreach (var kv in query) q[kv.Key] = kv.Value?.DeepClone();
        if (cursor is not null) q["cursor"] = cursor;
        if (limit is not null) q["limit"] = limit;
        return q;
    }

    private static async IAsyncEnumerable<JsonObject> Iterate(Func<string?, CancellationToken, Task<JsonObject>> fetch, [EnumeratorCancellation] CancellationToken ct = default)
    {
        string? cursor = null;
        do
        {
            ct.ThrowIfCancellationRequested();
            var page = await fetch(cursor, ct).ConfigureAwait(false);
            if (page["data"] is JsonArray data)
                foreach (var item in data)
                    if (item is JsonObject o) yield return o;
            cursor = page["next"] is JsonValue v && v.TryGetValue<string>(out var n) && n.Length > 0 ? n : null;
        } while (cursor is not null);
    }

    private static string Qs(JsonObject? q)
    {
        if (q is null) return "";
        var sb = new StringBuilder();
        foreach (var kv in q)
        {
            if (kv.Value is null) continue;
            var v = kv.Value is JsonValue jv && jv.TryGetValue<bool>(out var b) ? (b ? "true" : "false") : kv.Value.ToString();
            sb.Append(sb.Length == 0 ? '?' : '&').Append(Uri.EscapeDataString(kv.Key)).Append('=').Append(Uri.EscapeDataString(v));
        }
        return sb.ToString();
    }

    /// <summary>Longest wait the client itself sleeps for a Retry-After.</summary>
    internal const double MaxRetryAfterSleep = 60;

    /// <summary>Retry-After in seconds (integer or HTTP date), as the server sent it (not below 0); null if absent or unparsable.</summary>
    internal static double? ParseRetryAfter(string? value, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        double secs;
        if (double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) secs = d;
        else if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
            secs = (date - (now ?? DateTimeOffset.UtcNow)).TotalSeconds;
        else return null;
        return Math.Max(secs, 0);
    }

    internal static bool ShouldRetryStatus(int status, string? code = null)
        => status is 429 or 503 || (status == 409 && code == "vf.idempotency.in_progress");

    private static string? CodeOf(string text)
    {
        try { return (JsonNode.Parse(text) as JsonObject)?["code"] is JsonValue v && v.TryGetValue<string>(out var c) ? c : null; }
        catch (JsonException) { return null; }
    }

    private TimeSpan Backoff(int attempt)
        => TimeSpan.FromMilliseconds(_baseDelay.TotalMilliseconds * Math.Pow(2, attempt) * (0.5 + Random.Shared.NextDouble() * 0.5));

    private async Task<JsonObject> Req(HttpMethod method, string path, JsonObject? query, JsonObject? body, string? idemKey, CancellationToken ct)
    {
        var url = _baseUrl + path + Qs(query);
        var payload = body?.ToJsonString();
        string? key = method == HttpMethod.Post ? (string.IsNullOrEmpty(idemKey) ? Guid.NewGuid().ToString() : idemKey) : null;

        bool networkFailed = false;
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var req = new HttpRequestMessage(method, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.UserAgent.ParseAdd("verifactu-dotnet/" + Version);
            if (key is not null) req.Headers.Add("Idempotency-Key", key);
            if (payload is not null) req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_timeout);
            HttpResponseMessage resp;
            string text;
            try
            {
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && (e is HttpRequestException || e is OperationCanceledException || e is IOException))
            {
                networkFailed = true;
                if (attempt >= _maxRetries) throw new ConnectionException("Request failed: " + e.Message, e);
                await Task.Delay(Backoff(attempt), ct).ConfigureAwait(false);
                continue;
            }

            using (resp)
            {
                int status = (int)resp.StatusCode;
                var requestId = resp.Headers.TryGetValues("X-Request-Id", out var ids) ? ids.First() : "";
                double? retryAfter = resp.Headers.TryGetValues("Retry-After", out var ra) ? ParseRetryAfter(ra.First()) : null;

                if (status >= 200 && status < 300)
                {
                    var replayed = resp.Headers.TryGetValues("Idempotent-Replayed", out var rp) && rp.First().Equals("true", StringComparison.OrdinalIgnoreCase);
                    _last = new ResponseInfo(status, requestId, replayed);
                    if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
                    try { return JsonNode.Parse(text) as JsonObject ?? throw new VerifactuException("Response is not a JSON object."); }
                    catch (JsonException e) { throw new VerifactuException("Response is not valid JSON: " + e.Message, e); }
                }

                if (status == 404 && method == HttpMethod.Delete && networkFailed)
                {
                    // An earlier attempt failed at the network level and may have deleted the resource.
                    _last = new ResponseInfo(status, requestId, false);
                    return new JsonObject();
                }

                if (attempt < _maxRetries && ShouldRetryStatus(status, status == 409 ? CodeOf(text) : null))
                {
                    var wait = retryAfter is double s ? TimeSpan.FromSeconds(Math.Min(s, MaxRetryAfterSleep)) : Backoff(attempt);
                    await Task.Delay(wait, ct).ConfigureAwait(false);
                    continue;
                }
                _last = new ResponseInfo(status, requestId, false);
                throw ApiException.From(status, text, requestId.Length > 0 ? requestId : null, retryAfter);
            }
        }
    }
}
