using Koto.Application;
using Shop.Domain.Orders;

namespace Shop.Application.Orders;

/// <summary>The promo codes the shop gives out.</summary>
public interface IPromoCodes
{
    Task<PromoCode?> FindAsync(string code, CancellationToken ct = default);
}

#region snippet:outcome-handler
public sealed record ApplyPromoCodeCommand(Guid OrderId, string Code) : ICommand<PromoCodeOutcome>;

public sealed class ApplyPromoCodeHandler(IOrderRepository orders, IPromoCodes promoCodes)
    : ICommandHandler<ApplyPromoCodeCommand, PromoCodeOutcome>
{
    public async Task<AppResult<PromoCodeOutcome>> HandleAsync(ApplyPromoCodeCommand command, CancellationToken ct = default)
    {
        var order = await orders.GetByIdAsync(new OrderId(command.OrderId), ct);
        if (order is null) return new OrderNotFound(command.OrderId);

        return order.ApplyPromoCode(await promoCodes.FindAsync(command.Code, ct));
    }
}
#endregion
