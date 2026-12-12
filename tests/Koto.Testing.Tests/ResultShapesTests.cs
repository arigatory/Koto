using AwesomeAssertions;
using Koto.Application;
using Koto.Testing.Architecture;

namespace Koto.Testing.Tests;

public sealed record ImportSummary(bool Success, IReadOnlyList<string> Errors);

public sealed record ImportRowsCommand(string File) : ICommand<ImportSummary>;

public sealed record OrderSummary(Guid Id, bool Success);

public sealed record GetOrderSummaryQuery(Guid Id) : IQuery<OrderSummary>;

/// <summary>ADR-041, risk 2: a result shaped like the envelope is read as a refusal.</summary>
public class ResultShapesTests
{
    [Fact]
    public void A_result_with_success_and_errors_is_named_with_its_request()
    {
        var act = () => ResultShapes.ShouldNotLookLikeTheEnvelope(typeof(ResultShapesTests).Assembly);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*ImportSummary (the result of ImportRowsCommand)*")
            .Which.Message.Should().NotContain(nameof(OrderSummary));
    }

    [Fact]
    public void An_assembly_without_such_results_passes() =>
        ResultShapes.ShouldNotLookLikeTheEnvelope(typeof(ICommand).Assembly);
}
