using Bonus.Domain.Notices;

namespace Bonus.Application.Notices;

using Koto.Application;

public interface ITransferNoticeRepository : IRepository<TransferNotice, TransferNoticeId>;

public sealed record HearTheTransferCommand(Guid TransferId, Guid EventId) : ICommand;

public sealed class HearTheTransferHandler(ITransferNoticeRepository notices, TimeProvider clock)
    : ICommandHandler<HearTheTransferCommand>
{
    public Task<AppResult> HandleAsync(HearTheTransferCommand command, CancellationToken ct = default)
    {
        notices.Add(TransferNotice.Hear(command.TransferId, command.EventId, clock.GetUtcNow()));
        return Task.FromResult(AppResult.Ok);
    }
}
