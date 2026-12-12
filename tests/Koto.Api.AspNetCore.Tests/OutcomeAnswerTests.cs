using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Api.AspNetCore.Tests;

public abstract record SignInOutcome : Outcome;

public sealed record SignedIn(string Token) : SignInOutcome;

public sealed record WrongPassword(int AttemptsLeft) : SignInOutcome;

public sealed record WrongCredentials(int AttemptsLeft) : Error("identity.credentials.wrong", "The email or the password is wrong.");

public sealed record TokenDto(string Token);

/// <summary>
/// Owner's decision A1 of round 4 for Minimal API and MVC: the step before the command is the code before
/// <c>SendAsync</c>, the step after it is the code after; <c>answer:</c> says what the client hears for each outcome.
/// </summary>
public class OutcomeAnswerTests
{
    private sealed class TestController : ControllerBase;

    private static HttpContext CreateHttpContext()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(FixedTimeProvider.Default));
        services.AddKotoAspNetCore();
        return new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
    }

    private static TestController CreateController() =>
        new() { ControllerContext = new ControllerContext { HttpContext = CreateHttpContext() } };

    // A method of a class, not a lambda: the domain map reads it, and the compiler infers TResult from it.
    private static AppResult<TokenDto> Answer(SignInOutcome outcome) => outcome switch
    {
        SignedIn signedIn => new TokenDto(signedIn.Token),
        WrongPassword wrong => new WrongCredentials(wrong.AttemptsLeft),
        _ => throw Outcome.Unanswered(outcome),
    };

    private static AppResult<NoBody> AnswerWithoutBody(SignInOutcome outcome) => outcome switch
    {
        SignedIn => NoBody.Value,
        WrongPassword wrong => new WrongCredentials(wrong.AttemptsLeft),
        _ => throw Outcome.Unanswered(outcome),
    };

    private static Task<AppResult<SignInOutcome>> Dispatched(SignInOutcome outcome) =>
        Task.FromResult(AppResult<SignInOutcome>.Success(outcome));

    // ── Minimal API ────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_outcome_answered_with_a_value_is_200_with_the_value()
    {
        var result = await Dispatched(new SignedIn("t-1")).ToHttpResultAsync(CreateHttpContext(), answer: Answer);

        result.Should().BeOfType<Ok<TokenDto>>().Which.Value.Should().Be(new TokenDto("t-1"));
    }

    [Fact]
    public async Task An_outcome_answered_with_an_error_is_its_envelope()
    {
        var result = await Dispatched(new WrongPassword(2)).ToHttpResultAsync(CreateHttpContext(), answer: Answer);

        var json = result.Should().BeOfType<JsonHttpResult<Envelope<object?>>>().Which;
        json.StatusCode.Should().Be(422);
        json.Value!.Errors.Should().ContainSingle().Which.Code.Should().Be("identity.credentials.wrong");
    }

    [Fact]
    public void A_refusal_of_the_command_is_answered_as_it_is()
    {
        var refused = AppResult<SignInOutcome>.Failure(EnrichedError.From(new TestError("identity.user.not-found", "nope")));

        var result = refused.ToHttpResult(CreateHttpContext(), answer: Answer);

        result.Should().BeOfType<JsonHttpResult<Envelope<object?>>>().Which.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task An_outcome_answered_with_NoBody_is_204()
    {
        var result = await Dispatched(new SignedIn("t-1")).ToHttpResultAsync(CreateHttpContext(), answer: AnswerWithoutBody);

        result.Should().BeOfType<NoContent>();
    }

    [Fact]
    public void An_outcome_mapped_without_an_answer_throws_instead_of_reaching_the_client()
    {
#pragma warning disable KOTO010   // the compiler stops it; this is the second line at run time
        var map = () => AppResult<SignInOutcome>.Success(new SignedIn("secret")).ToHttpResult(CreateHttpContext());
#pragma warning restore KOTO010

        map.Should().Throw<InvalidOperationException>().WithMessage("An outcome is not an answer: SignedIn*");
    }

    [Fact]
    public void An_outcome_without_an_answer_names_it()
    {
#pragma warning disable KOTO009   // the compiler stops it; this is the second line at run time
        var map = () => AppResult<SignInOutcome>.Success(new WrongPassword(1))
            .ToHttpResult<SignInOutcome, TokenDto>(CreateHttpContext(), answer: outcome => throw Outcome.Unanswered(outcome));
#pragma warning restore KOTO009

        map.Should().Throw<InvalidOperationException>().WithMessage("No answer for the outcome WrongPassword*");
    }

    // ── MVC ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_controller_answers_an_outcome_with_a_value()
    {
        var controller = CreateController();

        var result = await Dispatched(new SignedIn("t-1")).ToActionResultAsync(controller, answer: Answer);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(new TokenDto("t-1"));
    }

    [Fact]
    public async Task A_controller_answers_an_outcome_with_an_error()
    {
        var result = await Dispatched(new WrongPassword(0)).ToActionResultAsync(CreateController(), answer: Answer);

        var refusal = result.Result.Should().BeOfType<ObjectResult>().Which;
        refusal.StatusCode.Should().Be(422);
        refusal.Value.Should().BeOfType<Envelope<object?>>().Which.Errors.Should().ContainSingle()
            .Which.Code.Should().Be("identity.credentials.wrong");
    }

    [Fact]
    public async Task A_controller_answers_NoBody_with_204()
    {
        var result = await Dispatched(new SignedIn("t-1")).ToActionResultAsync(CreateController(), answer: AnswerWithoutBody);

        result.Result.Should().BeOfType<NoContentResult>();
    }

    [Fact]
    public void A_controller_refuses_to_send_an_outcome_as_it_is()
    {
#pragma warning disable KOTO010
        var map = () => AppResult<SignInOutcome>.Success(new SignedIn("secret")).ToActionResult(CreateController());
#pragma warning restore KOTO010

        map.Should().Throw<InvalidOperationException>().WithMessage("An outcome is not an answer: SignedIn*");
    }
}
