using System.Net;
using System.Text;
using Bonus.Application.TopUps;
using Bonus.Application.Withdrawals;
using Bonus.Domain.Withdrawals;
using Bonus.Worker.Partner;
using Koto.Application;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Bonus.Tests;

/// <summary>
/// What counts as the partner's refusal, and what is unknown: one test per row of the error table of
/// Koto.Infrastructure.Http, through the worker's real client. Unknown means the step returns no command.
/// </summary>
public sealed class IsRefusalTests
{
    private static readonly Guid Id = Guid.NewGuid(), Member = Guid.NewGuid();

    // The answers that are not a refusal, by the row of the table → the code the client reads.
    private static readonly Dictionary<string, (Func<HttpResponseMessage> Answer, string Code)> NotARefusal = new()
    {
        ["404 without the partner's code"] = (() => new(HttpStatusCode.NotFound), "general.resource.not-found"),
        ["409 without the partner's code"] = (() => new(HttpStatusCode.Conflict), "general.resource.conflict"),
        ["429"] = (() => new(HttpStatusCode.TooManyRequests), "general.remote.rate-limited"),
        ["503"] = (() => new(HttpStatusCode.ServiceUnavailable), "general.remote.upstream-unavailable"),
        ["connection refused"] = (() => throw new HttpRequestException("Connection refused"), "general.remote.upstream-unavailable"),
        ["open circuit"] = (() => throw new BrokenCircuitException(), "general.remote.upstream-unavailable"),
        ["408"] = (() => new(HttpStatusCode.RequestTimeout), "general.remote.upstream-timeout"),
        ["504"] = (() => new(HttpStatusCode.GatewayTimeout), "general.remote.upstream-timeout"),
        ["resilience timeout"] = (() => throw new TimeoutRejectedException(), "general.remote.upstream-timeout"),
        ["HttpClient timeout"] = (() => throw new TaskCanceledException(), "general.remote.upstream-timeout"),
        ["400 without the partner's code"] = (() => new(HttpStatusCode.BadRequest), "general.remote.upstream-failed"),
        ["422 without the partner's code"] = (() => new(HttpStatusCode.UnprocessableEntity), "general.remote.upstream-failed"),
        ["500"] = (() => new(HttpStatusCode.InternalServerError), "general.remote.upstream-failed"),
        ["502"] = (() => new(HttpStatusCode.BadGateway), "general.remote.upstream-failed"),
        ["401"] = (() => new(HttpStatusCode.Unauthorized), "general.remote.upstream-failed"),
        ["302"] = (() => new(HttpStatusCode.Found), "general.remote.upstream-failed"),
        ["200 with an empty body"] = (() => new(HttpStatusCode.OK), "general.response.empty"),
        ["200 with null"] = (() => Json(HttpStatusCode.OK, "null"), "general.response.empty"),
        ["an envelope with an unreadable code"] = (() => Refusal(HttpStatusCode.UnprocessableEntity, "No Such Member"), "general.remote.unknown-error"),
        ["an envelope no endpoint wrote"] = (() => Refusal(HttpStatusCode.ServiceUnavailable, "general.server.unavailable"), "general.remote.upstream-unavailable"),
        ["a write conflict at the partner"] = (() => Refusal(HttpStatusCode.Conflict, "general.aggregate.conflict"), "general.aggregate.conflict"),
        ["a code of the partner the list does not have"] = (() => Refusal(HttpStatusCode.UnprocessableEntity, "partner.system.maintenance"), "partner.system.maintenance"),
        ["a listed code next to one the list does not have"] = (() => Refusal(HttpStatusCode.UnprocessableEntity, "partner.member.not-enrolled", "partner.system.maintenance"), "partner.member.not-enrolled"),

        // The partner's code under 5xx or 429 is not read: the call may have been applied.
        ["500 with a listed code"] = (() => Refusal(HttpStatusCode.InternalServerError, "partner.member.not-enrolled"), "general.remote.upstream-failed"),
        ["502 with a listed code"] = (() => Refusal(HttpStatusCode.BadGateway, "partner.member.not-enrolled"), "general.remote.upstream-failed"),
        ["503 with a listed code"] = (() => Refusal(HttpStatusCode.ServiceUnavailable, "partner.member.not-enrolled"), "general.remote.upstream-unavailable"),
        ["504 with a listed code"] = (() => Refusal(HttpStatusCode.GatewayTimeout, "partner.member.not-enrolled"), "general.remote.upstream-timeout"),
        ["429 with a listed code"] = (() => Refusal(HttpStatusCode.TooManyRequests, "partner.member.not-enrolled"), "general.remote.rate-limited"),

        // A 2xx counts only when it names the key the partner applied.
        ["200 with another object"] = (() => Json(HttpStatusCode.OK, """{"status":"ok"}"""), "bonus.partner.answer-not-understood"),
        ["200 with another key"] = (() => Json(HttpStatusCode.OK, """{"key":"withdrawal-of-someone-else"}"""), "bonus.partner.answer-not-understood"),
        ["200 with a page of a proxy"] = (() => Json(HttpStatusCode.OK, "<html>maintenance</html>", "text/html"), "bonus.partner.answer-not-understood"),
        ["204"] = (() => new(HttpStatusCode.NoContent), "general.response.empty"),
    };

    public static TheoryData<string> Rows => new(NotARefusal.Keys);

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task Is_unknown_so_no_step_confirms_or_refuses(string row)
    {
        var (answer, code) = NotARefusal[row];
        var partner = PartnerThatAnswers(answer);

        var credit = await partner.CreditAsync(Id, Member, 40, Reward.Miles, default);

        credit.FirstError.Code.Should().Be(code);
        (await partner.CreditStepAsync(Id, Member, 40, Reward.Miles, default)).Should().BeNull();
        (await partner.CreditStepAsync(Id, Member, 40, Reward.GiftCard, default)).Should().BeNull();
        (await partner.CancelStepAsync(Id, Member, default)).Should().BeNull();
        (await partner.HoldStepAsync(Id, Member, 40, default)).Should().BeNull();
        (await partner.ReleaseStepAsync(Id, default)).Should().BeNull();
    }

    [Theory]
    [InlineData("partner.member.not-enrolled")]
    [InlineData("partner.credit.cancelled")]
    public async Task A_code_the_partner_lists_for_a_credit_refuses_the_withdrawal_with_that_code(string code)
    {
        var partner = PartnerThatAnswers(() => Refusal(HttpStatusCode.UnprocessableEntity, code));

        (await partner.CreditStepAsync(Id, Member, 40, Reward.Miles, default)).Should().Be(new RefuseWithdrawalCommand(Id, Member, code));
    }

    [Fact]
    public async Task A_cancellation_the_partner_rejects_with_its_code_closes_the_withdrawal_as_credited()
    {
        var partner = PartnerThatAnswers(() => Refusal(HttpStatusCode.UnprocessableEntity, "partner.credit.already-spent"));

        (await partner.CancelStepAsync(Id, Member, default)).Should().Be(new RejectCancelCommand(Id));
    }

    [Theory]
    [InlineData("partner.member.not-enrolled")]
    [InlineData("partner.member.not-enough-points")]
    [InlineData("partner.hold.released")]
    public async Task A_code_the_partner_lists_for_a_hold_refuses_the_top_up_with_that_code(string code)
    {
        var partner = PartnerThatAnswers(() => Refusal(HttpStatusCode.UnprocessableEntity, code));

        (await partner.HoldStepAsync(Id, Member, 40, default)).Should().Be(new RefuseTopUpCommand(Id, code));
    }

    [Fact]
    public async Task A_refusal_of_one_call_is_not_a_refusal_of_another()
    {
        var partner = PartnerThatAnswers(() => Refusal(HttpStatusCode.UnprocessableEntity, "partner.member.not-enrolled"));

        (await partner.CancelStepAsync(Id, Member, default)).Should().BeNull("the list of a cancellation does not have this code");
        (await partner.ReleaseStepAsync(Id, default)).Should().BeNull("a release has no refusal at all");
    }

    [Fact]
    public async Task A_success_that_names_the_key_confirms()
    {
        var partner = PartnerThatAnswers(request => Json(HttpStatusCode.OK, """{"key":"KEY"}""".Replace("KEY", request.Headers.GetValues("Idempotency-Key").Single())));

        (await partner.CreditStepAsync(Id, Member, 40, Reward.Miles, default)).Should().Be(new ConfirmCreditCommand(Id));
        (await partner.CancelStepAsync(Id, Member, default)).Should().Be(new ConfirmCancelCommand(Id, Member));
        (await partner.HoldStepAsync(Id, Member, 40, default)).Should().Be(new ConfirmHoldCommand(Id, Member));
        (await partner.ReleaseStepAsync(Id, default)).Should().Be(new ConfirmReleaseCommand(Id));
    }

    private static IPartnerProgramme PartnerThatAnswers(Func<HttpResponseMessage> answer) => PartnerThatAnswers(_ => answer());

    private static IPartnerProgramme PartnerThatAnswers(Func<HttpRequestMessage, HttpResponseMessage> answer) =>
        new PartnerClient(new HttpClient(new Answers(answer)) { BaseAddress = new Uri("http://partner") });

    private static HttpResponseMessage Json(HttpStatusCode status, string body, string type = "application/json") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, type) };

    // A refusal the way a Koto service writes it: an envelope with codes.
    private static HttpResponseMessage Refusal(HttpStatusCode status, params string[] codes) => Json(status,
        """{"success":false,"result":null,"errors":[ERRORS],"correlationId":"c","timestamp":"2026-12-12T12:00:00Z"}"""
            .Replace("ERRORS", string.Join(",", codes.Select(code => """{"code":"CODE","message":"No.","field":null,"details":{}}""".Replace("CODE", code)))));

    private sealed class Answers(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(answer(request));
    }
}
