using FluentValidation;
using Koto.Application;

namespace StartupApp;

/// <summary>A service the host may forget to register.</summary>
public interface IGreeter
{
    string Greet(string name);
}

public sealed class PoliteGreeter : IGreeter
{
    public string Greet(string name) => $"Hello, {name}";
}

public sealed record GreetCommand(string Name) : ICommand<string>;

public sealed class GreetHandler(IGreeter greeter, TimeProvider clock) : ICommandHandler<GreetCommand, string>
{
    public Task<AppResult<string>> HandleAsync(GreetCommand command, CancellationToken ct = default) =>
        Task.FromResult<AppResult<string>>($"{greeter.Greet(command.Name)} at {clock.GetUtcNow():HH:mm}");
}

public sealed class GreetValidator : AbstractValidator<GreetCommand>
{
    public GreetValidator() => RuleFor(command => command.Name).NotEmpty();
}

public sealed record LineDto(string Sku, int Quantity);

public sealed record PlaceCommand(IReadOnlyList<LineDto> Lines) : ICommand;

public sealed class PlaceHandler : ICommandHandler<PlaceCommand>
{
    public Task<AppResult> HandleAsync(PlaceCommand command, CancellationToken ct = default) =>
        Task.FromResult(AppResult.Ok);
}

public sealed class PlaceValidator : AbstractValidator<PlaceCommand>
{
    public PlaceValidator() => RuleForEach(command => command.Lines).SetValidator(new LineValidator());
}

/// <summary>A child validator: it validates part of a command, which is fine.</summary>
public sealed class LineValidator : AbstractValidator<LineDto>
{
    public LineValidator() => RuleFor(line => line.Quantity).GreaterThan(0);
}

/// <summary>A projection of a read model the scan finds; it needs the greeter, as the handler does.</summary>
public sealed class GreetingsProjection(IGreeter greeter) : IReadModelProjection<string>
{
    public Task<AppResult> RefreshAsync(IReadOnlyCollection<string> names, CancellationToken ct) =>
        Task.FromResult(names.All(name => greeter.Greet(name).Length > 0) ? AppResult.Ok : AppResult.Ok);
}
