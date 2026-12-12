using AwesomeAssertions;
using Microsoft.CodeAnalysis;

namespace Koto.Analyzers.Tests;

/// <summary>
/// KOTO009 — an answer names every outcome of a command, and an outcome is sealed and lives next to its base;
/// KOTO010 — an outcome is never sent as the answer itself (owner's decision A1 of round 4).
/// </summary>
public class OutcomeAnswerTests
{
    // The endpoint types and the mappers, declared under their real names: the analyzer knows them by name.
    private const string Stubs = """
        namespace Koto.Api.FastEndpoints.Endpoints
        {
            using System.Threading;
            using System.Threading.Tasks;
            using Koto.Application;
            using Koto.Domain;

            public abstract class CommandEndpoint<TCommand, TResult> where TCommand : ICommand<TResult> { }

            public abstract class MappedCommandEndpoint<TRequest, TCommand, TResult> where TCommand : ICommand<TResult> { }

            public abstract class CommandEndpoint<TCommand, TOutcome, TResult> where TCommand : ICommand<TOutcome> where TOutcome : Outcome
            {
                protected abstract AppResult<TResult> Answer(TOutcome outcome);
            }

            public abstract class MappedCommandEndpoint<TRequest, TCommand, TOutcome, TResult> where TCommand : ICommand<TOutcome> where TOutcome : Outcome
            {
                protected abstract AppResult<TResult> Answer(TOutcome outcome);
            }
        }

        namespace Koto.Api.AspNetCore
        {
            using System;
            using System.Threading.Tasks;
            using Koto.Application;
            using Koto.Domain;

            public sealed class HttpContext { }
            public interface IResult { }
            public sealed record NoBody { public static NoBody Value { get; } = new(); }

            public static class ResultHttpResultExtensions
            {
                public static IResult ToHttpResult<T>(this AppResult<T> result, HttpContext httpContext, string? correlationId = null) => null!;
                public static IResult ToHttpResult<TOutcome, TResult>(this AppResult<TOutcome> result, HttpContext httpContext,
                    Func<TOutcome, AppResult<TResult>> answer, string? correlationId = null) where TOutcome : Outcome => null!;
                public static Task<IResult> ToHttpResultAsync<T>(this Task<AppResult<T>> pending, HttpContext httpContext, string? correlationId = null) => null!;
                public static Task<IResult> ToHttpResultAsync<TOutcome, TResult>(this Task<AppResult<TOutcome>> pending, HttpContext httpContext,
                    Func<TOutcome, AppResult<TResult>> answer, string? correlationId = null) where TOutcome : Outcome => null!;
            }
        }

        namespace Sample
        {
            using Koto.Application;
            using Koto.Domain;

            public abstract record SignInOutcome : Outcome;
            public sealed record SignedIn(string Token) : SignInOutcome;
            public sealed record WrongPassword(int AttemptsLeft) : SignInOutcome;
            public abstract record Blocked : SignInOutcome;
            public sealed record AccountLocked : Blocked;
            public sealed record AccountDisabled : Blocked;

            public sealed record SignIn(string Email, string Password) : ICommand<SignInOutcome>;
            public sealed record TokenDto(string Token);
            public sealed record WrongCredentials(int AttemptsLeft) : Error("identity.credentials.wrong", "Wrong.");
            public sealed record AccountIsBlocked() : Error("identity.account.blocked", "Blocked.");
        }

        """;

    private static Task<IReadOnlyList<Found>> Analyze(string code, string? library = null) =>
        Analyzed.Sources([Stubs, "using System;\nusing System.Threading.Tasks;\nusing Koto.Application;\nusing Koto.Domain;\n" +
                                 "using Koto.Api.AspNetCore;\nusing Koto.Api.FastEndpoints.Endpoints;\n\nnamespace Sample;\n\n" + code],
            library: library);

    // ── KOTO009: every outcome is answered ──────────────────────────────────────

    [Fact]
    public async Task An_answer_that_names_every_outcome_is_fine()
    {
        var found = await Analyze("""
            public sealed class SignInEndpoint : CommandEndpoint<SignIn, SignInOutcome, TokenDto>
            {
                protected override AppResult<TokenDto> Answer(SignInOutcome outcome) => outcome switch
                {
                    SignedIn signedIn => new TokenDto(signedIn.Token),
                    WrongPassword wrong => new WrongCredentials(wrong.AttemptsLeft),
                    AccountLocked or AccountDisabled => new AccountIsBlocked(),
                    _ => throw Outcome.Unanswered(outcome),
                };
            }
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task An_abstract_outcome_between_does_not_answer_its_descendants()
    {
        // Owner's decision 8 of round 4: each concrete outcome is named, so a new one under Blocked is an error to read.
        var found = await Analyze("""
            public sealed class SignInEndpoint : CommandEndpoint<SignIn, SignInOutcome, TokenDto>
            {
                protected override AppResult<TokenDto> Answer(SignInOutcome outcome) => outcome switch
                {
                    SignedIn signedIn => new TokenDto(signedIn.Token),
                    WrongPassword wrong => new WrongCredentials(wrong.AttemptsLeft),
                    Blocked => new AccountIsBlocked(),
                    _ => throw Outcome.Unanswered(outcome),
                };
            }
            """);

        found.Select(f => f.Id).Should().Equal("KOTO009", "KOTO009");
        found.Select(f => f.Message).Should().Contain(m => m.Contains("does not answer 'AccountDisabled'"))
            .And.Contain(m => m.Contains("does not answer 'AccountLocked'"));
    }

    [Fact]
    public async Task An_answer_that_leaves_an_outcome_to_the_discard_is_an_error()
    {
        var found = await Analyze("""
            public sealed class SignInEndpoint : CommandEndpoint<SignIn, SignInOutcome, TokenDto>
            {
                protected override AppResult<TokenDto> Answer(SignInOutcome outcome) => outcome switch
                {
                    SignedIn signedIn => new TokenDto(signedIn.Token),
                    AccountLocked => new AccountIsBlocked(),
                    _ => new WrongCredentials(0),
                };
            }
            """);

        found.Select(f => (f.Id, f.Code, f.Severity)).Should().Equal(
            ("KOTO009", "Answer", DiagnosticSeverity.Error),
            ("KOTO009", "Answer", DiagnosticSeverity.Error));
        found[0].Message.Should().Be(
            "'SignInEndpoint.Answer' does not answer 'AccountDisabled': the command commits it and the client would get 500. " +
            "Name it in a pattern ('AccountDisabled … =>'); '_', 'default' and an abstract outcome do not count.");
        found[1].Message.Should().Contain("does not answer 'WrongPassword'");
    }

    [Fact]
    public async Task Case_labels_and_is_checks_name_outcomes_too()
    {
        var found = await Analyze("""
            public sealed class SignInEndpoint : MappedCommandEndpoint<string, SignIn, SignInOutcome, NoBody>
            {
                protected override AppResult<NoBody> Answer(SignInOutcome outcome)
                {
                    if (outcome is SignedIn) return NoBody.Value;
                    switch (outcome)
                    {
                        case WrongPassword wrong: return new WrongCredentials(wrong.AttemptsLeft);
                        case AccountLocked:
                        case AccountDisabled: return new AccountIsBlocked();
                        default: throw Outcome.Unanswered(outcome);
                    }
                }
            }
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task An_answer_passed_to_a_mapper_names_every_outcome()
    {
        var found = await Analyze("""
            public static class SignInApi
            {
                public static Task<IResult> Lambda(Task<AppResult<SignInOutcome>> pending, HttpContext http) =>
                    pending.ToHttpResultAsync(http, answer: (SignInOutcome outcome) => outcome switch
                    {
                        SignedIn signedIn => AppResult<TokenDto>.Success(new TokenDto(signedIn.Token)),
                        _ => throw Outcome.Unanswered(outcome),
                    });

                public static Task<IResult> Method(Task<AppResult<SignInOutcome>> pending, HttpContext http) =>
                    pending.ToHttpResultAsync(http, answer: Answer);

                private static AppResult<TokenDto> Answer(SignInOutcome outcome) => outcome switch
                {
                    SignedIn signedIn => new TokenDto(signedIn.Token),
                    WrongPassword wrong => new WrongCredentials(wrong.AttemptsLeft),
                    AccountLocked or AccountDisabled => new AccountIsBlocked(),
                    _ => throw Outcome.Unanswered(outcome),
                };

                public static Task<IResult> Forgetful(Task<AppResult<SignInOutcome>> pending, HttpContext http) =>
                    pending.ToHttpResultAsync(http, answer: Short);

                private static AppResult<NoBody> Short(SignInOutcome outcome) =>
                    outcome is SignedIn or WrongPassword or AccountDisabled ? NoBody.Value : new AccountIsBlocked();
            }
            """);

        found.Select(f => f.Id).Should().Equal("KOTO009", "KOTO009", "KOTO009", "KOTO009");
        found.Take(3).Should().AllSatisfy(f => f.Code.Should().StartWith("answer: (SignInOutcome outcome) =>"));
        found.Take(3).Select(f => f.Message).Should().Contain(m => m.Contains("'ToHttpResultAsync' does not answer 'AccountDisabled'"))
            .And.Contain(m => m.Contains("does not answer 'AccountLocked'"))
            .And.Contain(m => m.Contains("does not answer 'WrongPassword'"));
        // A method group is checked where it is declared: Answer names every outcome, Short forgets one.
        found[3].Code.Should().Be("Short");
        found[3].Message.Should().StartWith("'SignInApi.Short' does not answer 'AccountLocked'");
    }

    // ── KOTO009: the shape of an outcome ────────────────────────────────────────

    [Fact]
    public async Task A_concrete_outcome_that_is_not_sealed_is_an_error()
    {
        var found = await Analyze("""
            public abstract record PayOutcome : Outcome;
            public record Paid(decimal Amount) : PayOutcome;
            public sealed record PaidTwice(decimal Amount) : Paid(Amount);
            """);

        found.Select(f => (f.Id, f.Code)).Should().Equal(("KOTO009", "Paid"));
        found[0].Message.Should().Be("'Paid' is a concrete outcome: make it sealed, so that an answer can name every outcome");
    }

    [Fact]
    public async Task An_outcome_derived_from_an_outcome_of_another_assembly_is_an_error()
    {
        var found = await Analyze(
            "public sealed record Refunded : Contracts.PayOutcome;",
            library: "namespace Contracts; public abstract record PayOutcome : Koto.Domain.Outcome;");

        found.Select(f => (f.Id, f.Code)).Should().Equal(("KOTO009", "Refunded"));
        found[0].Message.Should().Be(
            "'Refunded' derives from the outcome 'PayOutcome' of another assembly: declare it next to 'PayOutcome', " +
            "where the answers look for the outcomes");
    }

    // ── KOTO010: an outcome is not an answer ────────────────────────────────────

    [Fact]
    public async Task An_endpoint_of_the_old_form_with_an_outcome_is_an_error()
    {
        var found = await Analyze("""
            public sealed class SignInEndpoint : CommandEndpoint<SignIn, SignInOutcome>;
            public sealed class MappedSignInEndpoint : MappedCommandEndpoint<string, SignIn, SignInOutcome>;
            public sealed record Ping : ICommand<string>;
            public sealed class PingEndpoint : CommandEndpoint<Ping, string>;
            """);

        found.Select(f => (f.Id, f.Code, f.Severity)).Should().Equal(
            ("KOTO010", "SignInEndpoint", DiagnosticSeverity.Error),
            ("KOTO010", "MappedSignInEndpoint", DiagnosticSeverity.Error));
        found[0].Message.Should().Be(
            "'SignInEndpoint' would send the outcome 'SignInOutcome' to the client as it is: an outcome is not an answer. " +
            "Use CommandEndpoint<TCommand, TOutcome, TResult> (MappedCommandEndpoint<TRequest, TCommand, TOutcome, TResult>) " +
            "and answer each outcome.");
    }

    [Fact]
    public async Task A_mapper_without_an_answer_on_an_outcome_is_an_error()
    {
        var found = await Analyze("""
            public static class SignInApi
            {
                public static Task<IResult> Post(Task<AppResult<SignInOutcome>> pending, HttpContext http) => pending.ToHttpResultAsync(http);
                public static IResult Done(AppResult<SignedIn> result, HttpContext http) => result.ToHttpResult(http);
                public static IResult Fine(AppResult<string> result, HttpContext http) => result.ToHttpResult(http);
            }
            """);

        found.Select(f => (f.Id, f.Code)).Should().Equal(
            ("KOTO010", "pending.ToHttpResultAsync(http)"),
            ("KOTO010", "result.ToHttpResult(http)"));
        found[0].Message.Should().Be(
            "'ToHttpResultAsync' would send the outcome 'SignInOutcome' to the client as it is: an outcome is not an answer. " +
            "Pass answer: and answer each outcome.");
    }
}
