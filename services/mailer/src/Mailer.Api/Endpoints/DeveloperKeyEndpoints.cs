using System.Security.Claims;
using System.Security.Cryptography;
using Mailer.Api.Security;
using Mailer.Domain.Customers;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;

namespace Mailer.Api.Endpoints;

/// <summary>Opt-in management endpoints. A server SDK key cannot authorize its own replacement.</summary>
public static class DeveloperKeyEndpoints
{
    public static IEndpointRouteBuilder MapDeveloperKeyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/v1/developer-keys")
            .RequireAuthorization(policy => policy.AddAuthenticationSchemes("DeveloperSession").RequireAuthenticatedUser());

        group.MapPost("", (HttpContext context, DeveloperKeyStore keys) => keys.Issue(context));
        group.MapPost("/{id:guid}/rotate", (Guid id, HttpContext context, DeveloperKeyStore keys) =>
            keys.Issue(context, id));
        group.MapDelete("/{id:guid}", (Guid id, HttpContext context, DeveloperKeyStore keys) =>
            keys.Revoke(context, id));
        return endpoints;
    }
}

/// <summary>
/// Register one instance for both the isolated management endpoints and IApiCredentialLookup.
/// The project resolver supplies the current server-side project, including its membership and approval.
/// </summary>
public sealed class DeveloperKeyStore(Func<Scope, CustomerProject?> resolveProject) : IApiCredentialLookup
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, (Guid Project, ApiCredential Grant)> _byId = new();
    private readonly Dictionary<string, Guid> _byHash = new(StringComparer.Ordinal);

    public ApiCredential? FindByPresentedKey(string? presentedKey)
    {
        if (string.IsNullOrWhiteSpace(presentedKey) || presentedKey.Length > ApiCredential.MaxRawKeyLength)
        {
            return null;
        }

        var digest = ApiCredential.ComputeKeyHash(presentedKey);
        lock (_gate)
        {
            if (!_byHash.TryGetValue(digest, out var id))
            {
                return null;
            }

            var (projectId, grant) = _byId[id];
            var project = resolveProject(grant.Scope);
            return project is { IsActive: true, ExternalActivationEnabled: true } &&
                project.Id == projectId && Matches(project, grant.Scope) ? grant : null;
        }
    }

    internal IResult Issue(HttpContext context, Guid? replace = null)
    {
        context.Response.Headers.CacheControl = "no-store";
        lock (_gate)
        {
            var project = Authorize(context.User, out var scope);
            if (project is not { IsActive: true, ExternalActivationEnabled: true })
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (replace is Guid oldId && !Owns(oldId, project.Id, scope))
            {
                return Results.NotFound();
            }

            var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var grant = ApiCredential.Create(Guid.NewGuid(), scope, key);
            _byHash.Add(grant.KeyHash, grant.Id);
            _byId.Add(grant.Id, (project.Id, grant));
            if (replace.HasValue)
            {
                Remove(replace.Value);
            }
            return Results.Json(new { grant.Id, Key = key }, statusCode: StatusCodes.Status201Created);
        }
    }

    internal IResult Revoke(HttpContext context, Guid id)
    {
        lock (_gate)
        {
            // Withdrawing external approval must never prevent an authorized member from revoking keys.
            var project = Authorize(context.User, out var scope);
            if (project is null)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            if (!Owns(id, project.Id, scope))
            {
                return Results.NotFound();
            }
            Remove(id);
            return Results.NoContent();
        }
    }

    private bool Owns(Guid id, Guid project, Scope scope) =>
        _byId.TryGetValue(id, out var current) && current.Project == project && current.Grant.Scope == scope;

    private void Remove(Guid id)
    {
        _byHash.Remove(_byId[id].Grant.KeyHash);
        _byId.Remove(id);
    }

    private static bool Matches(CustomerProject project, Scope scope) =>
        project.Tenant.Equals(scope.Tenant) && project.Project.Equals(scope.App);

    private CustomerProject? Authorize(ClaimsPrincipal user, out Scope scope)
    {
        scope = default;
        if (user.Identities.ToArray() is not [{ IsAuthenticated: true } identity])
        {
            return null;
        }
        string? Single(string type) => identity.FindAll(type).ToArray() is [var claim] ? claim.Value : null;
        var member = Single(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(member) ||
            !TenantId.TryCreate(Single(ApiKeyAuthenticationHandler.TenantClaimType), out var tenant) ||
            !AppId.TryCreate(Single(ApiKeyAuthenticationHandler.AppClaimType), out var app) ||
            !StreamId.TryCreate(Single(ApiKeyAuthenticationHandler.StreamClaimType), out var stream))
        {
            return null;
        }

        scope = Scope.Create(tenant, app, stream);
        var project = resolveProject(scope);
        return project is not null && Matches(project, scope) && project.Roles.Any(role =>
            role.IsActive && role.MemberId == member &&
            role.Role is CustomerProjectRole.Owner or CustomerProjectRole.Admin or CustomerProjectRole.Developer)
            ? project : null;
    }
}
