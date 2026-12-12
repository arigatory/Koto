using Bonus.Domain.Accounts;
using Bonus.Domain.Notices;
using Bonus.Domain.TopUps;
using Bonus.Domain.Transfers;
using Bonus.Domain.Withdrawals;
using Koto.Infrastructure.EFCore;
using Microsoft.EntityFrameworkCore;

namespace Bonus.Worker.Storage;

public sealed class BonusDb(DbContextOptions<BonusDb> options) : KotoDbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Transfer> Transfers => Set<Transfer>();
    public DbSet<Withdrawal> Withdrawals => Set<Withdrawal>();
    public DbSet<TopUp> TopUps => Set<TopUp>();
    public DbSet<TransferNotice> TransferNotices => Set<TransferNotice>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Withdrawal>().Property(w => w.Status).HasConversion<string>();
        modelBuilder.Entity<Withdrawal>().Property(w => w.Reward).HasConversion<string>();
        modelBuilder.Entity<Withdrawal>().HasIndex(w => w.Status);          // what the job reads: the waiting ones
        modelBuilder.Entity<TopUp>().Property(t => t.Status).HasConversion<string>();
        modelBuilder.Entity<TopUp>().HasIndex(t => new { t.Status, t.ReleasePending });
    }
}
