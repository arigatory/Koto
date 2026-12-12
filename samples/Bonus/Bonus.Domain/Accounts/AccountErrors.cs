using Koto.Domain;

namespace Bonus.Domain.Accounts;

public sealed record PointsMustBePositive(int Count)
    : Error("bonus.points.not-positive", "Only a positive number of points can move.");

public sealed record NotEnoughPoints(AccountId AccountId, int Balance, int Requested)
    : Error("bonus.account.not-enough-points", "The account does not hold that many points.");

public sealed record FrozenAccountCannotSend(AccountId AccountId)
    : Error("bonus.account.frozen-cannot-send", "A frozen account cannot send points.");

public sealed record FrozenAccountCannotReceive(AccountId AccountId)
    : Error("bonus.account.frozen-cannot-receive", "A frozen account cannot receive points.");

public sealed record AccountAlreadyFrozen(AccountId AccountId)
    : Error("bonus.account.already-frozen", "The account is already frozen.");

public sealed record AccountNotFrozen(AccountId AccountId)
    : Error("bonus.account.not-frozen", "The account is not frozen.");
