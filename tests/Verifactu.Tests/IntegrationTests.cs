using System.Text.Json.Nodes;
using Xunit;

namespace Verifactu.Tests;

/// <summary>Skipped unless VERIFACTU_API_KEY, VERIFACTU_BASE_URL and VERIFACTU_TEST_NIF are set.</summary>
public sealed class IntegrationFactAttribute : FactAttribute
{
    public IntegrationFactAttribute()
    {
        foreach (var v in new[] { "VERIFACTU_API_KEY", "VERIFACTU_BASE_URL", "VERIFACTU_TEST_NIF" })
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(v))) { Skip = $"{v} not set"; return; }
    }
}

public class IntegrationTests
{
    private static string Env(string k) => Environment.GetEnvironmentVariable(k)!;
    private static string Id(JsonNode? n) => n!.GetValue<string>();

    [IntegrationFact]
    public async Task FullFlow()
    {
        var nif = Env("VERIFACTU_TEST_NIF");
        using var c = new Client(Env("VERIFACTU_API_KEY"), new ClientOptions { BaseUrl = Env("VERIFACTU_BASE_URL") });

        // 1-2. create issuer, replay with the same key
        var issuerBody = new JsonObject
        {
            ["nif"] = nif, ["legal_name"] = "Tienda Ejemplo SL", ["reference"] = "customer-1042",
            ["user_ref"] = "user-77", ["issuance_model"] = "own",
        };
        var key = "dotnet-issuer-" + Guid.NewGuid();
        var issuer = await c.CreateIssuerAsync(issuerBody, key);
        Assert.False(c.LastResponse!.IdempotentReplayed);
        Assert.NotEmpty(c.LastResponse.RequestId);
        var issuerId = Id(issuer["id"]);
        var again = await c.CreateIssuerAsync((JsonObject)issuerBody.DeepClone(), key);
        Assert.Equal(issuerId, Id(again["id"]));
        Assert.True(c.LastResponse.IdempotentReplayed);

        // 3. list, get, update
        var list = await c.ListIssuersAsync(new JsonObject { ["nif"] = nif });
        Assert.Contains(((JsonArray)list["data"]!), i => Id(i!["id"]) == issuerId);
        Assert.Equal(issuerId, Id((await c.GetIssuerAsync(issuerId))["id"]));
        var updated = await c.UpdateIssuerAsync(issuerId, new JsonObject
        {
            ["representation"] = new JsonObject
            {
                ["status"] = "registered", ["type"] = "direct", ["document_ref"] = "REP-2026-118", ["date"] = "2026-11-02",
            },
        });
        Assert.Equal(issuerId, Id(updated["id"]));

        // 4. webhook
        var hook = await c.CreateWebhookAsync(new JsonObject
        {
            ["url"] = "https://example.com/hooks/verifactu",
            ["events"] = new JsonArray("record.accepted", "record.rejected", "issuer.blocked"),
        });
        Assert.StartsWith("whsec_", Id(hook["secret"]));
        var hookId = Id(hook["id"]);

        // 5. records (unique number per run so the test can be repeated on one account)
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var number = "A-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff");
        var batch = await c.CreateRecordsAsync(issuerId, new JsonObject
        {
            ["records"] = new JsonArray(new JsonObject
            {
                ["operation"] = "registration", ["reference"] = "order-5531", ["invoice_number"] = number,
                ["issue_date"] = today, ["invoice_type"] = "F1", ["description"] = "Venta de material de oficina",
                ["recipients"] = new JsonArray(new JsonObject { ["name"] = "Cliente Ejemplo SL", ["nif"] = "89890002E" }),
                ["lines"] = new JsonArray(new JsonObject
                {
                    ["regime_key"] = "01", ["qualification"] = "S1", ["tax_rate"] = "21", ["base"] = "100.00",
                }),
                ["total_tax_amount"] = "21.00", ["total_amount"] = "121.00",
            }),
        });
        var rec = (JsonObject)((JsonArray)batch["records"]!)[0]!;
        Assert.NotEmpty(Id(rec["hash"]));
        Assert.NotNull(rec["qr"]);
        var recId = Id(rec["id"]);

        // 6. poll to a final status
        string status = "pending";
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            status = Id((await c.GetRecordAsync(recId))["status"]);
            if (status is not ("pending" or "sent")) break;
            await Task.Delay(1000);
        }
        Assert.Equal("accepted", status);

        // 7. pagination
        var one = await c.ListRecordsAsync(issuerId, limit: 1);
        Assert.Single((JsonArray)one["data"]!);
        var n = 0;
        await foreach (var _ in c.ListRecordsAllAsync(issuerId, limit: 1)) n++;
        Assert.True(n >= 1);

        // 8. usage, webhooks, deliveries, delete
        Assert.NotNull(await c.GetUsageAsync(today, today));
        var hooks = await c.ListWebhooksAsync();
        Assert.Contains((JsonArray)hooks["data"]!, w => Id(w!["id"]) == hookId);
        Assert.NotNull((await c.ListDeliveriesAsync(hookId))["data"]);
        await c.DeleteWebhookAsync(hookId);

        // 9. errors
        using var bad = new Client("vf_test_wrong", new ClientOptions { BaseUrl = Env("VERIFACTU_BASE_URL") });
        var auth = await Assert.ThrowsAsync<AuthenticationException>(() => bad.ListIssuersAsync());
        Assert.Equal("vf.authentication.invalid_key", auth.Code);
        var val = await Assert.ThrowsAsync<ValidationException>(() =>
            c.CreateIssuerAsync(new JsonObject { ["nif"] = nif, ["legal_name"] = "X", ["issuance_model"] = "own", ["bogus_field"] = 1 }));
        Assert.NotEmpty(val.Errors);
        await Assert.ThrowsAsync<NotFoundException>(() => c.GetRecordAsync("rec_doesnotexist"));
    }

    /// <summary>The README quick start bodies, verbatim except the unique invoice number, against the API.</summary>
    [IntegrationFact]
    public async Task ReadmeQuickStartBodiesAreAccepted()
    {
        using var client = new Client(Env("VERIFACTU_API_KEY"), new ClientOptions { BaseUrl = Env("VERIFACTU_BASE_URL") });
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
                ["invoice_number"] = "A-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff"),
                ["issue_date"] = DateTime.UtcNow.ToString("yyyy-MM-dd"),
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
        Assert.NotEmpty(record["hash"]!.GetValue<string>());
        Assert.NotNull(record["qr"]);
    }
}
