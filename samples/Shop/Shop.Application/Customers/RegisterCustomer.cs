using FluentValidation;
using Koto.Application;
using Koto.Domain;
using Koto.Validation;
using Shop.Domain.Customers;

namespace Shop.Application.Customers;

public sealed record RegisterCustomerCommand(string Email) : ICommand<Guid>;

public sealed record EmailAlreadyRegistered(string Email)
    : Error("shop.email.already-registered", "A customer with this email address is already registered.");

#region snippet:validator
public sealed class RegisterCustomerValidator : AbstractValidator<RegisterCustomerCommand>
{
    public RegisterCustomerValidator() =>
        RuleFor(command => command.Email).MustBeValueObject(Email.Create);
}
#endregion

public sealed class RegisterCustomerHandler(ICustomerRepository customers)
    : ICommandHandler<RegisterCustomerCommand, Guid>
{
    public async Task<AppResult<Guid>> HandleAsync(RegisterCustomerCommand command, CancellationToken ct = default)
    {
        // The validator has parsed it already: a malformed address never reaches the handler.
#pragma warning disable KOTO005 // checked by RegisterCustomerValidator before the handler runs
        var email = Email.Create(command.Email).Value;
#pragma warning restore KOTO005

        if (await customers.IsRegisteredAsync(email, ct))
            return new EmailAlreadyRegistered(email.Address).ForField(nameof(command.Email));

        var registered = Customer.Register(email);
        if (registered.IsFailure) return registered.Errors.ForField(nameof(command.Email));

        var customer = registered.Value;
        customers.Add(customer);
        return customer.Id.Value;
    }
}
