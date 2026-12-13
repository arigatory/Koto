using Koto.Api.FastEndpoints.Endpoints;
using Koto.Application;
using Koto.Domain;
using Shop.Application.Customers;
using Shop.Application.Orders;
using Shop.Domain.Orders;

namespace Shop.Api.Endpoints;

// An endpoint names the route. Binding, dispatching, the answer (the result itself, 204 without a value, the envelope of a
// refusal) and the HTTP status are Koto's job.

public sealed class RegisterCustomerEndpoint : CommandEndpoint<RegisterCustomerCommand, Guid>
{
    public override void Configure()
    {
        Post("/customers");
        AllowAnonymous();
    }
}

public sealed class PlaceOrderEndpoint : CommandEndpoint<PlaceOrderCommand, Guid>
{
    public override void Configure()
    {
        Post("/orders");
        AllowAnonymous();
    }
}

#region snippet:endpoint
public sealed class CancelOrderEndpoint : CommandEndpoint<CancelOrderCommand>
{
    public override void Configure()
    {
        Post("/orders/{orderId}/cancel");
        AllowAnonymous();
    }
}
#endregion

public sealed record DiscountDto(int DiscountPercent);

// A command with an outcome: every ending commits, and the endpoint says what the client hears. The steps around the
// command belong to the HTTP boundary: a limit by the client's address before it, the guess kept or given back after it.
#region snippet:outcome-endpoint
public sealed class ApplyPromoCodeEndpoint(PromoCodeGuesses guesses)
    : CommandEndpoint<ApplyPromoCodeCommand, PromoCodeOutcome, DiscountDto>
{
    private PromoCodeGuesses.Guess? _guess;

    public override void Configure()
    {
        Post("/orders/{orderId}/promo-code");
        AllowAnonymous();
    }

    protected override Task<AppResult> CheckAsync(ApplyPromoCodeCommand command, CancellationToken ct)
    {
        _guess = guesses.Take(HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        if (_guess is null) return Task.FromResult<AppResult>(new TooManyPromoCodeGuesses());

        // Given back when the response is done, unless kept — also when the command throws and AfterAsync never runs.
        HttpContext.Response.RegisterForDispose(_guess);
        return Task.FromResult(AppResult.Ok);
    }

    protected override Task AfterAsync(ApplyPromoCodeCommand command, AppResult<PromoCodeOutcome> result, CancellationToken ct)
    {
        if (result.IsSuccess && result.Value is PromoCodeUnknown) _guess!.Keep();
        return Task.CompletedTask;
    }

    protected override AppResult<DiscountDto> Answer(PromoCodeOutcome outcome) => outcome switch
    {
        PromoCodeApplied applied => new DiscountDto(applied.DiscountPercent),
        PromoCodeUnknown unknown => new PromoCodeNotFound(unknown.AttemptsLeft),
        _ => throw Outcome.Unanswered(outcome),
    };
}
#endregion

public sealed class GetOrderEndpoint : QueryEndpoint<GetOrderQuery, OrderDto>
{
    public override void Configure()
    {
        Get("/orders/{orderId}");
        AllowAnonymous();
    }
}

// A read model behind a GET: one read by key. The answer carries an ETag, and a client that has it gets 304 without a body.
#region snippet:read-model-endpoint
public sealed class GetCustomerOrdersEndpoint : QueryEndpoint<GetCustomerOrdersQuery, CustomerOrders>
{
    public override void Configure()
    {
        Get("/customers/{customerId}/orders");
        AllowAnonymous();
    }
}
#endregion
