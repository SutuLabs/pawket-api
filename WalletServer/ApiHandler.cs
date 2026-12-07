namespace WalletServer;

public sealed record ApiResponse(int StatusCode, object? Value = null, string? ContentType = null);

public abstract class ApiHandler
{
    internal HttpContext HttpContext { get; set; } = null!;
    protected HttpResponse Response => HttpContext.Response;

    protected static ApiResponse Ok(object? value = null) => new(200, value);
    protected static ApiResponse BadRequest(object? value = null) => new(400, value);
    protected static ApiResponse Conflict(object? value = null) => new(409, value);
    protected static ApiResponse StatusCode(int code, object? value = null) => new(code, value);
    protected static ApiResponse Content(string value, string contentType) => new(200, value, contentType);
}
