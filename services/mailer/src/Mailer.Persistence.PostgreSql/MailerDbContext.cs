using Microsoft.EntityFrameworkCore;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// EF Core context for the PostgreSql persistence project. It exposes the tenancy rows mapped by
/// <see cref="TenancyMapping"/> and is the composition point for future message/outbox mappings;
/// the database schema itself is built by versioned SQL in <see cref="TenantSchemaVersions"/>.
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

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        TenancyMapping.Apply(modelBuilder);
        base.OnModelCreating(modelBuilder);
    }
}