using Microsoft.EntityFrameworkCore;
using Platform.Audit.Outbox;

namespace Platform.Accounts;

public sealed class Account
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = default!;
    public string AccountNumber { get; set; } = default!;
    public string Holder { get; set; } = default!;
    public string Status { get; set; } = "Open";   // Open | Closed
    public string CreatedBy { get; set; } = default!;
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// The Accounts service's OWN database (business table + outbox together — same
/// pattern as Documents, so audit writes stay atomic with business writes).
/// </summary>
public sealed class AccountsDbContext : DbContext, IOutboxDbContext
{
    public AccountsDbContext(DbContextOptions<AccountsDbContext> options) : base(options) { }

    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Account>().HasKey(a => a.Id);
        b.Entity<Account>().HasIndex(a => a.TenantId);

        b.Entity<OutboxMessage>().HasKey(o => o.Id);
        b.Entity<OutboxMessage>().HasIndex(o => o.DispatchedAt);
    }
}
