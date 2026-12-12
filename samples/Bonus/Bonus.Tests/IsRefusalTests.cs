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
    };

    public static TheoryData<string> Rows => new(NotARefusal.Keys);

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task Is_unknown_so_the_step_neither_confirms_nor_refuses(string row)
    {
        var (answer, code) = NotARefusal[row];
        var partner = PartnerThatAnswers(answer);

        var credit = await partner.CreditAsync(Id, Member, 40, Reward.Miles, default);

        credit.FirstError.Code.Should().Be(code);
        PartnerSteps.IsRefusal(credit.Errors, PartnerSteps.CreditRefusals).Should().BeFalse();
        (await partner.CreditStepAsync(Id, Member, 40, Reward.Miles, default)).Should().BeNull();
    }

    [Fact]
    public async Task An_answer_that_is_unknown_is_unknown_for_every_step()
    {
        var partner = PartnerThatAnswers(() => new(HttpStatusCode.ServiceUnavailable));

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
    public async Task A_success_confirms()
    {
        var partner = PartnerThatAnswers(() => Json(HttpStatusCode.OK, """{"creditId":"7c8e0d59-52c4-4f0e-a7e1-2f4a0f1d2c11","holdId":"7c8e0d59-52c4-4f0e-a7e1-2f4a0f1d2c11"}"""));

        (await partner.CreditStepAsync(Id, Member, 40, Reward.Miles, default)).Should().Be(new ConfirmCreditCommand(Id));
        (await partner.CancelStepAsync(Id, Member, default)).Should().Be(new ConfirmCancelCommand(Id, Member));
        (await partner.HoldStepAsync(Id, Member, 40, default)).Should().Be(new ConfirmHoldCommand(Id, Member));
        (await partner.ReleaseStepAsync(Id, default)).Should().Be(new ConfirmReleaseCommand(Id));
    }

    private static IPartnerProgramme PartnerThatAnswers(Func<HttpResponseMessage> answer) =>
        new PartnerClient(new HttpClient(new Answers(answer)) { BaseAddress = new Uri("http://partner") });

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    // A refusal the way a Koto service writes it: an envelope with a code.
    private static HttpResponseMessage Refusal(HttpStatusCode status, string code) => Json(status,
        """{"success":false,"result":null,"errors":[{"code":"CODE","message":"No.","field":null,"details":{}}],"correlationId":"c","timestamp":"2026-12-12T12:00:00Z"}"""
            .Replace("CODE", code));

    private sealed class Answers(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(answer());
    }
}
