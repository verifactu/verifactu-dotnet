# verifactu-dotnet

.NET client for the [verifactu.com](https://www.verifactu.com/api/) API. A thin layer over `HttpClient` and `System.Text.Json`: bodies and responses are `JsonObject`s with the API's own field names.

## Install

Not yet published to NuGet; install from GitHub. Clone the repo and reference the project:

```sh
git clone https://github.com/verifactu/verifactu-dotnet.git
dotnet add <your project> reference verifactu-dotnet/src/Verifactu/Verifactu.csproj
```

Requires .NET 8. The main type is `Verifactu.Client`, in the namespace `Verifactu`.

## Quick start

```csharp
using System.Text.Json.Nodes;
using Verifactu;

using var client = new Client(); // reads VERIFACTU_API_KEY, or: new Client("vf_test_...")

var issuer = await client.CreateIssuerAsync(new JsonObject
{
    ["nif"] = "89890001K",
    ["legal_name"] = "Tienda Ejemplo SL",
    ["issuance_model"] = "own",
});

var batch = await client.CreateRecordsAsync((string)issuer["id"]!, new JsonObject
{
    ["records"] = new JsonArray(new JsonObject
    {
        ["operation"] = "registration",
        ["invoice_number"] = "A-2026-0001",
        ["issue_date"] = "2026-11-27",
        ["invoice_type"] = "F1",
        ["description"] = "Venta de material de oficina",
        ["recipients"] = new JsonArray(new JsonObject { ["name"] = "Cliente Ejemplo SL", ["nif"] = "89890002E" }),
        ["lines"] = new JsonArray(new JsonObject
        {
            ["regime_key"] = "01", ["qualification"] = "S1", ["tax_rate"] = "21", ["base"] = "100.00",
        }),
        ["total_tax_amount"] = "21.00",
        ["total_amount"] = "121.00",
    }),
});
var record = batch["records"]![0]!;
Console.WriteLine($"{record["hash"]} {record["qr"]}");
```

Verify a webhook (use the raw request body, not a re-serialised one):

```csharp
JsonObject evt = Webhook.Verify(rawBody, request.Headers["Verifactu-Signature"], secret);
```

`Webhook.Verify` throws `SignatureException` on a bad signature, a missing secret or a timestamp more than 300 s off (the `tolerance` argument).

Keys that start with `vf_test_` work against the AEAT test environment.

## Options

```csharp
var client = new Client("vf_test_...", new ClientOptions
{
    BaseUrl = "https://api.verifactu.com",   // the client appends /v1/...
    Timeout = TimeSpan.FromSeconds(30),      // per attempt
    MaxRetries = 2,
    HttpClient = myHttpClient,               // optional: your own HttpClient (set AllowAutoRedirect = false on its handler)
});
```

Every method is `async`, ends in `Async` and takes a `CancellationToken`. Methods: `Create/List/Get/UpdateIssuer`, `CreateRecords`, `ListRecords`, `GetRecord`, `CreateWebhook`, `ListWebhooks`, `DeleteWebhook`, `ListDeliveries`, `Redeliver`, `GetUsage`.

The client never follows redirects: a 3xx throws `ApiException`, so the key never goes to another host. The default handler sets `AllowAutoRedirect = false`; if you pass your own `HttpClient`, disable it on your handler too.

## Errors

Non-2xx responses throw `ApiException` with `Status`, `Code` (`vf...`), `Title`, `Detail`, `Errors` (`Field`, `Code`, `Message`), `RequestId`, `RetryAfter` and `RawBody`. Subclasses: `AuthenticationException` (401), `PermissionException` (403), `NotFoundException` (404), `ConflictException` (409), `ValidationException` (400, 422), `RateLimitException` (429), `ServerException` (5xx). A body that is not Problem JSON still throws, with an empty `Code`. Network failures after the last retry throw `ConnectionException`. All derive from `VerifactuException`.

## Retries and idempotency

Retries happen only on 429, 503, 409 with code `vf.idempotency.in_progress` (the first attempt with that key is still running; the retry reuses the key) and network errors, at most `MaxRetries` times. The client waits `Retry-After` seconds (it sleeps at most 60; `ApiException.RetryAfter` keeps the server's value) or backs off 0.5 s, 1 s, 2 s with jitter. Other 4xx and 500 are never retried.

Every POST sends an `Idempotency-Key`: the one you pass (`idempotencyKey:`; null or empty means none), or a UUID generated once per call and reused on its retries. After a call, `client.LastResponse` has `StatusCode`, `RequestId` and `IdempotentReplayed`.

## Pagination

`ListXAsync` returns one page (`data`, `next`) and takes `cursor` and `limit`. `ListXAllAsync` returns an `IAsyncEnumerable<JsonObject>` that follows `next`:

```csharp
await foreach (var rec in client.ListRecordsAllAsync(issuerId, limit: 100)) { ... }
```

## Tests

```sh
dotnet test
```

The integration test runs only when `VERIFACTU_API_KEY`, `VERIFACTU_BASE_URL` and `VERIFACTU_TEST_NIF` are set.

## Links

Docs: https://www.verifactu.com/api/ · Contract: https://github.com/verifactu/api · Questions: https://github.com/verifactu/api/discussions
