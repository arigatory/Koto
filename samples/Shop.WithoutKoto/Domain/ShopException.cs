namespace Shop.WithoutKoto.Domain;

// Without a result type a broken rule is an exception. Every rule needs a class that carries what the
// client must learn: a stable code, a message, the data, and — decided somewhere — an HTTP status.

#region snippet:errors
public abstract class ShopException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;

    /// <summary>The request field the error belongs to; set by whoever knows the request.</summary>
    public string? Field { get; set; }

    /// <summary>The data of the rule, by wire name. Kept in sync with the constructor by hand.</summary>
    public virtual IReadOnlyDictionary<string, object?> Details { get; } = new Dictionary<string, object?>();
}

public sealed class OrderHasNoLinesException()
    : ShopException("shop.order.no-lines", "An order needs at least one line.");

public sealed class OrderHasTooManyLinesException(int maxLines)
    : ShopException("shop.order.too-many-lines", $"An order can hold at most {maxLines} lines.")
{
    public override IReadOnlyDictionary<string, object?> Details { get; } =
        new Dictionary<string, object?> { ["maxLines"] = maxLines };
}

public sealed class OrderAlreadyCancelledException(Guid orderId)
    : ShopException("shop.order.already-cancelled", "The order is already cancelled.")
{
    public override IReadOnlyDictionary<string, object?> Details { get; } =
        new Dictionary<string, object?> { ["orderId"] = orderId };
}

public sealed class CancellationWindowClosedException(DateTimeOffset closedAt)
    : ShopException("shop.order.cancellation-window-closed", "It is too late to cancel this order.")
{
    public override IReadOnlyDictionary<string, object?> Details { get; } =
        new Dictionary<string, object?> { ["closedAt"] = closedAt };
}
#endregion

public sealed class OrderLineHasNoProductException()
    : ShopException("shop.order-line.no-product", "A line needs a product.");

public sealed class QuantityMustBePositiveException(int quantity)
    : ShopException("shop.order-line.quantity-not-positive", "The quantity must be at least one.")
{
    public override IReadOnlyDictionary<string, object?> Details { get; } =
        new Dictionary<string, object?> { ["quantity"] = quantity };
}

/// <summary>A request left out a value it must carry; which one is said by <see cref="ShopException.Field"/>.</summary>
public sealed class ValueIsRequiredException()
    : ShopException("general.value.is-required", "A value is required.");

public sealed class StaffCannotRegisterAsCustomersException()
    : ShopException("shop.customer.staff-address", "A staff address cannot be used to register as a customer.");

public sealed class EmailIsMalformedException()
    : ShopException("shop.email.malformed", "This does not look like an email address.");

public sealed class EmailAlreadyRegisteredException(string email)
    : ShopException("shop.email.already-registered", "A customer with this email address is already registered.")
{
    public override IReadOnlyDictionary<string, object?> Details { get; } =
        new Dictionary<string, object?> { ["email"] = email };
}

public sealed class CustomerNotFoundException(Guid customerId)
    : ShopException("shop.customer.not-found", "This customer is not registered.")
{
    public override IReadOnlyDictionary<string, object?> Details { get; } =
        new Dictionary<string, object?> { ["customerId"] = customerId };
}

public sealed class OrderNotFoundException(Guid orderId)
    : ShopException("shop.order.not-found", "There is no such order.")
{
    public override IReadOnlyDictionary<string, object?> Details { get; } =
        new Dictionary<string, object?> { ["orderId"] = orderId };
}

/// <summary>A paging rule of a request; the code repeats the one FluentValidation would give.</summary>
public sealed class PagingRuleBrokenException(string rule, string message)
    : ShopException($"validation.{rule}.failed", message);

/// <summary>Several broken rules at once: an exception carries one failure, so a list needs its own exception.</summary>
public sealed class SeveralRulesBrokenException(IReadOnlyList<ShopException> errors)
    : Exception("Several rules are broken.")
{
    public IReadOnlyList<ShopException> Errors { get; } = errors;
}
