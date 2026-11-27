using System.Text.Json.Nodes;

namespace Verifactu;

/// <summary>One invalid field of a Problem response.</summary>
public sealed record FieldError(string Field, string Code, string Message);

/// <summary>Base class of every error raised by the SDK.</summary>
public class VerifactuException : Exception
{
    public VerifactuException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>Network failure after the last retry.</summary>
public sealed class ConnectionException : VerifactuException
{
    public ConnectionException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>Invalid webhook signature (malformed header, wrong secret, tampered body or stale timestamp).</summary>
public sealed class SignatureException : VerifactuException
{
    public SignatureException(string message) : base(message) { }
}

/// <summary>A non-2xx response. Subclasses exist for the common statuses.</summary>
public class ApiException : VerifactuException
{
    public int Status { get; }
    /// <summary>Stable error code (<c>vf.area.reason</c>); empty if the body is not Problem JSON.</summary>
    public string Code { get; }
    public string Title { get; }
    public string Detail { get; }
    public IReadOnlyList<FieldError> Errors { get; }
    public string RequestId { get; }
    /// <summary>Seconds from <c>Retry-After</c>, if present.</summary>
    public double? RetryAfter { get; }
    /// <summary>Raw response body.</summary>
    public string RawBody { get; }

    public ApiException(int status, string code, string title, string detail, IReadOnlyList<FieldError> errors,
        string requestId, double? retryAfter, string rawBody)
        : base($"{status} {(code.Length > 0 ? code : title)}: {detail}".TrimEnd(' ', ':'))
    {
        Status = status; Code = code; Title = title; Detail = detail; Errors = errors;
        RequestId = requestId; RetryAfter = retryAfter; RawBody = rawBody;
    }

    internal static ApiException From(int status, string rawBody, string? requestIdHeader, double? retryAfter)
    {
        string code = "", title = "", detail = "", requestId = requestIdHeader ?? "";
        var errors = new List<FieldError>();
        try
        {
            if (JsonNode.Parse(rawBody) is JsonObject o)
            {
                code = Str(o["code"]); title = Str(o["title"]); detail = Str(o["detail"]);
                if (requestId.Length == 0)
                {
                    var inst = Str(o["instance"]);
                    requestId = inst.StartsWith("/requests/", StringComparison.Ordinal) ? inst["/requests/".Length..] : inst;
                }
                if (o["errors"] is JsonArray arr)
                    foreach (var e in arr)
                        if (e is JsonObject eo) errors.Add(new FieldError(Str(eo["field"]), Str(eo["code"]), Str(eo["message"])));
            }
        }
        catch (System.Text.Json.JsonException) { /* not Problem JSON: keep code empty */ }

        return status switch
        {
            401 => new AuthenticationException(status, code, title, detail, errors, requestId, retryAfter, rawBody),
            403 => new PermissionException(status, code, title, detail, errors, requestId, retryAfter, rawBody),
            404 => new NotFoundException(status, code, title, detail, errors, requestId, retryAfter, rawBody),
            409 => new ConflictException(status, code, title, detail, errors, requestId, retryAfter, rawBody),
            400 or 422 => new ValidationException(status, code, title, detail, errors, requestId, retryAfter, rawBody),
            429 => new RateLimitException(status, code, title, detail, errors, requestId, retryAfter, rawBody),
            >= 500 => new ServerException(status, code, title, detail, errors, requestId, retryAfter, rawBody),
            _ => new ApiException(status, code, title, detail, errors, requestId, retryAfter, rawBody),
        };
    }

    private static string Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
}

public sealed class AuthenticationException : ApiException
{
    internal AuthenticationException(int s, string c, string t, string d, IReadOnlyList<FieldError> e, string r, double? ra, string b) : base(s, c, t, d, e, r, ra, b) { }
}
public sealed class PermissionException : ApiException
{
    internal PermissionException(int s, string c, string t, string d, IReadOnlyList<FieldError> e, string r, double? ra, string b) : base(s, c, t, d, e, r, ra, b) { }
}
public sealed class NotFoundException : ApiException
{
    internal NotFoundException(int s, string c, string t, string d, IReadOnlyList<FieldError> e, string r, double? ra, string b) : base(s, c, t, d, e, r, ra, b) { }
}
public sealed class ConflictException : ApiException
{
    internal ConflictException(int s, string c, string t, string d, IReadOnlyList<FieldError> e, string r, double? ra, string b) : base(s, c, t, d, e, r, ra, b) { }
}
/// <summary>400 and 422.</summary>
public sealed class ValidationException : ApiException
{
    internal ValidationException(int s, string c, string t, string d, IReadOnlyList<FieldError> e, string r, double? ra, string b) : base(s, c, t, d, e, r, ra, b) { }
}
public sealed class RateLimitException : ApiException
{
    internal RateLimitException(int s, string c, string t, string d, IReadOnlyList<FieldError> e, string r, double? ra, string b) : base(s, c, t, d, e, r, ra, b) { }
}
public sealed class ServerException : ApiException
{
    internal ServerException(int s, string c, string t, string d, IReadOnlyList<FieldError> e, string r, double? ra, string b) : base(s, c, t, d, e, r, ra, b) { }
}
