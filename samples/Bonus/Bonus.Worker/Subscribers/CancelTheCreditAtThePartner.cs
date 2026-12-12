using Bonus.Application.Contracts;
using Bonus.Worker.Partner;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Bonus.Worker.Subscribers;

/// <summary>Cancels whatever the withdrawal's id holds at the partner. Repeats until the partner answers.</summary>
public static class CancelTheCreditAtThePartnerHandler
{
    /// <summary>A partner may be down for long; a cancellation must reach it, so it waits longer than Koto's two minutes.</summary>
    public static void Configure(HandlerChain chain)
    {
        if (Environment.GetEnvironmentVariable("PROBE_NO_TAIL") == "1") return;   // the probe: Koto's default policy only
        chain.OnException<PartnerUnavailableException>()
            .ScheduleRetry(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5),
                TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1))
            .Then.MoveToErrorQueue();
    }

    public static async Task Handle(PartnerCreditCancelRequested requested, IPartnerProgramme partner, CancellationToken ct)
    {
        var cancelled = await partner.CancelAsync(requested.WithdrawalId, ct);
        if (cancelled.IsFailure) throw new PartnerUnavailableException(requested.WithdrawalId, cancelled.FirstError.Code);
        Console.WriteLine($"CANCELLED-AT-PARTNER {requested.WithdrawalId}");
    }
}
