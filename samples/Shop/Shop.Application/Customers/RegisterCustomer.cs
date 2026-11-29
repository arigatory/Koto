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
        var email = Email.Create(command.Email);
        if (email.IsFailure) return email.Errors;

        if (await customers.IsRegisteredAsync(email.Value, ct))
            return new EmailAlreadyRegistered(email.Value.Address).ForField(nameof(command.Email));

        var registered = Customer.Register(email.Value);
        if (registered.IsFailure) return registered.Errors.ForField(nameof(command.Email));

        var customer = registered.Value;
        customers.Add(customer);
        return customer.Id.Value;
    }
}
