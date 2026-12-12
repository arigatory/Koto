using Bonus.Domain.Transfers;
using Koto.Application;

namespace Bonus.Application.Transfers;

public interface ITransferRepository : IRepository<Transfer, TransferId>;
