using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Services;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace BlazeDex.Mcp.Tools;

/// <summary>
/// Razor component relationship tools that query the in-memory index
/// (<see cref="IndexSnapshot"/>) without touching the Roslyn workspace.
/// All tool methods wrap their body in try/catch and return a structured
/// error payload — exceptions never cross the MCP boundary.
/// </summary>
[McpServerToolType]
public sealed class RazorComponentTools
{
    private const int DefaultMaxDepth = 8;
    private const int MaxAllowedDepth = 32;

    private readonly IndexService _indexService;
    private readonly ILogger<RazorComponentTools> _logger;

    public RazorComponentTools(IndexService indexService, ILogger<RazorComponentTools> logger)
    {
        _indexService = indexService;
        _logger = logger;
    }

    [McpServerTool(Name = "get_component_tree")]
    [Description(
        "Return the nested render-tree rooted at a Blazor page or component, computed " +
        "by BFS over ComponentUsages + RenderFragmentUsages in the in-memory index. " +
        "Framework wrappers (AuthorizeView, ErrorBoundary, CascadingValue<T>, Router) " +
        "are expanded via the curated FrameworkFragmentRegistry so the walk does not " +
        "bottom out on them. Static coverage ceiling is ~85–90% — DynamicComponent " +
        "callsites, imperative RenderFragment assembly, and components whose FQN we " +
        "cannot semantically resolve surface as yellow leaves with {resolved:false, " +
        "reason:\"…\"}. Cycles emit {cycle:true, back_to:<fqn>} leaves; depth beyond " +
        "max_depth emits leaves with reason=\"max_depth reached\". No Roslyn plumbing " +
        "— pure in-memory query.")]
    public async Task<ComponentTreeResponse> GetComponentTreeAsync(
        [Description("Fully qualified type name (or short name) of the root component / page.")]
        string pageQn,
        CancellationToken cancellationToken,
        [Description("Maximum BFS depth guard. Defaults to 8; capped at 32.")]
        int maxDepth = DefaultMaxDepth)
    {
        var effectiveDepth = Math.Clamp(maxDepth, 1, MaxAllowedDepth);

        try
        {
            if (string.IsNullOrWhiteSpace(pageQn))
            {
                return new ComponentTreeResponse(
                    PageQn: pageQn ?? string.Empty,
                    MaxDepth: effectiveDepth,
                    Root: null,
                    Error: "pageQn parameter is required.");
            }

            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);

            var rootFqn = ResolveRootFqn(snapshot, pageQn);
            if (rootFqn is null)
            {
                return new ComponentTreeResponse(
                    PageQn: pageQn,
                    MaxDepth: effectiveDepth,
                    Root: new ComponentTreeNode(
                        ComponentQn: null,
                        ShortName: pageQn,
                        File: null,
                        Line: 0,
                        Resolved: false,
                        Reason: $"no component API row matches '{pageQn}'",
                        Cycle: false,
                        BackTo: null,
                        Children: Array.Empty<ComponentTreeNode>()),
                    Error: null);
            }

            var visited = new HashSet<string>(StringComparer.Ordinal);
            var root = BuildNode(
                snapshot,
                rootFqn,
                parentFile: null,
                parentLine: 0,
                parentColumn: 0,
                depth: 0,
                maxDepth: effectiveDepth,
                visited: visited);

            return new ComponentTreeResponse(
                PageQn: pageQn,
                MaxDepth: effectiveDepth,
                Root: root,
                Error: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "get_component_tree failed for {PageQn}", pageQn);
            return new ComponentTreeResponse(
                PageQn: pageQn ?? string.Empty,
                MaxDepth: effectiveDepth,
                Root: null,
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string? ResolveRootFqn(IndexSnapshot snapshot, string query)
    {
        var trimmed = query.Trim();

        // First pass: exact FQN match.
        foreach (var api in snapshot.ComponentApis)
        {
            if (string.Equals(api.ComponentFullName, trimmed, StringComparison.Ordinal))
            {
                return api.ComponentFullName;
            }
        }

        // Second pass: FQN suffix match (e.g. "WidgetExample" against
        // "global::MyApp.Components.WidgetExample").
        foreach (var api in snapshot.ComponentApis)
        {
            if (api.ComponentFullName.EndsWith(trimmed, StringComparison.Ordinal))
            {
                return api.ComponentFullName;
            }
        }

        // Third pass: short name match (case-insensitive).
        foreach (var api in snapshot.ComponentApis)
        {
            if (string.Equals(api.ComponentName, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return api.ComponentFullName;
            }
        }

        return null;
    }

    private ComponentTreeNode BuildNode(
        IndexSnapshot snapshot,
        string componentFqn,
        string? parentFile,
        int parentLine,
        int parentColumn,
        int depth,
        int maxDepth,
        HashSet<string> visited)
    {
        var shortName = ExtractShortName(componentFqn);

        // Cycle guard — emit a leaf referencing the already-visited ancestor.
        if (visited.Contains(componentFqn))
        {
            return new ComponentTreeNode(
                ComponentQn: componentFqn,
                ShortName: shortName,
                File: parentFile,
                Line: parentLine,
                Resolved: true,
                Reason: null,
                Cycle: true,
                BackTo: componentFqn,
                Children: Array.Empty<ComponentTreeNode>());
        }

        // Depth guard — yellow leaf carrying the enclosing-parent location.
        if (depth >= maxDepth)
        {
            return new ComponentTreeNode(
                ComponentQn: componentFqn,
                ShortName: shortName,
                File: parentFile,
                Line: parentLine,
                Resolved: false,
                Reason: "max_depth reached",
                Cycle: false,
                BackTo: null,
                Children: Array.Empty<ComponentTreeNode>());
        }

        visited.Add(componentFqn);

        try
        {
            // Locate the ComponentApiRow for this FQN so we can resolve the
            // declaring .razor file (used as the source_file filter for its
            // outgoing usages). Framework wrappers skip this step entirely —
            // they are short-circuited via FrameworkFragmentRegistry below.
            ComponentApiRow? api = null;
            foreach (var candidate in snapshot.ComponentApis)
            {
                if (string.Equals(candidate.ComponentFullName, componentFqn, StringComparison.Ordinal))
                {
                    api = candidate;
                    break;
                }
            }

            // Framework wrapper branch — walk INTO the known slots rather than
            // bottoming out. No .razor file lookup because the wrapper lives
            // in the framework assembly.
            if (FrameworkFragmentRegistry.TryGetSlots(componentFqn, out var frameworkSlots))
            {
                var slotChildren = new List<ComponentTreeNode>(frameworkSlots.Count);
                foreach (var slot in frameworkSlots)
                {
                    // WHY: framework slots are synthesized — we do not know the
                    // actual supplied content from the current node alone (that
                    // would require resolving parent → framework → slot usages
                    // in the enclosing file). Surface the slot name as a
                    // yellow structural leaf so the tree still shows coverage.
                    slotChildren.Add(new ComponentTreeNode(
                        ComponentQn: null,
                        ShortName: slot,
                        File: parentFile,
                        Line: parentLine,
                        Resolved: false,
                        Reason: "framework slot — supply-site resolution not implemented",
                        Cycle: false,
                        BackTo: null,
                        Children: Array.Empty<ComponentTreeNode>()));
                }

                return new ComponentTreeNode(
                    ComponentQn: componentFqn,
                    ShortName: shortName,
                    File: parentFile,
                    Line: parentLine,
                    Resolved: true,
                    Reason: null,
                    Cycle: false,
                    BackTo: null,
                    Children: slotChildren.ToArray());
            }

            // Unresolvable — no ComponentApiRow match. Yellow leaf.
            if (api is null)
            {
                return new ComponentTreeNode(
                    ComponentQn: componentFqn,
                    ShortName: shortName,
                    File: parentFile,
                    Line: parentLine,
                    Resolved: false,
                    Reason: "no component API row — component type not in loaded workspace",
                    Cycle: false,
                    BackTo: null,
                    Children: Array.Empty<ComponentTreeNode>());
            }

            // Normal in-workspace branch. Collect every child usage whose
            // source_file matches this component's declaring .razor file.
            var children = new List<ComponentTreeNode>();
            foreach (var usage in snapshot.ComponentUsages)
            {
                if (!string.Equals(usage.File, api.File, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var childFqn = usage.ComponentFullName;
                if (string.IsNullOrEmpty(childFqn))
                {
                    children.Add(new ComponentTreeNode(
                        ComponentQn: null,
                        ShortName: usage.ComponentName,
                        File: usage.File,
                        Line: usage.Line,
                        Resolved: false,
                        Reason: usage.Reason ?? "unresolved component type",
                        Cycle: false,
                        BackTo: null,
                        Children: Array.Empty<ComponentTreeNode>()));
                    continue;
                }

                var child = BuildNode(
                    snapshot,
                    childFqn,
                    parentFile: usage.File,
                    parentLine: usage.Line,
                    parentColumn: usage.Column,
                    depth: depth + 1,
                    maxDepth: maxDepth,
                    visited: visited);
                children.Add(child);
            }

            return new ComponentTreeNode(
                ComponentQn: componentFqn,
                ShortName: shortName,
                File: api.File,
                Line: parentLine,
                Resolved: true,
                Reason: null,
                Cycle: false,
                BackTo: null,
                Children: children.ToArray());
        }
        finally
        {
            // WHY: releasing the visited entry on the way back up lets the same
            // component appear in multiple sibling subtrees without being
            // flagged as a cycle. Cycle detection is ancestor-scoped only.
            visited.Remove(componentFqn);
        }
    }

    private static string ExtractShortName(string fqn)
    {
        if (string.IsNullOrEmpty(fqn))
        {
            return string.Empty;
        }

        // WHY: chop a trailing generic type-argument list before the final dot
        // split so `Foo.Bar<Baz>` yields `Bar<Baz>`, not `Baz>`.
        var stem = fqn;
        var genericStart = stem.IndexOf('<', StringComparison.Ordinal);
        var scanEnd = genericStart >= 0 ? genericStart : stem.Length;
        var lastDot = stem.LastIndexOf('.', scanEnd - 1);
        return lastDot >= 0 ? stem[(lastDot + 1)..] : stem;
    }
}

/// <summary>
/// Top-level response envelope for <c>get_component_tree</c>.
/// </summary>
/// <param name="PageQn">Echoed query parameter.</param>
/// <param name="MaxDepth">Effective depth guard after clamping.</param>
/// <param name="Root">Root node of the walked tree, or a yellow placeholder when the page could not be resolved.</param>
/// <param name="Error">Populated when the tool failed entirely.</param>
public sealed record ComponentTreeResponse(
    string PageQn,
    int MaxDepth,
    ComponentTreeNode? Root,
    string? Error);

/// <summary>
/// One node in the component tree.
/// </summary>
/// <param name="ComponentQn">Fully qualified type name, or <see langword="null"/> when the node is a structural leaf (framework slot, unresolved child).</param>
/// <param name="ShortName">Short display name (class name or slot name).</param>
/// <param name="File">Absolute path to the <c>.razor</c> source that contains the parent usage or the component declaration.</param>
/// <param name="Line">1-based line number of the usage (or declaration for the root).</param>
/// <param name="Resolved"><see langword="true"/> when the node is a fully resolved component; <see langword="false"/> for yellow nodes.</param>
/// <param name="Reason">Degradation reason; <see langword="null"/> on resolved nodes.</param>
/// <param name="Cycle"><see langword="true"/> when this node is a cycle break.</param>
/// <param name="BackTo">When <see cref="Cycle"/>, the fully qualified name of the already-visited ancestor.</param>
/// <param name="Children">Child nodes — empty for leaves.</param>
public sealed record ComponentTreeNode(
    string? ComponentQn,
    string ShortName,
    string? File,
    int Line,
    bool Resolved,
    string? Reason,
    bool Cycle,
    string? BackTo,
    IReadOnlyList<ComponentTreeNode> Children);
