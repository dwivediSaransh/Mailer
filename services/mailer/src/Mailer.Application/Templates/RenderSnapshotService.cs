using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Mailer.Domain.Templates;

namespace Mailer.Application.Templates;

/// <summary>
/// The two deterministic renderings a template version can produce. The snapshot service depends
/// on this boundary so a test can count renders and prove a retry does not re-render, while
/// production uses the safe renderer unchanged.
/// </summary>
public interface ITemplateRenderer
{
    /// <summary>Renders the plain-text form; throws when validation fails.</summary>
    string RenderPlain(
        TemplateVersion version,
        TemplateVariableSchema schema,
        IReadOnlyDictionary<string, string> variables);

    /// <summary>Renders the HTML form; throws when validation fails.</summary>
    string RenderHtml(
        TemplateVersion version,
        TemplateVariableSchema schema,
        IReadOnlyDictionary<string, string> variables);
}

/// <summary>
/// Adapts the approved <see cref="SafeTemplateRenderer"/> to <see cref="ITemplateRenderer"/>.
/// </summary>
public sealed class SafeTemplateRendererAdapter : ITemplateRenderer
{
    /// <inheritdoc/>
    public string RenderPlain(
        TemplateVersion version,
        TemplateVariableSchema schema,
        IReadOnlyDictionary<string, string> variables) =>
        SafeTemplateRenderer.RenderPlain(version, schema, variables);

    /// <inheritdoc/>
    public string RenderHtml(
        TemplateVersion version,
        TemplateVariableSchema schema,
        IReadOnlyDictionary<string, string> variables) =>
        SafeTemplateRenderer.RenderHtml(version, schema, variables);
}

/// <summary>
/// Renders a template once and pins the result as an immutable <see cref="RenderedContent"/>.
///
/// Pinning rules:
/// - The first render for a (template version, schema, variables) key freezes both forms, their
///   UTF-8 bytes, SHA-256 hashes, byte lengths, the version's content hash and the canonical
///   hashes of the schema and variables. The snapshot instance is then reused for that key.
/// - A retry that passes the previously pinned snapshot returns that same instance when it still
///   matches the requested version, schema and variables, and performs no render at all. This is
///   what makes a retry use the original bytes after a newer template version exists: the caller
///   pins the snapshot from admission, and a newer version never replaces it.
/// - A different version, schema or variable set renders a new snapshot; a stale pin never wins
///   over a genuinely different input.
/// - A failed render (missing, undeclared or mistyped variable, blocked URI scheme, malformed
///   placeholder) throws <see cref="TemplateRenderException"/> and caches nothing, so a later
///   valid render is not poisoned by the failure.
/// </summary>
/// <remarks>
/// This is an in-memory admission-scoped helper, not a process-wide cache. Instances must not
/// be registered as singletons: they keep all distinct snapshots for their lifetime. A durable
/// message snapshot/retention boundary is required before wiring this helper to live delivery.
/// </remarks>
public sealed class RenderSnapshotService
{
    private readonly ITemplateRenderer _renderer;
    private readonly ConcurrentDictionary<SnapshotKey, RenderedContent> _snapshots = new();
    private readonly object _gate = new();

    /// <summary>Creates a service that uses the safe template renderer.</summary>
    public RenderSnapshotService()
        : this(new SafeTemplateRendererAdapter())
    {
    }

    /// <summary>
    /// Creates a service with an injected renderer, for tests that must prove how many renders happen.
    /// </summary>
    /// <exception cref="ArgumentNullException">The renderer is null.</exception>
    public RenderSnapshotService(ITemplateRenderer renderer)
    {
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
    }

    /// <summary>Number of snapshots currently pinned in this service instance; bounded by distinct keys.</summary>
    public int PinnedSnapshotCount
    {
        get
        {
            lock (_gate)
            {
                return _snapshots.Count;
            }
        }
    }

    /// <summary>
    /// Renders and pins a snapshot, or returns the pinned one. When <paramref name="pinned"/> is
    /// supplied and matches the request exactly, it is returned without rendering; otherwise the
    /// request is rendered once and cached.
    /// </summary>
    /// <param name="version">The immutable template version to render; must not be null.</param>
    /// <param name="schema">The declared variable schema; must not be null.</param>
    /// <param name="variables">The exact variable values keyed by name; must not be null.</param>
    /// <param name="pinned">
    /// The snapshot from a previous attempt, if any. When it matches this version, schema and
    /// variables it is returned unchanged; when it does not match it is ignored and a new snapshot
    /// is produced for the actual request.
    /// </param>
    /// <returns>The frozen snapshot for the request; never null.</returns>
    /// <exception cref="ArgumentNullException">Any argument is null.</exception>
    /// <exception cref="TemplateRenderException">The template, schema or variables fail validation or the renderer rejects the input.</exception>
    public RenderedContent Render(
        TemplateVersion version,
        TemplateVariableSchema schema,
        IReadOnlyDictionary<string, string> variables,
        RenderedContent? pinned = null)
    {
        if (version is null)
        {
            throw new ArgumentNullException(nameof(version));
        }

        if (schema is null)
        {
            throw new ArgumentNullException(nameof(schema));
        }

        if (variables is null)
        {
            throw new ArgumentNullException(nameof(variables));
        }

        // Freeze the request map before computing its identity or rendering either form.
        variables = new Dictionary<string, string>(variables, StringComparer.Ordinal);
        string schemaFingerprint = RenderedContent.ComputeSchemaFingerprint(schema);
        string variablesHash = RenderedContent.ComputeVariablesHash(variables);

        if (pinned is not null && pinned.Matches(version, schemaFingerprint, variablesHash))
        {
            return pinned;
        }

        var key = new SnapshotKey(
            version,
            schemaFingerprint,
            variablesHash);

        lock (_gate)
        {
            if (_snapshots.TryGetValue(key, out RenderedContent? cached))
            {
                return cached;
            }

            string plainText = _renderer.RenderPlain(version, schema, variables);
            string htmlText = _renderer.RenderHtml(version, schema, variables);
            var snapshot = new RenderedContent(
                version,
                plainText,
                htmlText,
                schemaFingerprint,
                variablesHash,
                DateTimeOffset.UtcNow);

            _snapshots[key] = snapshot;
            return snapshot;
        }
    }

    private sealed record SnapshotKey(
        TemplateVersion Version,
        string SchemaFingerprint,
        string VariablesHash);
}