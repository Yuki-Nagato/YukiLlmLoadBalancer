namespace YukiLlmLoadBalancer;

/// <summary>Errors in the format of the OpenAI API.</summary>
public static class ApiError {
    public static IResult Result(int status, string code, string message) {
        var type = status < 500 ? "invalid_request_error" : "server_error";
        return Results.Json(new { error = new { message, type, param = (string?)null, code } }, statusCode: status);
    }
}

/// <summary>Ends a chat request with an error that is shown to the client.</summary>
public sealed class ApiException(int status, string code, string message) : Exception(message) {
    public int Status => status;
    public IResult Result => ApiError.Result(status, code, Message);
}
