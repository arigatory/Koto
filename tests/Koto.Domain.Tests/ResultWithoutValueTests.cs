using AwesomeAssertions;
using Koto.Domain;

namespace Koto.Domain.Tests;

/// <summary><see cref="Result"/> — the outcome of an operation that returns no value (ADR-027).</summary>
public class ResultWithoutValueTests
{
    private static readonly Error A = new TestError("test.result.a", "A failed");
    private static readonly Error B = new TestError("test.result.b", "B failed");

    [Fact]
    public void Ok_is_a_success_without_errors()
    {
        Result result = Result.Ok;

        result.IsSuccess.Should().BeTrue();
        result.IsFailure.Should().BeFalse();
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public void Success_is_the_same_as_Ok()
    {
        Result.Success().Should().BeSameAs(Result.Ok);
    }

    [Fact]
    public void An_error_converts_implicitly_into_a_failure()
    {
        Result result = A;

        result.IsFailure.Should().BeTrue();
        result.FirstError.Should().BeSameAs(A);
        result.Errors.Should().ContainSingle();
    }

    [Fact]
    public void An_error_list_converts_implicitly_and_keeps_every_error()
    {
        Result result = new ErrorList<Error>([A, B]);

        result.Errors.Should().ContainInOrder(A, B);
        result.FirstError.Should().BeSameAs(A);
    }

    [Fact]
    public void Failure_factories_carry_one_or_many_errors()
    {
        Result.Failure(A).FirstError.Should().BeSameAs(A);
        Result.Failure([A, B]).Errors.Should().HaveCount(2);
        Result.Failure(new ErrorList<Error>([A, B])).Errors.Should().HaveCount(2);
    }

    [Fact]
    public void Failure_rejects_null_and_an_empty_list()
    {
        ((Action)(() => Result.Failure((Error)null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => Result.Failure(Array.Empty<Error>()))).Should().Throw<ArgumentException>();
        ((Action)(() => Result.Failure(ErrorList<Error>.Empty))).Should().Throw<ArgumentException>()
            .WithMessage("*Errors of a successful result*");
    }

    [Fact]
    public void FirstError_throws_on_success()
    {
        ((Func<Error>)(() => Result.Ok.FirstError)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Is_visible_through_IResultBase()
    {
        IResultBase failed = Result.Failure([A, B]);

        failed.IsFailure.Should().BeTrue();
        failed.Errors.Should().HaveCount(2);
    }

    [Fact]
    public async Task Match_and_MatchAsync_pick_the_branch()
    {
        Result failed = new ErrorList<Error>([A, B]);

        Result.Ok.Match(() => "ok", errors => $"failed:{errors.Count}").Should().Be("ok");
        failed.Match(() => "ok", errors => $"failed:{errors.Count}").Should().Be("failed:2");
        (await failed.MatchAsync(() => Task.FromResult("ok"), errors => $"failed:{errors.Count}")).Should().Be("failed:2");
        (await Result.Ok.MatchAsync(() => Task.FromResult("ok"), errors => Task.FromResult("failed"))).Should().Be("ok");
    }

    [Fact]
    public void Its_errors_propagate_into_a_result_with_a_value()
    {
        Result failed = new ErrorList<Error>([A, B]);

        Result<int> propagated = failed.Errors;

        propagated.Errors.Should().ContainInOrder(A, B);
    }

    [Fact]
    public void Errors_of_a_result_with_a_value_propagate_into_one_without()
    {
        var parsed = Result<int>.Failure([A, B]);

        Result propagated = parsed.Errors;

        propagated.Errors.Should().ContainInOrder(A, B);
    }

    [Fact]
    public void Combine_of_any_results_is_a_result_without_a_value()
    {
        Result allGood = Result.Combine(Result<int>.Success(1), Result.Ok);
        Result mixed = Result.Combine(Result<int>.Failure(A), Result.Ok, Result.Failure(B));

        allGood.IsSuccess.Should().BeTrue();
        mixed.Errors.Should().ContainInOrder(A, B);
    }

    // The shape the README promises: no Unit in the signature, no Unit.Value at the end.
    private sealed class Door
    {
        public bool IsOpen { get; private set; }

        public Result Open()
        {
            if (IsOpen) return A;

            IsOpen = true;
            return Result.Ok;
        }
    }

    [Fact]
    public void A_domain_operation_reads_without_Unit()
    {
        var door = new Door();

        door.Open().IsSuccess.Should().BeTrue();
        door.Open().FirstError.Should().BeSameAs(A);
    }
}
