namespace Manteq;

public sealed class ManteqApiException : Exception
{
    public int Status { get; }
    public string Code { get; }
    public string? Param { get; }
    public string? RequestId { get; }
    public int? RetryAfterSeconds { get; }

    public ManteqApiException(int status, string code, string message, string? param = null, string? requestId = null, int? retryAfterSeconds = null) : base(message)
    {
        Status = status;
        Code = code;
        Param = param;
        RequestId = requestId;
        RetryAfterSeconds = retryAfterSeconds;
    }
}
