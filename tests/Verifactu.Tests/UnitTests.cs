using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Verifactu.Tests;

public class WebhookTests
{
    private static readonly JsonNode V = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "webhook-signature-vector.json")))!;
    private static string S(string k) => V[k]!.GetValue<string>();
    private static DateTimeOffset At(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix);
    private static long T => V["t"]!.GetValue<long>();

    [Fact]
    public void ValidSignatureReturnsEvent()
    {
        var evt = Webhook.Verify(S("body"), S("header"), S("secret"), 300, At(T));
        Assert.Equal("record.accepted", evt["type"]!.GetValue<string>());
        Assert.Contains("ñ", evt["data"]!["note"]!.GetValue<string>());
    }

    [Fact]
    public void ValidSignatureOverBytes() => Webhook.Verify(Encoding.UTF8.GetBytes(S("body")), S("header"), S("secret"), 300, At(T));

    [Fact]
    public void TamperedBodyIsRejected() =>
        Assert.Throws<SignatureException>(() => Webhook.Verify(S("tampered_body"), S("header"), S("secret"), 300, At(T)));

    [Fact]
    public void StaleTimestampIsRejected()
    {
        Assert.Throws<SignatureException>(() => Webhook.Verify(S("body"), S("header"), S("secret"), 300, At(T + 301)));
        Webhook.Verify(S("body"), S("header"), S("secret"), 300, At(T + 300));
    }

    [Fact]
    public void WrongSecretIsRejected() =>
        Assert.Throws<SignatureException>(() => Webhook.Verify(S("body"), S("header"), "whsec_other", 300, At(T)));

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("t=abc,v1=00")]
    [InlineData("t=1795776000")]
    [InlineData("v1=b4ca9cad6f6c931727fef1de4178774e82633683a942bab33f6615622a1210a9")]
    public void MalformedHeaderIsRejected(string header) =>
        Assert.Throws<SignatureException>(() => Webhook.Verify(S("body"), header, S("secret"), 300, At(T)));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void MissingOrEmptySecretIsRejected(string? secret)
    {
        // A header signed with the empty key must not verify either.
        var ts = T.ToString();
        var sig = Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(Array.Empty<byte>(), Encoding.UTF8.GetBytes(ts + "." + S("body")))).ToLowerInvariant();
        Assert.Throws<SignatureException>(() => Webhook.Verify(S("body"), $"t={ts},v1={sig}", secret!, 300, At(T)));
    }

    [Fact]
    public void AnyMatchingV1Passes()
    {
        var header = "t=1795776000,v1=" + new string('0', 64) + "," + S("header").Split(',')[1];
        Webhook.Verify(S("body"), header, S("secret"), 300, At(T));
    }
}

public class StubHandler : HttpMessageHandler
{
    public readonly List<HttpRequestMessage> Requests = new();
    public readonly List<string?> Bodies = new();
    private readonly Queue<Func<HttpResponseMessage>> _responses = new();

    public StubHandler Enqueue(HttpStatusCode code, string body = "{}", params (string, string)[] headers)
    {
        _responses.Enqueue(() =>
        {
            var r = new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            foreach (var (k, v) in headers) r.Headers.TryAddWithoutValidation(k, v);
            return r;
        });
        return this;
    }

    public StubHandler EnqueueFailure()
    {
        _responses.Enqueue(() => throw new HttpRequestException("connection refused"));
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        Bodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(ct));
        return _responses.Dequeue()();
    }
}

public class ClientTests
{
    private static Client Make(StubHandler h, int retries = 2) => new("vf_test_x", new ClientOptions
    {
        BaseUrl = "http://stub.local/",
        MaxRetries = retries,
        RetryBaseDelay = TimeSpan.FromMilliseconds(1),
        HttpClient = new HttpClient(h),
    });

    private const string Problem = """
        {"type":"https://www.verifactu.com/api/errores/#vf.request.invalid_body","title":"Invalid","status":422,
         "detail":"Bad field","instance":"/requests/req_123","code":"vf.request.invalid_body",
         "errors":[{"field":"/nif","code":"vf.field.invalid","message":"NIF not valid"}]}
        """;

    [Fact]
    public async Task SendsHeadersAndPath()
    {
        var h = new StubHandler().Enqueue(HttpStatusCode.OK, """{"data":[],"next":null}""", ("X-Request-Id", "req_9"));
        using var c = Make(h);
        await c.ListIssuersAsync(new JsonObject { ["nif"] = "89890001K" }, limit: 5);
        var r = h.Requests[0];
        Assert.Equal("http://stub.local/v1/issuers?nif=89890001K&limit=5", r.RequestUri!.ToString());
        Assert.Equal("Bearer vf_test_x", r.Headers.Authorization!.ToString());
        Assert.StartsWith("verifactu-dotnet/", r.Headers.UserAgent.ToString());
        Assert.False(r.Headers.Contains("Idempotency-Key"));
        Assert.Equal("req_9", c.LastResponse!.RequestId);
    }

    [Fact]
    public async Task ProblemJsonMapsToValidationException()
    {
        var h = new StubHandler().Enqueue((HttpStatusCode)422, Problem);
        using var c = Make(h);
        var e = await Assert.ThrowsAsync<ValidationException>(() => c.CreateIssuerAsync(new JsonObject()));
        Assert.Equal(422, e.Status);
        Assert.Equal("vf.request.invalid_body", e.Code);
        Assert.Equal("Bad field", e.Detail);
        Assert.Equal("req_123", e.RequestId);
        var fe = Assert.Single(e.Errors);
        Assert.Equal("/nif", fe.Field);
        Assert.Contains("vf.request.invalid_body", e.RawBody);
        Assert.Single(h.Requests); // 422 is never retried
    }

    [Theory]
    [InlineData(401, typeof(AuthenticationException))]
    [InlineData(403, typeof(PermissionException))]
    [InlineData(404, typeof(NotFoundException))]
    [InlineData(409, typeof(ConflictException))]
    [InlineData(400, typeof(ValidationException))]
    [InlineData(500, typeof(ServerException))]
    public async Task StatusMapsToSubtype(int status, Type type)
    {
        var h = new StubHandler().Enqueue((HttpStatusCode)status, Problem);
        using var c = Make(h);
        var e = await Assert.ThrowsAnyAsync<ApiException>(() => c.GetIssuerAsync("iss_1"));
        Assert.IsType(type, e);
        Assert.Single(h.Requests); // 500 and other 4xx are not retried
    }

    [Fact]
    public async Task NonProblemBodyStillRaises()
    {
        var h = new StubHandler().Enqueue(HttpStatusCode.BadGateway, "<html>oops</html>", ("X-Request-Id", "req_5"));
        using var c = Make(h);
        var e = await Assert.ThrowsAsync<ServerException>(() => c.GetIssuerAsync("iss_1"));
        Assert.Equal("", e.Code);
        Assert.Equal("req_5", e.RequestId);
        Assert.Equal("<html>oops</html>", e.RawBody);
    }

    [Fact]
    public async Task IdempotencyKeyGeneratedOnceAndReusedOnRetry()
    {
        var h = new StubHandler()
            .Enqueue((HttpStatusCode)429, Problem, ("Retry-After", "0"))
            .EnqueueFailure()
            .Enqueue(HttpStatusCode.Created, """{"id":"iss_1"}""", ("Idempotent-Replayed", "true"));
        using var c = Make(h);
        var res = await c.CreateIssuerAsync(new JsonObject { ["nif"] = "x" });
        Assert.Equal("iss_1", res["id"]!.GetValue<string>());
        Assert.Equal(3, h.Requests.Count);
        var keys = h.Requests.Select(r => r.Headers.GetValues("Idempotency-Key").Single()).Distinct().ToList();
        Assert.Single(keys);
        Assert.True(Guid.TryParse(keys[0], out _));
        Assert.True(c.LastResponse!.IdempotentReplayed);
        Assert.All(h.Bodies, b => Assert.Equal("""{"nif":"x"}""", b));
    }

    [Fact]
    public async Task CallerKeyIsUsedAndDistinctCallsGetDistinctKeys()
    {
        var h = new StubHandler().Enqueue(HttpStatusCode.Created).Enqueue(HttpStatusCode.Created).Enqueue(HttpStatusCode.Created);
        using var c = Make(h);
        await c.CreateIssuerAsync(new JsonObject(), "mine");
        await c.CreateIssuerAsync(new JsonObject());
        await c.CreateIssuerAsync(new JsonObject());
        Assert.Equal("mine", h.Requests[0].Headers.GetValues("Idempotency-Key").Single());
        Assert.NotEqual(h.Requests[1].Headers.GetValues("Idempotency-Key").Single(), h.Requests[2].Headers.GetValues("Idempotency-Key").Single());
    }

    [Fact]
    public async Task RetriesStopAtMaxRetries()
    {
        var h = new StubHandler().Enqueue((HttpStatusCode)503, Problem, ("Retry-After", "0")).Enqueue((HttpStatusCode)503, Problem, ("Retry-After", "0"));
        using var c = Make(h, retries: 1);
        var e = await Assert.ThrowsAsync<ServerException>(() => c.GetIssuerAsync("iss_1"));
        Assert.Equal(503, e.Status);
        Assert.Equal(2, h.Requests.Count);
    }

    [Fact]
    public async Task NetworkFailureAfterLastRetryIsConnectionException()
    {
        var h = new StubHandler().EnqueueFailure().EnqueueFailure().EnqueueFailure();
        using var c = Make(h);
        await Assert.ThrowsAsync<ConnectionException>(() => c.GetIssuerAsync("iss_1"));
        Assert.Equal(3, h.Requests.Count);
    }

    [Fact]
    public void RetryAfterParsing()
    {
        Assert.Equal(3, Client.ParseRetryAfter("3"));
        Assert.Equal(600, Client.ParseRetryAfter("600")); // the cap applies only to the client's own sleep
        Assert.Equal(0, Client.ParseRetryAfter("-5"));
        Assert.Null(Client.ParseRetryAfter(null));
        Assert.Null(Client.ParseRetryAfter("soon"));
        var now = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(10, Client.ParseRetryAfter("Fri, 27 Nov 2026 10:00:10 GMT", now));
    }

    [Fact]
    public void RetryDecision()
    {
        Assert.True(Client.ShouldRetryStatus(429));
        Assert.True(Client.ShouldRetryStatus(503));
        Assert.False(Client.ShouldRetryStatus(500));
        Assert.False(Client.ShouldRetryStatus(409));
        Assert.False(Client.ShouldRetryStatus(409, "vf.idempotency.key_reused"));
        Assert.True(Client.ShouldRetryStatus(409, "vf.idempotency.in_progress"));
        Assert.False(Client.ShouldRetryStatus(422));
    }

    [Fact]
    public async Task IteratorFollowsNext()
    {
        var h = new StubHandler()
            .Enqueue(HttpStatusCode.OK, """{"data":[{"id":"a"},{"id":"b"}],"next":"c2"}""")
            .Enqueue(HttpStatusCode.OK, """{"data":[{"id":"c"}],"next":null}""");
        using var c = Make(h);
        var ids = new List<string>();
        await foreach (var o in c.ListRecordsAllAsync("iss_1", limit: 2)) ids.Add(o["id"]!.GetValue<string>());
        Assert.Equal(new[] { "a", "b", "c" }, ids);
        Assert.Contains("cursor=c2", h.Requests[1].RequestUri!.Query);
    }

    [Fact]
    public async Task PathIdsAreEncodedAsOneSegment()
    {
        var h = new StubHandler().Enqueue(HttpStatusCode.OK);
        using var c = Make(h);
        await c.GetIssuerAsync("a/b?c d#e");
        Assert.Equal("/v1/issuers/a%2Fb%3Fc%20d%23e", h.Requests[0].RequestUri!.AbsolutePath);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    public async Task InvalidPathIdIsRejectedBeforeAnyRequest(string id)
    {
        var h = new StubHandler();
        using var c = Make(h);
        await Assert.ThrowsAsync<ArgumentException>(() => c.GetIssuerAsync(id));
        await Assert.ThrowsAsync<ArgumentException>(() => c.GetRecordAsync(id));
        await Assert.ThrowsAsync<ArgumentException>(() => c.DeleteWebhookAsync(id));
        Assert.Empty(h.Requests);
    }

    [Fact]
    public async Task DeleteReturnsOnNoContent()
    {
        var h = new StubHandler().Enqueue(HttpStatusCode.NoContent, "");
        using var c = Make(h);
        await c.DeleteWebhookAsync("wh_1");
        Assert.Equal(HttpMethod.Delete, h.Requests[0].Method);
    }

    [Fact]
    public void ApiKeyFromEnvironment()
    {
        var old = Environment.GetEnvironmentVariable("VERIFACTU_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("VERIFACTU_API_KEY", null);
            Assert.Throws<ArgumentException>(() => new Client());
            Environment.SetEnvironmentVariable("VERIFACTU_API_KEY", "vf_test_env");
            using var c = new Client();
        }
        finally { Environment.SetEnvironmentVariable("VERIFACTU_API_KEY", old); }
    }

    [Fact]
    public async Task RetryAfterOnTheErrorIsNotCapped()
    {
        var h = new StubHandler().Enqueue((HttpStatusCode)429, Problem, ("Retry-After", "3600"));
        using var c = Make(h, retries: 0);
        var e = await Assert.ThrowsAsync<RateLimitException>(() => c.GetIssuerAsync("iss_1"));
        Assert.Equal(3600, e.RetryAfter);
    }

    [Fact]
    public async Task InProgressConflictIsRetriedWithTheSameKey()
    {
        var h = new StubHandler()
            .Enqueue(HttpStatusCode.Conflict, """{"code":"vf.idempotency.in_progress","status":409}""", ("Retry-After", "0"))
            .Enqueue(HttpStatusCode.Created, """{"id":"iss_1"}""");
        using var c = Make(h);
        var res = await c.CreateIssuerAsync(new JsonObject());
        Assert.Equal("iss_1", res["id"]!.GetValue<string>());
        Assert.Equal(2, h.Requests.Count);
        Assert.Single(h.Requests.Select(r => r.Headers.GetValues("Idempotency-Key").Single()).Distinct());
    }

    [Fact]
    public async Task OtherConflictsAreNotRetried()
    {
        var h = new StubHandler().Enqueue(HttpStatusCode.Conflict, """{"code":"vf.record.already_exists","status":409}""");
        using var c = Make(h);
        await Assert.ThrowsAsync<ConflictException>(() => c.CreateIssuerAsync(new JsonObject()));
        Assert.Single(h.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task NullOrEmptyIdempotencyKeyIsReplacedByAGeneratedOne(string? key)
    {
        var h = new StubHandler().Enqueue(HttpStatusCode.Created);
        using var c = Make(h);
        await c.CreateIssuerAsync(new JsonObject(), key);
        Assert.True(Guid.TryParse(h.Requests[0].Headers.GetValues("Idempotency-Key").Single(), out _));
    }

    [Fact]
    public async Task DeleteNotFoundAfterNetworkFailureCountsAsDeleted()
    {
        var h = new StubHandler().EnqueueFailure().Enqueue(HttpStatusCode.NotFound, Problem);
        using var c = Make(h);
        await c.DeleteWebhookAsync("wh_1");
        Assert.Equal(2, h.Requests.Count);
    }

    [Fact]
    public async Task DeleteNotFoundOnFirstAttemptStillThrows()
    {
        var h = new StubHandler().Enqueue(HttpStatusCode.NotFound, Problem);
        using var c = Make(h);
        await Assert.ThrowsAsync<NotFoundException>(() => c.DeleteWebhookAsync("wh_1"));
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage();
        }
    }

    [Fact]
    public async Task WithCancellationCancelsTheInFlightPageRequest()
    {
        var h = new HangingHandler();
        using var c = new Client("vf_test_x", new ClientOptions { BaseUrl = "http://stub.local", HttpClient = new HttpClient(h) });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in c.ListRecordsAllAsync("iss_1").WithCancellation(cts.Token)) { }
        });
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Equal(1, h.Calls); // cancelled, not retried
    }

    [Fact]
    public async Task RedirectIsAnErrorAndNotFollowed()
    {
        var h = new StubHandler().Enqueue((HttpStatusCode)302, "", ("Location", "https://evil.example/"));
        using var c = Make(h);
        var e = await Assert.ThrowsAnyAsync<ApiException>(() => c.GetIssuerAsync("iss_1"));
        Assert.Equal(302, e.Status);
        Assert.Single(h.Requests);
    }

    [Fact]
    public void ToStringNeverShowsTheKey()
    {
        using var c = Make(new StubHandler());
        Assert.DoesNotContain("vf_test_x", c.ToString());
    }
}
