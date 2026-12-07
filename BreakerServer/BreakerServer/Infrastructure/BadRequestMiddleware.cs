using MessagePack;

namespace BreakerServer.Infrastructure;

public sealed class BadRequestMiddleware(
    RequestDelegate next,
    ILogger<BadRequestMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Exception ex) when (IsBadRequest(ex))
        {
            if (context.Response.HasStarted) throw;

            logger.LogDebug(ex, "Rejected malformed request");
            context.Response.Clear();
            context.Response.StatusCode = StatusOf(ex);
            await context.Response.WriteAsJsonAsync(
                new { error = "The request body is invalid." },
                context.RequestAborted);
        }
    }

    /// <summary>The status the client gets when a request ends in this exception.</summary>
    public static int StatusOf(Exception ex) => ex switch
    {
        BadHttpRequestException badRequest => badRequest.StatusCode,
        _ when IsBadRequest(ex) => StatusCodes.Status400BadRequest,
        _ => StatusCodes.Status500InternalServerError
    };

    private static bool IsBadRequest(Exception ex) => ex is
        BadHttpRequestException or
        InvalidDataException or
        MessagePackSerializationException or
        FormatException or
        OverflowException or
        InvalidCastException;
}
