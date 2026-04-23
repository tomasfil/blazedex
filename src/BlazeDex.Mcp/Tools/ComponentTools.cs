using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Services;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace BlazeDex.Mcp.Tools;

/// <summary>
/// Blazor component query tools. Each <see cref="McpServerToolAttribute"/>
/// method MUST wrap its body in a try/catch and return a structured error
/// row rather than throwing across the MCP boundary.
/// </summary>
[McpServerToolType]
public sealed class ComponentTools
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 500;

    private readonly IndexService _indexService;
    private readonly ILogger<ComponentTools> _logger;

    public ComponentTools(IndexService indexService, ILogger<ComponentTools> logger)
    {
        _indexService = indexService;
        _logger = logger;
    }

    [McpServerTool(Name = "find_component_usages")]
    [Description(
        "Find every .razor site where a Blazor component is used. Resolves OpenComponent<T> " +
        "invocations from the Razor source generator and maps them back to their source .razor " +
        "line via #line directives. Matches by short name (case-insensitive) or by fully " +
        "qualified type name suffix.")]
    public async Task<FindComponentUsagesResponse> FindComponentUsagesAsync(
        [Description("Component short name (e.g. \"WidgetExample\") or fully qualified type name suffix.")]
        string name,
        CancellationToken cancellationToken,
        [Description("Optional maximum number of rows to return. Defaults to 50, capped at 500.")]
        int limit = DefaultLimit,
        [Description("Optional zero-based row offset for pagination. Defaults to 0.")]
        int offset = 0)
    {
        var effectiveLimit = Math.Clamp(limit, 1, MaxLimit);
        var effectiveOffset = Math.Max(offset, 0);

        try
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return new FindComponentUsagesResponse(
                    Query: name ?? string.Empty,
                    Total: 0,
                    Offset: effectiveOffset,
                    Limit: effectiveLimit,
                    Rows: Array.Empty<ComponentUsageRow>(),
                    Error: "name parameter is required.");
            }

            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var matches = Match(snapshot, name);
            var page = matches
                .Skip(effectiveOffset)
                .Take(effectiveLimit)
                .ToList();

            return new FindComponentUsagesResponse(
                Query: name,
                Total: matches.Count,
                Offset: effectiveOffset,
                Limit: effectiveLimit,
                Rows: page,
                Error: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "find_component_usages failed for {Name}", name);
            return new FindComponentUsagesResponse(
                Query: name ?? string.Empty,
                Total: 0,
                Offset: effectiveOffset,
                Limit: effectiveLimit,
                Rows: Array.Empty<ComponentUsageRow>(),
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    [McpServerTool(Name = "find_unused_components")]
    [Description(
        "Find every Blazor component whose fully qualified name does NOT appear as the " +
        "target of any ComponentUsageRow — LEFT ANTI JOIN of RazorComponents against " +
        "ComponentUsages. Yellow-state (unresolved) components are preserved with the " +
        "reason that blocked semantic resolution. By default excludes public components " +
        "(external callers may be using them) and routable pages (which are entered by URL, " +
        "not parent-component instantiation). Coverage ceiling: components referenced only " +
        "through reflection, dynamic component factories, or string-name lookups cannot be " +
        "detected and will be flagged as false positives — treat the list as a starting " +
        "point, not a proof of deletion.")]
    public async Task<FindUnusedComponentsResponse> FindUnusedComponentsAsync(
        CancellationToken cancellationToken,
        [Description("Include components whose accessibility is public. Defaults to false — public types are assumed to be API surface for external callers.")]
        bool includePublic = false,
        [Description("Include components marked as routable pages (@page / [Route]). Defaults to false — pages are entered by URL, not parent-component instantiation.")]
        bool includePages = false,
        [Description("Optional maximum number of rows to return. Defaults to 50, capped at 500.")]
        int limit = DefaultLimit,
        [Description("Optional zero-based row offset for pagination. Defaults to 0.")]
        int offset = 0)
    {
        var effectiveLimit = Math.Clamp(limit, 1, MaxLimit);
        var effectiveOffset = Math.Max(offset, 0);

        try
        {
            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var matches = ComputeUnusedComponents(snapshot, includePublic, includePages);
            var page = matches
                .Skip(effectiveOffset)
                .Take(effectiveLimit)
                .ToList();

            return new FindUnusedComponentsResponse(
                IncludePublic: includePublic,
                IncludePages: includePages,
                Total: matches.Count,
                Offset: effectiveOffset,
                Limit: effectiveLimit,
                Rows: page,
                Error: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "find_unused_components failed");
            return new FindUnusedComponentsResponse(
                IncludePublic: includePublic,
                IncludePages: includePages,
                Total: 0,
                Offset: effectiveOffset,
                Limit: effectiveLimit,
                Rows: Array.Empty<UnusedComponentResult>(),
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    [McpServerTool(Name = "find_route_conflicts")]
    [Description(
        "Detect route-template collisions — groups of two or more @page components that " +
        "resolve to the same normalized route template. Normalization strips type " +
        "constraints (e.g. '/users/{id:int}' -> '/users/{id}'), lowercases, collapses " +
        "duplicate slashes, and trims trailing slashes. Useful when restructuring page " +
        "routes or tracking down Blazor's 'Route template contains duplicate entry' " +
        "router exception.")]
    public async Task<FindRouteConflictsResponse> FindRouteConflictsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var conflicts = ComputeRouteConflicts(snapshot);

            return new FindRouteConflictsResponse(
                Total: conflicts.Count,
                Rows: conflicts,
                Error: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "find_route_conflicts failed");
            return new FindRouteConflictsResponse(
                Total: 0,
                Rows: Array.Empty<RouteConflictResult>(),
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static List<ComponentUsageRow> Match(IndexSnapshot snapshot, string query)
    {
        var trimmed = query.Trim();
        var result = new List<ComponentUsageRow>();
        foreach (var row in snapshot.ComponentUsages)
        {
            if (string.Equals(row.ComponentName, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(row);
                continue;
            }

            if (row.ComponentFullName is { } full
                && full.EndsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(row);
            }
        }

        return result;
    }

    private static List<UnusedComponentResult> ComputeUnusedComponents(
        IndexSnapshot snapshot,
        bool includePublic,
        bool includePages)
    {
        // WHY: build the "used" set once up front — per-component linear scans of
        // ComponentUsages would turn this into O(components * usages).
        var usedFqns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var usage in snapshot.ComponentUsages)
        {
            if (usage.ComponentFullName is { } full && full.Length > 0)
            {
                usedFqns.Add(full);
            }
        }

        var pageFqns = new HashSet<string>(StringComparer.Ordinal);
        if (!includePages)
        {
            foreach (var page in snapshot.RazorPages)
            {
                if (page.ComponentFullName is { } full && full.Length > 0)
                {
                    pageFqns.Add(full);
                }
            }
        }

        var result = new List<UnusedComponentResult>();
        foreach (var component in snapshot.RazorComponents)
        {
            // WHY: yellow orphan rows with no FQN cannot be matched against the usage
            // set. Surface them with a reason so callers can investigate manually.
            if (component.ComponentFullName is null)
            {
                result.Add(new UnusedComponentResult(
                    ComponentFullName: component.ComponentName,
                    File: component.File,
                    Accessibility: component.Accessibility,
                    Reason: component.Reason ?? "component FQN unresolved — cannot verify usage"));
                continue;
            }

            if (usedFqns.Contains(component.ComponentFullName))
            {
                continue;
            }

            if (!includePublic && string.Equals(component.Accessibility, "public", StringComparison.Ordinal))
            {
                continue;
            }

            if (!includePages && pageFqns.Contains(component.ComponentFullName))
            {
                continue;
            }

            result.Add(new UnusedComponentResult(
                ComponentFullName: component.ComponentFullName,
                File: component.File,
                Accessibility: component.Accessibility,
                Reason: null));
        }

        return result;
    }

    private static List<RouteConflictResult> ComputeRouteConflicts(IndexSnapshot snapshot)
    {
        var groups = new Dictionary<string, List<ConflictEntry>>(StringComparer.Ordinal);
        foreach (var page in snapshot.RazorPages)
        {
            var normalized = RouteNormalization.Normalize(page.RouteTemplate);
            if (normalized.Length == 0)
            {
                continue;
            }

            if (!groups.TryGetValue(normalized, out var bucket))
            {
                bucket = new List<ConflictEntry>();
                groups[normalized] = bucket;
            }

            bucket.Add(new ConflictEntry(
                ComponentFullName: page.ComponentFullName ?? page.ComponentName,
                File: page.File,
                RawTemplate: page.RouteTemplate));
        }

        var result = new List<RouteConflictResult>();
        foreach (var (route, entries) in groups)
        {
            if (entries.Count < 2)
            {
                continue;
            }

            result.Add(new RouteConflictResult(
                RouteTemplate: route,
                Conflicting: entries));
        }

        return result;
    }
}

/// <summary>
/// Shared route-template normalization used by <c>find_route_definitions</c>
/// (C5) and <c>find_route_conflicts</c> (C7). Both tools group and match pages
/// by the same canonical form so a caller who looks up a route via one tool
/// sees the same grouping the other would report.
/// </summary>
internal static class RouteNormalization
{
    /// <summary>
    /// Canonicalizes a Razor <c>@page</c> route template:
    /// <list type="bullet">
    ///   <item><description>strip type/format constraints from route parameters (<c>{id:int}</c> → <c>{id}</c>, including chained constraints like <c>{id:int:min(1)}</c>)</description></item>
    ///   <item><description>lowercase (routes are case-insensitive in Blazor's router)</description></item>
    ///   <item><description>collapse runs of <c>/</c> into a single separator</description></item>
    ///   <item><description>trim trailing <c>/</c> (but preserve the root <c>/</c>)</description></item>
    /// </list>
    /// </summary>
    /// <param name="template">The raw <c>@page</c> template as written in source. <see langword="null"/> or empty returns an empty string.</param>
    /// <returns>The normalized route key, or an empty string when the input was null/empty/whitespace.</returns>
    public static string Normalize(string? template)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return string.Empty;
        }

        var trimmed = template.Trim();
        var sb = new StringBuilder(trimmed.Length);
        var i = 0;
        while (i < trimmed.Length)
        {
            var c = trimmed[i];
            if (c == '{')
            {
                var close = trimmed.IndexOf('}', i + 1);
                if (close < 0)
                {
                    sb.Append(trimmed, i, trimmed.Length - i);
                    break;
                }

                var inner = trimmed.AsSpan(i + 1, close - i - 1);
                var colon = inner.IndexOf(':');
                if (colon >= 0)
                {
                    inner = inner[..colon];
                }

                sb.Append('{');
                foreach (var ch in inner)
                {
                    sb.Append(char.ToLowerInvariant(ch));
                }
                sb.Append('}');
                i = close + 1;
                continue;
            }

            if (c == '/')
            {
                if (sb.Length == 0 || sb[^1] != '/')
                {
                    sb.Append('/');
                }
                i++;
                continue;
            }

            sb.Append(char.ToLowerInvariant(c));
            i++;
        }

        // WHY: preserve the root "/" route as-is — stripping it would collapse
        // every component declaring @page "/" into the empty string and hide
        // genuine home-page conflicts.
        if (sb.Length > 1 && sb[^1] == '/')
        {
            sb.Length--;
        }

        return sb.ToString();
    }
}

/// <summary>
/// Structured response shape for <c>find_unused_components</c>.
/// </summary>
public sealed record FindUnusedComponentsResponse(
    bool IncludePublic,
    bool IncludePages,
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<UnusedComponentResult> Rows,
    string? Error);

/// <summary>
/// One unused component row returned by <c>find_unused_components</c>.
/// </summary>
/// <param name="ComponentFullName">Fully qualified type name of the component, or the short name when the FQN could not be resolved.</param>
/// <param name="File">Absolute path to the declaring <c>.razor</c> source file.</param>
/// <param name="Accessibility">Lowercase accessibility of the component type — mirrors <see cref="RazorComponentRow.Accessibility"/>.</param>
/// <param name="Reason">Populated for yellow-state rows or special-case inclusions; <see langword="null"/> for the normal "no usage found" path.</param>
public sealed record UnusedComponentResult(
    string ComponentFullName,
    string File,
    string Accessibility,
    string? Reason);

/// <summary>
/// Structured response shape for <c>find_route_conflicts</c>.
/// </summary>
public sealed record FindRouteConflictsResponse(
    int Total,
    IReadOnlyList<RouteConflictResult> Rows,
    string? Error);

/// <summary>
/// One collision group returned by <c>find_route_conflicts</c>.
/// </summary>
/// <param name="RouteTemplate">Normalized route template shared by every entry in <see cref="Conflicting"/>.</param>
/// <param name="Conflicting">Two or more <c>@page</c> declarations that resolve to the same normalized route.</param>
public sealed record RouteConflictResult(
    string RouteTemplate,
    IReadOnlyList<ConflictEntry> Conflicting);

/// <summary>
/// One <c>@page</c> declaration participating in a <see cref="RouteConflictResult"/>.
/// </summary>
/// <param name="ComponentFullName">Fully qualified type name of the declaring component, or the short name when unresolved.</param>
/// <param name="File">Absolute path to the declaring <c>.razor</c> source file.</param>
/// <param name="RawTemplate">Route template as originally written in source, before normalization.</param>
public sealed record ConflictEntry(
    string ComponentFullName,
    string File,
    string RawTemplate);
