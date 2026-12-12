using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using FastEndpoints;
using Koto.Api.AspNetCore;
using Koto.Api.FastEndpoints.Endpoints;
using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using App = Koto.Application;

namespace Koto.Api.FastEndpoints.Tests;

// ── What the endpoints below record ─────────────────────────────────────────────

/// <summary>What the steps of the endpoints saw, in order.</summary>
public sealed class StepLog
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public void Add(string line) => Lines.Enqueue(line);
}

public sealed record StepsTooMany() : Error("steps.attempts.rate-limited", "Too many attempts.");

public sealed record StepsRefused() : Error("steps.order.refused", "Refused.");

public sealed record WrongCode(int AttemptsLeft) : Error("steps.code.wrong", "The code is wrong.");

// ── A command without a value ───────────────────────────────────────────────────

public sealed record StepVoidCommand(string Name) : App.ICommand;

public sealed class StepVoidEndpoint : CommandEndpoint<StepVoidCommand>
{
    public override void Configure()
    {
        Post("/steps/void");
        AllowAnonymous();
    }

    protected override Task<AppResult> CheckAsync(StepVoidCommand command, CancellationToken ct)
    {
        Resolve<StepLog>().Add($"check {command.Name}");
        return Task.FromResult<AppResult>(command.Name == "blocked" ? new StepsTooMany() : AppResult.Ok);
    }

    protected override Task AfterAsync(StepVoidCommand command, AppResult result, CancellationToken ct)
    {
        Resolve<StepLog>().Add($"after {command.Name} {(result.IsSuccess ? "ok" : result.FirstError.Code)}");
        if (command.Name == "after-throws")
            throw new InvalidOperationException("the counter is down");
        return Task.CompletedTask;
    }
}

// ── A command with a value ──────────────────────────────────────────────────────

public sealed record StepValueCommand(string Name) : App.ICommand<string>;

public sealed class StepValueEndpoint : CommandEndpoint<StepValueCommand, string>
{
    public override void Configure()
    {
        Post("/steps/value");
        AllowAnonymous();
    }

    protected override Task AfterAsync(StepValueCommand command, AppResult<string> result, CancellationToken ct)
    {
        Resolve<StepLog>().Add($"after {command.Name} {(result.IsSuccess ? result.Value : result.FirstError.Code)}");
        return Task.CompletedTask;
    }
}

// ── Mapped forms: the check gets the built command ──────────────────────────────

public sealed record StepMappedRequest(string Name);

public sealed record StepMappedCommand(string Name, string Client) : App.ICommand;

public sealed class StepMappedEndpoint : MappedCommandEndpoint<StepMappedRequest, StepMappedCommand>
{
    public override void Configure()
    {
        Post("/steps/mapped");
        AllowAnonymous();
    }

    protected override StepMappedCommand ToCommand(StepMappedRequest request) =>
        new(request.Name, HttpContext.Request.Headers["X-Client"].ToString());

    protected override Task<AppResult> CheckAsync(StepMappedCommand command, CancellationToken ct)
    {
        Resolve<StepLog>().Add($"check {command.Name} from {command.Client}");
        return Task.FromResult(AppResult.Ok);
    }

    protected override Task AfterAsync(StepMappedCommand command, AppResult result, CancellationToken ct)
    {
        Resolve<StepLog>().Add($"after {command.Name} from {command.Client}");
        return Task.CompletedTask;
    }
}

public sealed record StepMappedValueCommand(string Name, string Client) : App.ICommand<int>;

public sealed class StepMappedValueEndpoint : MappedCommandEndpoint<StepMappedRequest, StepMappedValueCommand, int>
{
    public override void Configure()
    {
        Post("/steps/mapped-value");
        AllowAnonymous();
    }

    protected override StepMappedValueCommand ToCommand(StepMappedRequest request) => new(request.Name, "server");

    protected override Task<AppResult> CheckAsync(StepMappedValueCommand command, CancellationToken ct) =>
        Task.FromResult<AppResult>(command.Name == "blocked" ? new StepsTooMany() : AppResult.Ok);

    protected override Task AfterAsync(StepMappedValueCommand command, AppResult<int> result, CancellationToken ct)
    {
        Resolve<StepLog>().Add($"after {command.Name} {result.Value}");
        return Task.CompletedTask;
    }
}

// ── A command with an outcome ───────────────────────────────────────────────────

public abstract record CodeOutcome : Outcome;

public sealed record CodeAccepted(string Token) : CodeOutcome;

public sealed record CodeRejected(int AttemptsLeft) : CodeOutcome;

public sealed record CodeTokenDto(string Token);

public sealed record CheckCodeCommand(string Code) : App.ICommand<CodeOutcome>;

public sealed class CheckCodeEndpoint : CommandEndpoint<CheckCodeCommand, CodeOutcome, CodeTokenDto>
{
    public override void Configure()
    {
        Post("/steps/code");
        AllowAnonymous();
    }

    protected override Task<AppResult> CheckAsync(CheckCodeCommand command, CancellationToken ct) =>
        Task.FromResult<AppResult>(command.Code == "blocked" ? new StepsTooMany() : AppResult.Ok);

    protected override Task AfterAsync(CheckCodeCommand command, AppResult<CodeOutcome> result, CancellationToken ct)
    {
        Resolve<StepLog>().Add($"after {command.Code} {(result.IsSuccess ? result.Value.GetType().Name : result.FirstError.Code)}");
        return Task.CompletedTask;
    }

    protected override AppResult<CodeTokenDto> Answer(CodeOutcome outcome) => outcome switch
    {
        CodeAccepted accepted => new CodeTokenDto(accepted.Token),
        CodeRejected rejected => new WrongCode(rejected.AttemptsLeft),
        _ => throw Outcome.Unanswered(outcome),
    };
}

public abstract record OtpOutcome : Outcome;

public sealed record OtpSent : OtpOutcome;

public sealed record OtpTooSoon(int RetryAfterSeconds) : OtpOutcome;

public sealed record OtpRequestedTooSoon(int RetryAfterSeconds) : Error("steps.otp.rate-limited", "Ask again later.");

public sealed record RequestOtpRequest(string Phone);

public sealed record RequestOtpCommand(string Phone, string Client) : App.ICommand<OtpOutcome>;

public sealed class RequestOtpEndpoint : MappedCommandEndpoint<RequestOtpRequest, RequestOtpCommand, OtpOutcome, NoBody>
{
    public override void Configure()
    {
        Post("/steps/otp");
        AllowAnonymous();
    }

    protected override RequestOtpCommand ToCommand(RequestOtpRequest request) => new(request.Phone, "server");

    protected override Task<AppResult> CheckAsync(RequestOtpCommand command, CancellationToken ct)
    {
        Resolve<StepLog>().Add($"check {command.Phone} {command.Client}");
        return Task.FromResult(AppResult.Ok);
    }

    protected override AppResult<NoBody> Answer(OtpOutcome outcome) => outcome switch
    {
        OtpSent => NoBody.Value,
        OtpTooSoon soon => new OtpRequestedTooSoon(soon.RetryAfterSeconds),
        _ => throw Outcome.Unanswered(outcome),
    };
}

/// <summary>An answer that forgot an outcome: the compiler would stop it (KOTO009); here it is suppressed to see the runtime.</summary>
public sealed record ForgetfulCommand(string Code) : App.ICommand<CodeOutcome>;

#pragma warning disable KOTO009
public sealed class ForgetfulEndpoint : CommandEndpoint<ForgetfulCommand, CodeOutcome, CodeTokenDto>
{
    public override void Configure()
    {
        Post("/steps/forgetful");
        AllowAnonymous();
    }

    protected override AppResult<CodeTokenDto> Answer(CodeOutcome outcome) => outcome switch
    {
        CodeAccepted accepted => new CodeTokenDto(accepted.Token),
        _ => throw Outcome.Unanswered(outcome),
    };
}

/// <summary>The old form with an outcome: the compiler would stop it (KOTO010); here it is suppressed to see the runtime.</summary>
public sealed record LeakyCommand(string Code) : App.ICommand<CodeOutcome>;

#pragma warning disable KOTO010
public sealed class LeakyEndpoint : CommandEndpoint<LeakyCommand, CodeOutcome>
{
    public override void Configure()
    {
        Post("/steps/leaky");
        AllowAnonymous();
    }
}
#pragma warning restore KOTO010
#pragma warning restore KOTO009

// ── Taking something before the command and giving it back whatever happens ─────

/// <summary>Places that a check takes for the time of a request — a limiter, a queue.</summary>
public sealed class Places
{
    private int _taken;
    private int _ever;

    public int Taken => _taken;

    public int Ever => _ever;

    public IDisposable Take()
    {
        Interlocked.Increment(ref _ever);
        Interlocked.Increment(ref _taken);
        return new Place(this);
    }

    private sealed class Place(Places places) : IDisposable
    {
        private int _given;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _given, 1) == 0)
                Interlocked.Decrement(ref places._taken);
        }
    }
}

public sealed record HoldCommand(string Name) : App.ICommand;

public sealed class HoldEndpoint : CommandEndpoint<HoldCommand>
{
    public override void Configure()
    {
        Post("/steps/hold");
        AllowAnonymous();
    }

    // The place goes back when the response is done — after the answer, after an exception of the command too.
    protected override Task<AppResult> CheckAsync(HoldCommand command, CancellationToken ct)
    {
        HttpContext.Response.RegisterForDispose(Resolve<Places>().Take());
        return Task.FromResult(AppResult.Ok);
    }
}

// ── The tests ───────────────────────────────────────────────────────────────────

/// <summary>
/// Owner's decision A1 of round 4: every command endpoint has a step before the command (<c>CheckAsync</c>: a refusal
/// is the answer and the command is not sent) and a step after it (<c>AfterAsync</c>: sees the command and its result,
/// runs after the commit and before the answer; an exception there is logged and changes nothing); a command with an
/// outcome has <c>Answer</c>, a pure mapping of each outcome to what the client hears, 204 included.
/// </summary>
public class CommandStepsTests
{
    private readonly StepLog _log = new();
    private readonly Places _places = new();
    private readonly CollectingLoggerProvider _logs = new();

    private async Task<IHost> StartAsync(ICqrsDispatcher dispatcher) =>
        await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureLogging(logging => logging.AddProvider(_logs))
                .ConfigureServices(services =>
                {
                    services.AddSingleton<TimeProvider>(new FixedTimeProvider(FixedTimeProvider.Default));
                    services.AddSingleton(_log);
                    services.AddSingleton(_places);
                    services.AddRouting();
                    services.AddAuthorization();
                    services.AddKotoApi();
                    services.AddFastEndpoints(o => o.Assemblies = [typeof(CommandStepsTests).Assembly]);
                    services.AddScoped(_ => dispatcher);
                })
                .Configure(app =>
                {
                    app.UseKotoApi();
                    app.UseRouting();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints => endpoints.MapKotoFastEndpoints());
                }))
            .StartAsync();

    private static ICqrsDispatcher Dispatcher() => Substitute.For<ICqrsDispatcher>();

    // The response is disposed right after the client has it: wait a moment rather than race it.
    private async Task GivenBackAsync()
    {
        for (var tries = 0; tries < 100 && _places.Taken > 0; tries++)
            await Task.Delay(10);
        _places.Taken.Should().Be(0);
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<string> CodeOf(HttpResponseMessage response)
    {
        var envelope = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        envelope.GetProperty("success").GetBoolean().Should().BeFalse();
        return envelope.GetProperty("errors")[0].GetProperty("code").GetString()!;
    }

    // ── The step before ─────────────────────────────────────────────────────────

    [Fact]
    public async Task A_refusal_of_the_check_is_the_answer_and_the_command_is_not_sent()
    {
        var dispatcher = Dispatcher();
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/steps/void", Json("""{"name":"blocked"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await CodeOf(response)).Should().Be("steps.attempts.rate-limited");
        await dispatcher.DidNotReceiveWithAnyArgs().SendAsync(default(App.ICommand)!, default);
        _log.Lines.Should().Equal("check blocked");
    }

    [Fact]
    public async Task The_check_of_a_mapped_endpoint_gets_the_built_command()
    {
        var dispatcher = Dispatcher();
        dispatcher.SendAsync(Arg.Any<App.ICommand>(), Arg.Any<CancellationToken>()).Returns(AppResult.Ok);
        using var host = await StartAsync(dispatcher);
        var request = new HttpRequestMessage(HttpMethod.Post, "/steps/mapped") { Content = Json("""{"name":"ann"}""") };
        request.Headers.Add("X-Client", "10.0.0.7");

        var response = await host.GetTestClient().SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _log.Lines.Should().Equal("check ann from 10.0.0.7", "after ann from 10.0.0.7");
    }

    [Fact]
    public async Task A_refusal_of_the_check_of_a_mapped_command_with_a_value_is_the_answer()
    {
        var dispatcher = Dispatcher();
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/steps/mapped-value", Json("""{"name":"blocked"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        _log.Lines.Should().BeEmpty();
    }

    // ── The step after ──────────────────────────────────────────────────────────

    [Fact]
    public async Task The_step_after_sees_the_command_and_its_success()
    {
        var dispatcher = Dispatcher();
        dispatcher.SendAsync(Arg.Any<App.ICommand>(), Arg.Any<CancellationToken>()).Returns(AppResult.Ok);
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/steps/void", Json("""{"name":"ann"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _log.Lines.Should().Equal("check ann", "after ann ok");
    }

    [Fact]
    public async Task The_step_after_sees_a_refusal_and_the_refusal_is_the_answer()
    {
        var dispatcher = Dispatcher();
        dispatcher.SendAsync(Arg.Any<App.ICommand>(), Arg.Any<CancellationToken>())
            .Returns(AppResult.Failure(EnrichedError.From(new StepsRefused())));
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/steps/void", Json("""{"name":"ann"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await CodeOf(response)).Should().Be("steps.order.refused");
        _log.Lines.Should().Equal("check ann", "after ann steps.order.refused");
    }

    [Fact]
    public async Task The_step_after_sees_the_value_of_the_command()
    {
        var dispatcher = Dispatcher();
        dispatcher.SendAsync<string>(Arg.Any<App.ICommand<string>>(), Arg.Any<CancellationToken>())
            .Returns(AppResult<string>.Success("pong"));
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/steps/value", Json("""{"name":"ann"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("\"pong\"");
        _log.Lines.Should().Equal("after ann pong");
    }

    [Fact]
    public async Task An_exception_in_the_step_after_is_logged_as_an_error_and_the_answer_stays()
    {
        var dispatcher = Dispatcher();
        dispatcher.SendAsync(Arg.Any<App.ICommand>(), Arg.Any<CancellationToken>()).Returns(AppResult.Ok);
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/steps/void", Json("""{"name":"after-throws"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent, "the command has committed");
        var error = _logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Error).Subject;
        error.Message.Should().Contain("StepVoidEndpoint").And.Contain("step after the command failed");
        error.Exception!.Message.Should().Be("the counter is down");
    }

    [Fact]
    public async Task A_place_taken_in_the_check_goes_back_when_the_command_throws()
    {
        var dispatcher = Dispatcher();
        dispatcher.SendAsync(Arg.Any<App.ICommand>(), Arg.Any<CancellationToken>())
            .Returns<Task<AppResult>>(_ => throw new TimeoutException("the database is gone"));
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/steps/hold", Json("""{"name":"ann"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        _places.Ever.Should().Be(1);
        await GivenBackAsync();
    }

    [Fact]
    public async Task A_place_taken_in_the_check_goes_back_after_the_answer()
    {
        var dispatcher = Dispatcher();
        dispatcher.SendAsync(Arg.Any<App.ICommand>(), Arg.Any<CancellationToken>()).Returns(AppResult.Ok);
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/steps/hold", Json("""{"name":"ann"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _places.Ever.Should().Be(1);
        await GivenBackAsync();
    }

    // ── A command with an outcome ───────────────────────────────────────────────

    private static ICqrsDispatcher Answering(CodeOutcome outcome)
    {
        var dispatcher = Dispatcher();
        dispatcher.SendAsync<CodeOutcome>(Arg.Any<App.ICommand<CodeOutcome>>(), Arg.Any<CancellationToken>())
            .Returns(AppResult<CodeOutcome>.Success(outcome));
        return dispatcher;
    }

    [Fact]
    public async Task An_outcome_answered_with_a_value_is_200_with_the_value()
    {
        using var host = await StartAsync(Answering(new CodeAccepted("t-1")));

        var response = await host.GetTestClient().PostAsync("/steps/code", Json("""{"code":"1234"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("""{"token":"t-1"}""");
        _log.Lines.Should().Equal("after 1234 CodeAccepted");
    }

    [Fact]
    public async Task An_outcome_answered_with_an_error_is_its_envelope_although_the_command_committed()
    {
        using var host = await StartAsync(Answering(new CodeRejected(2)));

        var response = await host.GetTestClient().PostAsync("/steps/code", Json("""{"code":"0000"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var envelope = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        envelope.GetProperty("errors")[0].GetProperty("code").GetString().Should().Be("steps.code.wrong");
        envelope.GetProperty("errors")[0].GetProperty("details").GetProperty("attemptsLeft").GetInt32().Should().Be(2);
        _log.Lines.Should().Equal("after 0000 CodeRejected");
    }

    [Fact]
    public async Task A_refusal_of_a_command_with_an_outcome_is_answered_as_it_is()
    {
        var dispatcher = Dispatcher();
        dispatcher.SendAsync<CodeOutcome>(Arg.Any<App.ICommand<CodeOutcome>>(), Arg.Any<CancellationToken>())
            .Returns(AppResult<CodeOutcome>.Failure(EnrichedError.From(new StepsRefused())));
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/steps/code", Json("""{"code":"1234"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await CodeOf(response)).Should().Be("steps.order.refused");
        _log.Lines.Should().Equal("after 1234 steps.order.refused");
    }

    [Fact]
    public async Task The_check_of_a_command_with_an_outcome_refuses_before_the_command()
    {
        var dispatcher = Answering(new CodeAccepted("t-1"));
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/steps/code", Json("""{"code":"blocked"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        await dispatcher.DidNotReceiveWithAnyArgs().SendAsync<CodeOutcome>(default!, default);
    }

    [Fact]
    public async Task An_outcome_answered_with_NoBody_is_204_without_a_body()
    {
        var dispatcher = Dispatcher();
        dispatcher.SendAsync<OtpOutcome>(Arg.Any<App.ICommand<OtpOutcome>>(), Arg.Any<CancellationToken>())
            .Returns(AppResult<OtpOutcome>.Success(new OtpSent()));
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/steps/otp", Json("""{"phone":"+100"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await response.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
        _log.Lines.Should().Equal("check +100 server");
    }

    [Fact]
    public async Task An_outcome_of_a_204_command_answered_with_an_error_is_its_envelope()
    {
        var dispatcher = Dispatcher();
        dispatcher.SendAsync<OtpOutcome>(Arg.Any<App.ICommand<OtpOutcome>>(), Arg.Any<CancellationToken>())
            .Returns(AppResult<OtpOutcome>.Success(new OtpTooSoon(30)));
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/steps/otp", Json("""{"phone":"+100"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await CodeOf(response)).Should().Be("steps.otp.rate-limited");
    }

    [Fact]
    public async Task An_outcome_without_an_answer_is_500_and_names_the_outcome()
    {
        var dispatcher = Dispatcher();
        dispatcher.SendAsync<CodeOutcome>(Arg.Any<App.ICommand<CodeOutcome>>(), Arg.Any<CancellationToken>())
            .Returns(AppResult<CodeOutcome>.Success(new CodeRejected(1)));
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/steps/forgetful", Json("""{"code":"0000"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        _logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Error
                                                && entry.Exception != null && entry.Exception.Message.Contains("No answer for the outcome CodeRejected"));
    }

    [Fact]
    public async Task An_outcome_sent_by_the_old_form_is_500_not_the_outcome_itself()
    {
        var dispatcher = Dispatcher();
        dispatcher.SendAsync<CodeOutcome>(Arg.Any<App.ICommand<CodeOutcome>>(), Arg.Any<CancellationToken>())
            .Returns(AppResult<CodeOutcome>.Success(new CodeAccepted("secret-token")));
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/steps/leaky", Json("""{"code":"1234"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("secret-token");
        _logs.Entries.Should().Contain(entry => entry.Exception != null
                                                && entry.Exception.Message.Contains("an outcome is not an answer")
                                                && entry.Exception.Message.Contains("CodeAccepted"));
    }
}

/// <summary>Keeps what the host logs.</summary>
public sealed class CollectingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Collecting(this);

    public void Dispose()
    {
    }

    private sealed class Collecting(CollectingLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            provider.Entries.Enqueue((logLevel, formatter(state, exception), exception));
    }
}
