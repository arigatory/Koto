using FluentValidation;

namespace MisplacedValidator;

public sealed record CancelRequest(string Reason);

public sealed class CancelRequestValidator : AbstractValidator<CancelRequest>
{
    public CancelRequestValidator() => RuleFor(request => request.Reason).NotEmpty();
}
