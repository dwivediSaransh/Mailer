using System.Security.Cryptography;
using Mailer.Application.Intake;
using Mailer.Application.Templates;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Mailer.Api.Hosting;

internal sealed class PostgresIntakeSnapshotWriter(MailerDbContext context, IDataProtectionProvider provider)
    : IIntakeRenderSnapshotWriter
{
    private const string ProviderKey = "mailer-render-snapshots";
    private const string ProtectionVersion = "mailer/render-snapshot/v1";

    private readonly RetentionStore _retention = new(context);

    internal static void Register(IServiceCollection services) =>
        services.AddScoped<IIntakeRenderSnapshotWriter>(current => new PostgresIntakeSnapshotWriter(
            current.GetRequiredService<MailerDbContext>(), RequireDedicatedProvider(current)));

    internal static IDataProtectionProvider RequireDedicatedProvider(IServiceProvider services) =>
        services.GetKeyedService<IDataProtectionProvider>(ProviderKey) ??
        throw new InvalidOperationException("Protected render snapshots require a dedicated mailer-render-snapshots data protector.");

    public async Task StoreAsync(Guid messageId, Scope scope, RenderedContent rendered, CancellationToken cancellationToken)
    {
        if (context.Database.CurrentTransaction is null || messageId == Guid.Empty ||
            scope == default || rendered.Template.Template.Scope != scope)
        {
            throw new InvalidOperationException("A protected render snapshot requires its owning message and intake transaction.");
        }

        if (rendered.PlainByteLength + rendered.HtmlByteLength > IntakeLimits.DefaultMaxComposedMessageBytes)
        {
            throw new InvalidOperationException("The rendered snapshot exceeds the local protection limit.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        rendered.Verify();
        var protector = provider.CreateProtector(ProtectionVersion, scope.Tenant.Value, scope.App.Value, scope.Stream.Value,
            messageId.ToString("N"));
        byte[] plaintext = RenderSnapshotEnvelope.Serialize(rendered);

        byte[] ciphertext;
        try
        {
            ciphertext = protector.Protect(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        await _retention.StoreEncryptedPayloadAsync(messageId, scope, ciphertext, ProtectionVersion,
            rendered.FrozenAt.ToUniversalTime(), cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
