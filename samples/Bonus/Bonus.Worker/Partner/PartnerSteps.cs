using Bonus.Application.TopUps;
using Bonus.Application.Withdrawals;
using Bonus.Domain.Withdrawals;
using Koto.Application;
using Koto.Domain;

namespace Bonus.Worker.Partner;

/// <summary>
/// One step per waiting state: a call to the partner under the operation's key, and the command that records its
/// answer. The message and the job make the same step. <c>null</c>: the answer is unknown, the step will be made again.
/// </summary>
public static class PartnerSteps
{
    // The refusals the partner's contract lists for each call. It keeps them under the key and repeats them.
    public static readonly string[] CreditRefusals = ["partner.member.not-enrolled", "partner.credit.cancelled"];
    public static readonly string[] CancelRefusals = ["partner.credit.already-spent"];
    public static readonly string[] HoldRefusals = ["partner.member.not-enrolled", "partner.member.not-enough-points", "partner.hold.released"];

    #region snippet:saga-is-refusal
    /// <summary>
    /// A refusal is the partner's own answer: a 4xx whose every code is one its contract lists for the call. Everything
    /// else — a timeout, a broken connection, 5xx and 429 whatever their body (the client does not read it), an open
    /// circuit, an empty or unreadable body, a code the list does not have — is unknown: the call may or may not have
    /// been applied, so the step neither confirms nor refuses.
    /// </summary>
    public static bool IsRefusal(IReadOnlyList<Error> errors, IReadOnlyCollection<string> refusals) =>
        errors.Count > 0 && errors.All(error => refusals.Contains(error.Code));
    #endregion

    #region snippet:saga-step
    public static async Task<ICommand?> CreditStepAsync(
        this IPartnerProgramme partner, Guid withdrawalId, Guid accountId, int points, Reward reward, CancellationToken ct)
    {
        var credit = await partner.CreditAsync(withdrawalId, accountId, points, reward, ct);
        if (credit.IsSuccess) return new ConfirmCreditCommand(withdrawalId);

        return IsRefusal(credit.Errors, CreditRefusals)
            ? new RefuseWithdrawalCommand(withdrawalId, accountId, credit.FirstError.Code)
            : null;
    }

    public static async Task<ICommand?> CancelStepAsync(this IPartnerProgramme partner, Guid withdrawalId, Guid accountId, CancellationToken ct)
    {
        var cancel = await partner.CancelCreditAsync(withdrawalId, ct);
        if (cancel.IsSuccess) return new ConfirmCancelCommand(withdrawalId, accountId);

        // The partner rejected the cancellation: the member keeps the miles, so the withdrawal ends as credited.
        return IsRefusal(cancel.Errors, CancelRefusals) ? new RejectCancelCommand(withdrawalId) : null;
    }
    #endregion

    public static async Task<ICommand?> HoldStepAsync(this IPartnerProgramme partner, Guid topUpId, Guid accountId, int points, CancellationToken ct)
    {
        var hold = await partner.HoldAsync(topUpId, accountId, points, ct);
        if (hold.IsSuccess) return new ConfirmHoldCommand(topUpId, accountId);

        return IsRefusal(hold.Errors, HoldRefusals) ? new RefuseTopUpCommand(topUpId, hold.FirstError.Code) : null;
    }

    public static async Task<ICommand?> ReleaseStepAsync(this IPartnerProgramme partner, Guid topUpId, CancellationToken ct)
    {
        var release = await partner.ReleaseHoldAsync(topUpId, ct);
        return release.IsSuccess ? new ConfirmReleaseCommand(topUpId) : null;   // a release has no refusal: it is repeated
    }
}

/// <summary>
/// The partner's answer is unknown, so the consumer has no command to send. Only the consumers of a step that a job
/// makes too throw it: the service discards such a message (Program.cs) instead of retrying it.
/// </summary>
public sealed class PartnerDidNotAnswerException(string operation, Guid id)
    : Exception($"The partner did not answer for {operation} {id}: the step will be made again.");
