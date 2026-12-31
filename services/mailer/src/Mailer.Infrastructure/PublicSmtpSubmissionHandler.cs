using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Intake;
using Mailer.Domain.Tenancy;

namespace Mailer.Infrastructure;

/// <summary>
/// Evaluates whether an authenticated <see cref="Scope"/> is authorized for beta-shaped
/// public SMTP submission (for example, active external project and no abuse hold).
/// </summary>
public interface IPublicSmtpProjectAuthorizer
{
    bool IsScopeAuthorized(Scope scope);
}

/// <summary>
/// Configuration for <see cref="PublicSmtpSubmissionHandler"/>. Public network binding remains
/// disabled in this test-only beta-shaped contract; no second production listener is created.
/// </summary>
public sealed record PublicSmtpSubmissionOptions
{
    public string ServerDomain { get; init; } = "smtp.mailer.local";

    public X509Certificate2? ServerCertificate { get; init; }

    public bool RequireImplicitTls { get; init; }

    public IntakeLimits Limits { get; init; } = IntakeLimits.Default;

    public bool AllowInvalidDomainsOnly { get; init; } = true;

    public bool PublicBindEnabled { get; init; }

    public Func<Scope, bool>? IsScopeActive { get; init; }

    public Func<DateTimeOffset> UtcNow { get; init; } = static () => DateTimeOffset.UtcNow;
}

/// <summary>
/// Test-only beta-shaped authenticated SMTP submission handler (MLR-0212) that reuses the
/// MLR-0193 <see cref="SmtpSubmissionHandler"/> and durable intake boundary while keeping public
/// network binding disabled.
/// </summary>
public sealed class PublicSmtpSubmissionHandler
{
    private readonly PublicSmtpSubmissionOptions _options;
    private readonly IPublicSmtpProjectAuthorizer? _projectAuthorizer;

    public PublicSmtpSubmissionHandler(
        ISmtpCredentialLookup credentialLookup,
        ISmtpSenderAuthorizer senderAuthorizer,
        IIntakeStore intakeStore,
        IIntakeQuota intakeQuota,
        IIntakeTransaction? intakeTransaction = null,
        ISmtpSuppressionLookup? suppressionLookup = null,
        IPublicSmtpProjectAuthorizer? projectAuthorizer = null,
        PublicSmtpSubmissionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(credentialLookup);
        ArgumentNullException.ThrowIfNull(senderAuthorizer);
        ArgumentNullException.ThrowIfNull(intakeStore);
        ArgumentNullException.ThrowIfNull(intakeQuota);

        _options = options ?? new PublicSmtpSubmissionOptions();
        _projectAuthorizer = projectAuthorizer;

        if (_options.PublicBindEnabled)
        {
            throw new InvalidOperationException(
                "Public SMTP bind is disabled in the local beta-shaped contract.");
        }

        var smtpOptions = new SmtpSubmissionOptions
        {
            ServerDomain = _options.ServerDomain,
            ServerCertificate = _options.ServerCertificate,
            RequireImplicitTls = _options.RequireImplicitTls,
            Limits = _options.Limits,
            AllowInvalidDomainsOnly = _options.AllowInvalidDomainsOnly,
            IsScopeActive = IsScopeAllowed,
            UtcNow = _options.UtcNow
        };

        InnerHandler = new SmtpSubmissionHandler(
            credentialLookup,
            senderAuthorizer,
            intakeStore,
            intakeQuota,
            intakeTransaction,
            suppressionLookup,
            smtpOptions);
    }

    /// <summary>
    /// The underlying MLR-0193 <see cref="SmtpSubmissionHandler"/> boundary reused for protocol,
    /// TLS, authentication, relay/MIME validation, and durable intake.
    /// </summary>
    public SmtpSubmissionHandler InnerHandler { get; }

    /// <summary>
    /// Handles one authenticated SMTP submission session over <paramref name="stream"/> using the
    /// reused <see cref="InnerHandler"/> boundary.
    /// </summary>
    public Task HandleSessionAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        if (_options.PublicBindEnabled)
        {
            throw new InvalidOperationException(
                "Public SMTP bind is disabled in the local beta-shaped contract.");
        }

        return InnerHandler.HandleSessionAsync(stream, cancellationToken);
    }

    private bool IsScopeAllowed(Scope scope)
    {
        if (_projectAuthorizer is not null && !_projectAuthorizer.IsScopeAuthorized(scope))
        {
            return false;
        }

        if (_options.IsScopeActive is not null && !_options.IsScopeActive(scope))
        {
            return false;
        }

        return true;
    }
}
