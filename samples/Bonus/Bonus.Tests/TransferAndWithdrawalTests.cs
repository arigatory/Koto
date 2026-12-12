using Bonus.Domain.Accounts;
using Bonus.Domain.Transfers;
using Koto.Testing.Assertions;

namespace Bonus.Tests;

public sealed class TransferAndWithdrawalTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private static Points P(int n) => Points.Create(n).Should().BeSuccess().Which;

    [Fact]
    public void Points_cannot_move_to_the_account_they_come_from()
    {
        var account = AccountId.New();

        Transfer.Make(new TransferId(Guid.NewGuid()), account, account, P(5), Noon)
            .Should().BeFailureWith<TransferToTheSameAccount>().Which.AccountId.Should().Be(account);
    }

    [Fact]
    public void A_transfer_is_announced()
    {
        var made = Transfer.Make(new TransferId(Guid.NewGuid()), AccountId.New(), AccountId.New(), P(5), Noon).Should().BeSuccess().Which;

        made.Should().HaveRaised<TransferMadeDomainEvent>();
    }
}
