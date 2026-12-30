using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using Mailer.Application.Status;
using Mailer.Application.Suppression;
using Mailer.Application.Usage;
using Mailer.Domain.Customers;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Mailer.Api.Endpoints;

public static class PortalEndpoints
{
    public const string BasePath = "/v1/portal";
    public const string SessionScheme = "MailerPortalSession";
    public const string SessionSelectionClaimType = "urn:mailer:portal-session-selection-id";
    internal const string SkipApiKeyScheme = "MailerPortalSkipApiKey";
    private const int DefaultSuppressionPageSize = 25;
    private const int MaxSuppressionPageSize = 100;

    internal static string? SelectDefaultAuthentication(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<PortalRoute>() is null ? null : SkipApiKeyScheme;

    internal sealed class SkipApiKeyHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.NoResult());
    }

    private sealed class PortalRoute { }

    /// <summary>
    /// Current server-authorized selection. A customer grant and an operator grant are mutually
    /// exclusive. A stream grant alone never implies project-wide log access.
    /// </summary>
    public sealed record PortalGrant(
        Scope Scope,
        string ActorId,
        CustomerProjectRole? MemberRole = null,
        bool CanReadProjectLog = false,
        bool IsSupportOperator = false);

    public interface IPortalGrantResolver
    {
        /// <summary>Resolve active membership or operator identity and selection from server state.</summary>
        Task<PortalGrant?> ResolveAsync(ClaimsPrincipal session, CancellationToken cancellationToken);
    }

    public sealed record DomainStatusRead(
        Guid Id, Scope Scope, string Domain, DomainVerificationStatus Status,
        DateTimeOffset? LastCheckedAt, DateTimeOffset? VerifiedAt);

    public interface IPortalDomainStatusReader
    {
        Task<DomainStatusRead?> ReadAsync(Scope scope, Guid id, CancellationToken cancellationToken);
    }

    internal sealed record FeedbackHealthRead(
        DateTimeOffset FromInclusive,
        DateTimeOffset ToExclusive,
        DateTimeOffset? LatestObservedAt,
        long RemoteAccepted,
        long Delays,
        long Bounces,
        long Complaints);

    internal interface IPortalFeedbackHealthReader
    {
        Task<FeedbackHealthRead> ReadAsync(Scope scope, CancellationToken cancellationToken);
    }

    public enum SupportCaseState { Open = 1, Investigating, Resolved }

    public enum SupportDiagnosis { DeliveryPending = 1, DeliveryReported, ConsentOrSuppression, UsageQuestion }

    public sealed record SupportCaseRead(
        Guid Id, TenantId Tenant, AppId App, SupportCaseState State, SupportDiagnosis Diagnosis);

    public interface IPortalSupportReader
    {
        /// <summary>
        /// Check the current case assignment for the actor and exact project, and durably audit
        /// its access before returning a result. Return null for a missing or unassigned case.
        /// An unavailable authorization or audit store fails closed.
        /// </summary>
        Task<SupportCaseRead?> ReadAndAuditAsync(
            Guid caseId, string actorId, TenantId tenant, AppId app, CancellationToken cancellationToken);
    }

    internal interface IPortalSuppressionPageReader : ISuppressionQueryReader
    {
        Task<IReadOnlyList<SuppressionRecord>> ReadPageAsync(
            Scope scope, SuppressionReason? reason, (DateTimeOffset CreatedAt, Guid Id)? after, int limit,
            CancellationToken cancellationToken);
    }

    private sealed record SuppressionItem(Guid Id, string Reason, DateTimeOffset CreatedAt, string MaskedRecipient);

    private enum Access { Member, ProjectLog, Support }

    public static IEndpointRouteBuilder MapPortalEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(BasePath).WithMetadata(new PortalRoute());
        group.MapGet("/domains/{id:guid}", ReadDomainAsync).AddEndpointFilter(Authorize(Access.Member));
        group.MapGet("/events", ReadEventsAsync).AddEndpointFilter(Authorize(Access.ProjectLog));
        group.MapGet("/usage", ReadUsageAsync).AddEndpointFilter(Authorize(Access.Member));
        group.MapGet("/feedback-health", ReadFeedbackHealthAsync).AddEndpointFilter(Authorize(Access.Member));
        group.MapGet("/suppressions", ReadSuppressionsAsync).AddEndpointFilter(Authorize(Access.Member));
        group.MapGet("/suppressions/{id:guid}", ReadSuppressionAsync).AddEndpointFilter(Authorize(Access.Member));
        group.MapGet("/support/cases/{id:guid}", ReadSupportAsync).AddEndpointFilter(Authorize(Access.Support));
        return endpoints;
    }

    private static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> Authorize(Access access) =>
        async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            context.Response.Headers.CacheControl = "no-store";
            var services = context.RequestServices;
            var schemes = services.GetRequiredService<IAuthenticationSchemeProvider>();
            if (await schemes.GetSchemeAsync(SessionScheme) is null)
                return Unavailable(context);

            var session = await context.AuthenticateAsync(SessionScheme);
            if (!session.Succeeded || session.Principal?.Identity?.IsAuthenticated != true)
                return Reject(context, 401, ApiProblem.Unauthenticated, "Unauthorized", "An active portal session is required.");

            var resolver = services.GetService<IPortalGrantResolver>();
            if (resolver is null)
                return Unavailable(context);

            try
            {
                // The normal API key handler remains independent of portal authentication.
                var grant = await resolver.ResolveAsync(session.Principal, context.RequestAborted);
                if (grant is null || grant.Scope == default || string.IsNullOrWhiteSpace(grant.ActorId) ||
                    !Allows(grant, access))
                    return Reject(context, 403, DomainEndpoints.ForbiddenScopeProblemType, "Forbidden", "The portal grant does not permit this read.");

                context.Features.Set(grant);
                return await next(invocation);
            }
            catch (Exception exception) when (exception is InvalidOperationException or TimeoutException
                or System.Data.Common.DbException or CryptographicException)
            {
                // Match the existing core reads' closed behavior for missing or failing readers.
                return Unavailable(context);
            }
        };

    private static bool Allows(PortalGrant grant, Access access)
    {
        if (access == Access.Support)
            return grant.IsSupportOperator && grant.MemberRole is null;
        return !grant.IsSupportOperator &&
            grant.MemberRole is CustomerProjectRole role && Enum.IsDefined(role) &&
            (access != Access.ProjectLog || grant.CanReadProjectLog);
    }

    private static async Task<IResult> ReadDomainAsync(Guid id, HttpContext context, CancellationToken cancellationToken)
    {
        if (!AcceptsQuery(context))
            return BadQuery(context);
        var scope = context.Features.Get<PortalGrant>()!.Scope;
        var reader = context.RequestServices.GetService<IPortalDomainStatusReader>();
        if (reader is null)
            return Unavailable(context);

        var domain = await reader.ReadAsync(scope, id, cancellationToken);
        if (domain is null || domain.Id != id || domain.Scope != scope)
            return NotFound(context);

        return Results.Ok(new
        {
            domain.Id,
            domain.Domain,
            status = domain.Status.ToString().ToLowerInvariant(),
            domain.LastCheckedAt,
            domain.VerifiedAt,
            // The verification status does not establish DNS drift or route state.
            driftDetected = (bool?)null,
            routeDisabled = (bool?)null,
        });
    }

    private static async Task<IResult> ReadEventsAsync(
        Guid? messageId, string? cursor, int? limit, HttpContext context, CancellationToken cancellationToken)
    {
        if (!AcceptsQuery(context, "messageId", "cursor", "limit") ||
            messageId == Guid.Empty || limit is < 1 or > EventPageCursor.MaxPageSize || cursor?.Length > 4096)
            return BadQuery(context);

        var scope = context.Features.Get<PortalGrant>()!.Scope;
        var reader = context.RequestServices.GetKeyedService<EventQueryEndpoints.IEventQueryReader>(typeof(PortalEndpoints));
        var protection = context.RequestServices.GetService<IDataProtectionProvider>();
        if (reader is null || protection is null)
            return Unavailable(context);

        // A stored event ID may incorporate a provider identifier. Keep the event key and
        // the core continuation behind separate portal-only protection purposes.
        var cursorProtector = protection.CreateProtector("Mailer.Portal.EventCursor.v1",
            scope.Tenant.Value, scope.App.Value, messageId?.ToString("D") ?? "all");
        string? readerCursor = null;
        if (cursor is not null)
        {
            try
            {
                readerCursor = cursorProtector.Unprotect(cursor);
            }
            catch (CryptographicException)
            {
                return BadQuery(context);
            }
            if (!EventPageCursor.TryParse(readerCursor, out _))
                return BadQuery(context);
        }

        var query = new EventQueryEndpoints.EventQueryRequest(
            scope.Tenant, scope.App, messageId, null, readerCursor, EventPageCursor.ResolveLimit(limit));
        var page = await reader.ReadAsync(query, cancellationToken);
        var eventProtector = protection.CreateProtector("Mailer.Portal.EventId.v1", scope.Tenant.Value, scope.App.Value);
        return Results.Ok(new
        {
            items = page.Items.Select(item => new
            {
                eventId = eventProtector.Protect(item.EventId),
                item.MessageId,
                item.Type,
                item.OccurredAt,
                item.ObservedAt,
            }).ToArray(),
            nextCursor = page.NextCursor is null ? null : cursorProtector.Protect(page.NextCursor),
            page.HasMore,
        });
    }

    private static async Task<IResult> ReadUsageAsync(
        DateTimeOffset? from, DateTimeOffset? to, string? cursor, int? limit, HttpContext context, CancellationToken cancellationToken)
    {
        if (!AcceptsQuery(context, "from", "to", "cursor", "limit") ||
            (from.HasValue && from.Value.Offset != TimeSpan.Zero) || (to.HasValue && to.Value.Offset != TimeSpan.Zero))
            return BadQuery(context);

        var scope = context.Features.Get<PortalGrant>()!.Scope;
        UsageQuery query;
        try
        {
            // Default to the last seven complete UTC days. Missing bounds cannot create
            // an unbounded range and invalid cursor/window errors never disclose data.
            var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
            var end = to ?? from?.AddDays(7) ?? today;
            query = UsageQuery.Create(scope, from ?? end.AddDays(-7), end, cursor, limit);
            if (query.Cursor is { } continuation &&
                !string.Equals(continuation.BucketKey, scope.Stream.Value, StringComparison.Ordinal))
                return BadQuery(context);
        }
        catch (ArgumentException)
        {
            return BadQuery(context);
        }

        var reader = context.RequestServices.GetKeyedService<IUsageQueryReader>(typeof(PortalEndpoints));
        if (reader is null)
            return Unavailable(context);

        var page = await reader.ReadAsync(query, cancellationToken);
        if (page.Scope != scope || page.Items.Any(item =>
            item.TenantId != scope.Tenant.Value || item.AppId != scope.App.Value || item.StreamId != scope.Stream.Value))
            return Unavailable(context);

        return Results.Ok(new
        {
            page.FromInclusive,
            page.ToExclusive,
            page.Totals,
            page.TotalsReconcile,
            items = page.Items.Select(item => new { item.PeriodDate, item.Totals }),
            page.NextCursor,
            page.HasMore,
        });
    }

    private static async Task<IResult> ReadFeedbackHealthAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (!AcceptsQuery(context))
            return BadQuery(context);

        var reader = context.RequestServices.GetService<IPortalFeedbackHealthReader>();
        if (reader is null)
            return Unavailable(context);

        var scope = context.Features.Get<PortalGrant>()!.Scope;
        return Results.Ok(await reader.ReadAsync(scope, cancellationToken));
    }

    private static async Task<IResult> ReadSuppressionsAsync(
        string? reason, string? cursor, int? limit, HttpContext context, CancellationToken cancellationToken)
    {
        if (!AcceptsQuery(context, "reason", "cursor", "limit") || limit is < 1 or > MaxSuppressionPageSize || cursor?.Length > 4096)
            return BadQuery(context);

        SuppressionReason? selectedReason = null;
        if (reason is not null)
        {
            if (!SuppressionRecord.TryParseReason(reason, out var value))
                return BadQuery(context);
            selectedReason = value;
        }

        var scope = context.Features.Get<PortalGrant>()!.Scope;
        var protection = context.RequestServices.GetService<IDataProtectionProvider>();
        if (context.RequestServices.GetService<ISuppressionQueryReader>() is not IPortalSuppressionPageReader reader ||
            protection is null)
            return Unavailable(context);

        var protector = protection.CreateProtector("Mailer.Portal.SuppressionCursor.v1",
            scope.Tenant.Value, scope.App.Value, scope.Stream.Value, selectedReason?.ToString() ?? "all");
        (DateTimeOffset CreatedAt, Guid Id)? after = null;
        if (cursor is not null)
        {
            string token;
            try
            {
                token = protector.Unprotect(cursor);
            }
            catch (CryptographicException)
            {
                return BadQuery(context);
            }

            if (!EventPageCursor.TryParse(token, out var marker) || marker is null ||
                !Guid.TryParseExact(marker.EventId, "D", out var id) || id == Guid.Empty)
                return BadQuery(context);
            after = (marker.Timestamp, id);
        }

        var pageSize = limit ?? DefaultSuppressionPageSize;
        var records = await reader.ReadPageAsync(scope, selectedReason, after, pageSize + 1, cancellationToken);
        if (records.Count > pageSize + 1 || records.Any(record =>
            !IsVisibleSuppression(record, scope) || (selectedReason is { } filter && record.Reason != filter)))
            return Unavailable(context);

        var hasMore = records.Count > pageSize;
        var last = hasMore ? records[pageSize - 1] : null;
        return Results.Ok(new
        {
            items = records.Take(pageSize).Select(ProjectSuppression).ToArray(),
            nextCursor = last is null ? null : protector.Protect(EventPageCursor.Create(last.CreatedAt, last.Id.ToString("D")).Encode()),
            hasMore,
        });
    }

    private static async Task<IResult> ReadSuppressionAsync(Guid id, HttpContext context, CancellationToken cancellationToken)
    {
        if (!AcceptsQuery(context))
            return BadQuery(context);
        var scope = context.Features.Get<PortalGrant>()!.Scope;
        var reader = context.RequestServices.GetService<ISuppressionQueryReader>();
        if (reader is null)
            return Unavailable(context);

        var record = await reader.FindByIdAsync(id, scope, cancellationToken);
        if (record is null || record.Id != id || !IsVisibleSuppression(record, scope))
            return NotFound(context);

        return Results.Ok(ProjectSuppression(record));
    }

    private static bool IsVisibleSuppression(SuppressionRecord record, Scope scope) =>
        record.ScopeKind != SuppressionScopeKind.Global && record.AppliesTo(scope);

    private static SuppressionItem ProjectSuppression(SuppressionRecord record) =>
        new(record.Id, record.Reason.ToString(), record.CreatedAt, SuppressionQuery.MaskRecipient(record.Recipient));

    private static async Task<IResult> ReadSupportAsync(Guid id, HttpContext context, CancellationToken cancellationToken)
    {
        if (!AcceptsQuery(context))
            return BadQuery(context);
        var grant = context.Features.Get<PortalGrant>()!;
        var reader = context.RequestServices.GetService<IPortalSupportReader>();
        if (reader is null)
            return Unavailable(context);

        var result = await reader.ReadAndAuditAsync(id, grant.ActorId, grant.Scope.Tenant, grant.Scope.App, cancellationToken);
        if (result is null || result.Id != id || result.Tenant != grant.Scope.Tenant || result.App != grant.Scope.App)
            return NotFound(context);
        if (!Enum.IsDefined(result.State) || !Enum.IsDefined(result.Diagnosis))
            return Unavailable(context);

        return Results.Ok(new { result.Id, state = result.State.ToString(), diagnosis = result.Diagnosis.ToString() });
    }

    private static bool AcceptsQuery(HttpContext context, params string[] allowed) =>
        context.Request.Query.All(pair => pair.Value.Count == 1 && !string.IsNullOrWhiteSpace(pair.Value[0]) &&
            allowed.Contains(pair.Key, StringComparer.OrdinalIgnoreCase));

    private static IResult BadQuery(HttpContext context) =>
        Reject(context, 400, ApiProblem.InvalidRequest, "Bad request", "The portal filters are invalid.");

    private static IResult NotFound(HttpContext context) =>
        Reject(context, 404, DomainEndpoints.NotFoundProblemType, "Not found", "The record is not available.");

    private static IResult Unavailable(HttpContext context) =>
        Reject(context, 503, ApiProblem.PrecommitUnavailable, "Service unavailable", "The portal read is unavailable.");

    private static IResult Reject(HttpContext context, int status, string type, string title, string detail) =>
        ApiProblem.Problem(status, type, title, detail, context.Request.Path, context);
}
