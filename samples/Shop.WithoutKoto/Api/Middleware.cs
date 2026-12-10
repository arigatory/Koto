using Shop.WithoutKoto.Domain;

namespace Shop.WithoutKoto.Api;

/// <summary>Takes the correlation id from the request, or makes one, and returns it with the response.</summary>
public sealed class CorrelationIdMiddleware(RequestDelegate next)
{
    public const string Key = "CorrelationId";
    private const string Header = "X-Correlation-ID";

    public async Task InvokeAsync(HttpContext http)
    {
        var correlationId = http.Request.Headers[Header].FirstOrDefault() ?? Guid.NewGuid().ToString("N");
        http.Items[Key] = correlationId;
        http.Response.Headers[Header] = correlationId;
        await next(http);
    }
}

#region snippet:error-handling
/// <summary>Turns exceptions into the envelope. The status of every rule is decided here, far from the rule.</summary>
public sealed class ErrorHandlingMiddleware(RequestDelegate next, ILogger<ErrorHandlingMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext http)
    {
        try
        {
            await next(http);
        }
        catch (SeveralRulesBrokenException several)
        {
            await WriteAsync(http, StatusOf(several.Errors[0]), several.Errors);
        }
        catch (ShopException broken)
        {
            await WriteAsync(http, StatusOf(broken), [broken]);
        }
        catch (Exception unexpected)
        {
            logger.LogError(unexpected, "Unhandled exception");
            http.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await http.Response.WriteAsJsonAsync(Reply.Fail(http,
                [new EnvelopeError("shop.server.unexpected", "Something went wrong.", null, new Dictionary<string, object?>())]));
        }
    }

    private static int StatusOf(ShopException error) => error switch
    {
        CustomerNotFoundException or OrderNotFoundException => StatusCodes.Status404NotFound,
        OrderAlreadyCancelledException or EmailAlreadyRegisteredException => StatusCodes.Status409Conflict,
        _ when error.Code.StartsWith("general.") || error.Code.StartsWith("validation.") => StatusCodes.Status400BadRequest,
        _ => StatusCodes.Status422UnprocessableEntity,
    };

    private static Task WriteAsync(HttpContext http, int status, IReadOnlyList<ShopException> errors)
    {
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(Reply.Fail(http, errors.Select(EnvelopeError.From)));
    }
}
#endregion
