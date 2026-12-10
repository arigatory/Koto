using Koto.Infrastructure.EFCore;
using Microsoft.EntityFrameworkCore;

namespace Wallets;

public sealed class WalletDb(DbContextOptions<WalletDb> options) : KotoDbContext(options)
{
    public DbSet<Wallet> Wallets => Set<Wallet>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Wallet>().HasKey(w => w.Id);
    }
}
