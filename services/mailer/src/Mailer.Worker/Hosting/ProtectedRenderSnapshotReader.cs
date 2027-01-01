using System.Security.Cryptography;
using Mailer.Application.Templates;
using Mailer.Domain.Tenancy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Postgres = Mailer.Persistence.PostgreSql;

namespace Mailer.Worker.Hosting;

/// <summary>
/// Worker-side reader that loads, authenticates, decrypts, and validates a single frozen
/// <see cref="RenderSnapshotEnvelope"/> for an exact message and tenant/app/stream scope.
/// </summary>
public sealed class ProtectedRenderSnapshotReader
{
    /// <summary>Expected v1 protection key reference and Data Protection purpose prefix.</summary>
    public const string ProtectionVersion = "mailer/render-snapshot/v1";

    /// <summary>
    /// Upper bound on stored ciphertext length: the maximum v1 envelope size plus generous
    /// Data Protection framing/MAC overhead so implausibly large payloads are rejected before decryption.
    /// </summary>
    public const int MaxCiphertextBytes = RenderSnapshotEnvelope.MaxEnvelopeBytes + 64 * 1024;

    private readonly IDbContextFactory<Postgres.MailerDbContext> _contexts;
    private readonly IDataProtectionProvider _provider;

    /// <summary>Initializes a scoped protected snapshot reader with explicit store and protector dependencies.</summary>
    public ProtectedRenderSnapshotReader(
        IDbContextFactory<Postgres.MailerDbContext> contexts,
        IDataProtectionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(provider);
        _contexts = contexts;
        _provider = provider;
    }

    /// <summary>
    /// Reads and decrypts the frozen render snapshot for <paramref name="messageId"/> within
    /// <paramref name="scope"/>, returning <see langword="null"/> when no scoped payload exists.
    /// </summary>
    public async Task<RenderSnapshotEnvelope?> ReadAsync(
        Guid messageId,
        Scope scope,
        CancellationToken cancellationToken = default)
    {
        if (messageId == Guid.Empty)
        {
            throw new ArgumentException("A protected render snapshot requires a non-empty message ID.", nameof(messageId));
        }

        if (scope == default)
        {
            throw new ArgumentException("A protected render snapshot requires a tenant, application and stream.", nameof(scope));
        }

        cancellationToken.ThrowIfCancellationRequested();

        await using var context = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var payload = await new Postgres.RetentionStore(context)
            .ReadEncryptedPayloadAsync(messageId, scope, cancellationToken)
            .ConfigureAwait(false);

        if (payload is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(payload.KeyId))
        {
            throw new InvalidDataException("The protected render snapshot is missing its protection reference.");
        }

        if (!string.Equals(payload.KeyId, ProtectionVersion, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Unsupported protected render snapshot reference: '{payload.KeyId}'.");
        }

        if (payload.Ciphertext.IsEmpty)
        {
            throw new InvalidDataException("The protected render snapshot ciphertext is empty.");
        }

        if (payload.Ciphertext.Length > MaxCiphertextBytes)
        {
            throw new InvalidDataException("The protected render snapshot ciphertext exceeds the maximum allowed size.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var protector = _provider.CreateProtector(
            ProtectionVersion,
            scope.Tenant.Value,
            scope.App.Value,
            scope.Stream.Value,
            messageId.ToString("N"));

        if (protector is null)
        {
            throw new InvalidOperationException("The dedicated render snapshot data protector returned null.");
        }

        byte[] plaintext = protector.Unprotect(payload.Ciphertext.ToArray());
        try
        {
            return RenderSnapshotEnvelope.Deserialize(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
