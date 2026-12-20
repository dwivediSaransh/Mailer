using Microsoft.EntityFrameworkCore;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// EF Core context for the PostgreSql persistence project. It exposes the tenancy rows mapped by
/// <see cref="TenancyMapping"/> and the message/recipient/outbox/idempotency rows mapped by
/// <see cref="MessageMapping"/>; the database schema itself is built by versioned SQL in
/// <see cref="TenantSchemaVersions"/> and <see cref="IntakeSchemaVersions"/>.
/// </summary>
public sealed class MailerDbContext : DbContext
{
    public MailerDbContext(DbContextOptions<MailerDbContext> options) : base(options)
    {
    }

    public DbSet<TenantRecord> Tenants => Set<TenantRecord>();

    public DbSet<ApplicationRecord> Applications => Set<ApplicationRecord>();

    public DbSet<StreamRecord> Streams => Set<StreamRecord>();

    public DbSet<SenderIdentityRecord> SenderIdentities => Set<SenderIdentityRecord>();

    public DbSet<MessageRow> Messages => Set<MessageRow>();

    public DbSet<RecipientRow> Recipients => Set<RecipientRow>();

    public DbSet<OutboxRow> Outbox => Set<OutboxRow>();

    public DbSet<IdempotencyRow> IdempotencyKeys => Set<IdempotencyRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        TenancyMapping.Apply(modelBuilder);
        MessageMapping.Apply(modelBuilder);
        base.OnModelCreating(modelBuilder);
    }
}