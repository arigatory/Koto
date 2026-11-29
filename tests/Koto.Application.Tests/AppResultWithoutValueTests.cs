using AwesomeAssertions;
using Koto.Domain;

namespace Koto.Application.Tests;

/// <summary><see cref="AppResult"/> — the answer of a use case that returns no value (ADR-027).</summary>
public class AppResultWithoutValueTests
{
    private static readonly Error A = new TestError("test.app.a", "A");
    private static readonly Error B = new TestError("test.app.b", "B");
    private static readonly EnrichedError EA = A.Enrich();
    private static readonly EnrichedError EB = B.Enrich();

    [Fact]
    public void Ok_is_a_success_without_errors()
    {
        AppResult result = AppResult.Ok;

        result.IsSuccess.Should().BeTrue();
        result.IsFailure.Should().BeFalse();
        result.Errors.Should().BeEmpty();
        AppResult.Success().Should().BeSameAs(AppResult.Ok);
    }

    [Fact]
    public void Failure_factories_carry_one_or_many_enriched_errors()
    {
        AppResult.Failure(EA).FirstError.Should().Be(EA);
        AppResult.Failure([EA, EB]).Errors.Should().HaveCount(2);
        AppResult.Failure(new ErrorList<EnrichedError>([EA, EB])).Errors.Should().HaveCount(2);
    }

    [Fact]
    public void Failure_rejects_an_empty_list_and_FirstError_throws_on_success()
    {
        ((Action)(() => AppResult.Failure(Array.Empty<EnrichedError>()))).Should().Throw<ArgumentException>();
        ((Func<EnrichedError>)(() => AppResult.Ok.FirstError)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Enriched_errors_convert_implicitly()
    {
        AppResult fromError = EA;
        AppResult fromList = new ErrorList<EnrichedError>([EA, EB]);

        fromError.FirstError.Should().BeSameAs(EA);
        fromList.Errors.Should().HaveCount(2);
    }

    [Fact]
    public void A_plain_error_converts_implicitly_and_is_wrapped_without_additions()
    {
        AppResult result = A;

        result.FirstError.Inner.Should().BeSameAs(A);
        result.FirstError.Field.Should().BeNull();
    }

    [Fact]
    public void A_plain_error_list_converts_implicitly_and_keeps_every_error()
    {
        AppResult result = new ErrorList<Error>([A, B]);

        result.Errors.Select(e => e.Inner).Should().ContainInOrder(A, B);
    }

    [Fact]
    public void A_domain_result_converts_implicitly_whether_it_succeeded_or_failed()
    {
        AppResult ok = Result.Ok;
        AppResult failed = Result.Failure([A, B]);

        ok.IsSuccess.Should().BeTrue();
        failed.Errors.Select(e => e.Inner).Should().ContainInOrder(A, B);
    }

    [Fact]
    public void An_error_bound_to_a_field_keeps_the_field_on_its_way_in()
    {
        Result domain = Result.Failure(A).ForField("email");

        AppResult result = domain;

        result.FirstError.Field.Should().Be("email");
        result.FirstError.Inner.Should().BeSameAs(A);
    }

    [Fact]
    public void Enrich_is_still_available_as_the_explicit_form()
    {
        AppResult result = Result.Failure(A).Enrich();

        result.FirstError.Inner.Should().BeSameAs(A);
    }

    [Fact]
    public async Task Match_and_MatchAsync_pick_the_branch()
    {
        AppResult failed = new ErrorList<EnrichedError>([EA, EB]);

        AppResult.Ok.Match(() => "ok", errors => $"failed:{errors.Count}").Should().Be("ok");
        failed.Match(() => "ok", errors => $"failed:{errors.Count}").Should().Be("failed:2");
        (await failed.MatchAsync(() => Task.FromResult("ok"), errors => $"failed:{errors.Count}")).Should().Be("failed:2");
        (await AppResult.Ok.MatchAsync(() => Task.FromResult("ok"), errors => Task.FromResult("failed"))).Should().Be("ok");
    }

    [Fact]
    public void Implements_IResultBase_and_IAppResultFactory()
    {
        ((IResultBase)AppResult.Failure(EA)).Errors.Should().ContainSingle();
        CreateFailure<AppResult>([EA, EB]).Errors.Should().HaveCount(2);
    }

    private static TResult CreateFailure<TResult>(IReadOnlyList<EnrichedError> errors)
        where TResult : IResultBase, IAppResultFactory<TResult> =>
        TResult.FromErrors(errors);
}
