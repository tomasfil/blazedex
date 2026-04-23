using System.ComponentModel;
using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Services;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace BlazeDex.Mcp.Tools;

/// <summary>
/// Wedge-rule diagnostic tools. Houses rule-engine driven checks that
/// combine multiple Phase 2 row tables to surface latent correctness
/// problems (render-mode conflicts today; dead routes land in Batch 08 /
/// C10). Every tool method wraps its body in try/catch — exceptions
/// never cross the MCP boundary.
/// </summary>
/// <remarks>
/// <para>
/// The rule engine is a private static class so <c>find_render_mode_conflicts</c>
/// can be exercised from unit tests without spinning up the full MCP
/// pipeline. It takes a read-only <see cref="IndexSnapshot"/> and returns
/// a deterministically-ordered list of conflicts — deterministic order is
/// a correctness requirement so snapshot diffs are stable across rebuilds.
/// </para>
/// <para>
/// Rule 2 (Interactive-under-SSR) is a heuristic: it checks the
/// immediate parent for a <c>[StreamRendering]</c> attribute (via
/// <see cref="IndexSnapshot"/>.<c>ComponentApis.ClassAttributes</c>)
/// and suppresses the conflict when the parent is a streaming boundary.
/// Deeper ancestor chains are NOT walked — a non-streaming intermediate
/// component between the SSR root and the interactive child will still
/// produce a false positive. This is a deliberate ceiling trade-off:
/// false positives on advisory-only diagnostics beat false negatives.
/// </para>
/// </remarks>
[McpServerToolType]
public sealed class WedgeTools
{
    private const string ModeInteractiveServer = "InteractiveServer";
    private const string ModeInteractiveWebAssembly = "InteractiveWebAssembly";
    private const string ModeInteractiveAuto = "InteractiveAuto";

    private const string ConflictCrossMode = "CrossMode";
    private const string ConflictInteractiveUnderSsr = "InteractiveUnderSsr";
    private const string ConflictNonComponentOverride = "NonComponentOverride";

    private const string SeverityError = "error";
    private const string SeverityWarning = "warning";

    private readonly IndexService _indexService;
    private readonly ILogger<WedgeTools> _logger;

    public WedgeTools(IndexService indexService, ILogger<WedgeTools> logger)
    {
        _indexService = indexService;
        _logger = logger;
    }

    private const string DeadRouteReasonInterpolatedOnly =
        "only interpolated navigation targets reach this route — coverage gap, cannot confirm live";

    /// <summary>
    /// Evaluates the render-mode rule engine against the current
    /// <see cref="IndexSnapshot"/> and returns every detected conflict.
    /// </summary>
    [McpServerTool(Name = "find_render_mode_conflicts")]
    [Description(
        ".NET 8+ only. Evaluates class-level [RenderMode*] + per-usage " +
        "@rendermode overrides against three rules: (1) CrossMode — parent " +
        "and child both declare a concrete Interactive* mode and they " +
        "differ (neither is InteractiveAuto); (2) InteractiveUnderSsr — a " +
        "child declares Interactive* while its parent has no declared " +
        "render mode (inherits SSR); (3) NonComponentOverride — a per-usage " +
        "@rendermode override targets a type that is not present in the " +
        "solution's component API index. Returns empty for SSR-only corpora. " +
        "Rule 2 is heuristic — it does NOT detect streaming-render " +
        "boundaries, so a legitimately SSR-streamed subtree that hosts an " +
        "Interactive* child will still emit a warning row. Synthetic test " +
        "fixtures for C9 (tests/Fixtures/RenderMode/) are maintained out of " +
        "band; a WASM-only solution with zero render-mode usage will always " +
        "return an empty rows list.")]
    public async Task<FindRenderModeConflictsResponse> FindRenderModeConflictsAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var conflicts = RenderModeRuleEngine.Evaluate(snapshot);

            return new FindRenderModeConflictsResponse(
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
            _logger.LogError(ex, "find_render_mode_conflicts failed");
            return new FindRenderModeConflictsResponse(
                Total: 0,
                Rows: Array.Empty<RenderModeConflict>(),
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Pure, side-effect-free rule engine for the three render-mode
    /// conflict rules. Exposed as an internal static helper so the rule
    /// logic can be unit-tested against a synthesized
    /// <see cref="IndexSnapshot"/> without spinning up
    /// <see cref="IndexService"/>.
    /// </summary>
    internal static class RenderModeRuleEngine
    {
        public static IReadOnlyList<RenderModeConflict> Evaluate(IndexSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);

            if (snapshot.RenderModes.IsDefaultOrEmpty)
            {
                return Array.Empty<RenderModeConflict>();
            }

            // WHY: fast index from FQN → class-level declared mode. A
            // component can have at most one class-level RenderModeRow
            // (attribute multiplicity guarded at the walker) so a flat
            // dictionary is sufficient. Per-usage rows are handled in a
            // second pass because they ride a different conflict rule.
            var classLevelModesByFqn = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var row in snapshot.RenderModes)
            {
                // Class-level rows have UsageFile == null — per-usage
                // overrides always carry a non-null UsageFile.
                if (row.UsageFile is not null)
                {
                    continue;
                }

                // Keep the first resolved mode per FQN so duplicate rows
                // across partial declarations don't overwrite earlier
                // entries with a yellow-stripped value.
                if (!classLevelModesByFqn.ContainsKey(row.ComponentFullName))
                {
                    classLevelModesByFqn[row.ComponentFullName] = row.DeclaredMode;
                }
            }

            // WHY: combined component FQN set from both ComponentApis
            // and RazorComponents — components with no API row (walker
            // filter gap) still appear in RazorComponents. Rule 3 uses
            // this to flag @rendermode overrides on non-components.
            var knownComponentFqns = new HashSet<string>(StringComparer.Ordinal);
            foreach (var api in snapshot.ComponentApis)
            {
                knownComponentFqns.Add(api.ComponentFullName);
            }

            if (!snapshot.RazorComponents.IsDefaultOrEmpty)
            {
                foreach (var rc in snapshot.RazorComponents)
                {
                    if (rc.ComponentFullName is not null)
                    {
                        knownComponentFqns.Add(rc.ComponentFullName);
                    }
                }
            }

            // WHY: streaming-render boundary heuristic for Rule 2 —
            // a component with [StreamRendering] (or [StreamRendering(true)])
            // acts as a boundary that makes interactive children legal even
            // under an SSR ancestor. We index which FQNs carry the
            // attribute so Rule 2 can skip conflicts when any ancestor in
            // the usage chain is a streaming boundary.
            var streamRenderingFqns = new HashSet<string>(StringComparer.Ordinal);
            foreach (var api in snapshot.ComponentApis)
            {
                if (api.ClassAttributes.IsDefaultOrEmpty)
                {
                    continue;
                }

                foreach (var attr in api.ClassAttributes)
                {
                    if (attr.AttributeName.Contains("StreamRendering", StringComparison.Ordinal))
                    {
                        streamRenderingFqns.Add(api.ComponentFullName);
                        break;
                    }
                }
            }

            var fileToOwner = BuildFileToOwningComponent(snapshot);

            var conflicts = new List<RenderModeConflict>();

            // ---------------- Rules 1 + 2 driven by ComponentUsages ----------------
            foreach (var usage in snapshot.ComponentUsages)
            {
                if (usage.ComponentFullName is null)
                {
                    continue;
                }

                if (!fileToOwner.TryGetValue(usage.File, out var parentFqn))
                {
                    continue;
                }

                var childHasClassLevel = classLevelModesByFqn.TryGetValue(
                    usage.ComponentFullName,
                    out var childMode);
                var parentHasClassLevel = classLevelModesByFqn.TryGetValue(
                    parentFqn,
                    out var parentMode);

                // Rule 1 — CrossMode: both parent and child declare a
                // concrete Interactive mode, both resolved, and the two
                // modes differ with neither being InteractiveAuto (Auto
                // is a compatibility layer that can legally nest under
                // either Server or WebAssembly).
                if (childHasClassLevel
                    && parentHasClassLevel
                    && childMode is not null
                    && parentMode is not null
                    && !string.Equals(childMode, parentMode, StringComparison.Ordinal)
                    && !IsInteractiveAuto(childMode)
                    && !IsInteractiveAuto(parentMode))
                {
                    conflicts.Add(new RenderModeConflict(
                        ConflictType: ConflictCrossMode,
                        ParentFqn: parentFqn,
                        ChildFqn: usage.ComponentFullName,
                        ParentMode: parentMode,
                        ChildMode: childMode,
                        UsageFile: usage.File,
                        UsageLine: usage.Line,
                        Severity: SeverityError));
                    continue;
                }

                // Rule 2 — InteractiveUnderSsr: child has any Interactive
                // mode but parent has no declared mode at all (absent
                // from classLevelModesByFqn or present with null).
                // WHY: [StreamRendering] on the parent acts as a boundary
                // that makes interactive children legal at runtime — skip
                // the conflict when the parent carries that attribute.
                // This is a heuristic: we only check the immediate parent,
                // not the full ancestor chain; deeper nesting remains a
                // known ceiling for false positives.
                if (childHasClassLevel
                    && childMode is not null
                    && IsInteractive(childMode)
                    && (!parentHasClassLevel || parentMode is null)
                    && !streamRenderingFqns.Contains(parentFqn))
                {
                    conflicts.Add(new RenderModeConflict(
                        ConflictType: ConflictInteractiveUnderSsr,
                        ParentFqn: parentFqn,
                        ChildFqn: usage.ComponentFullName,
                        ParentMode: null,
                        ChildMode: childMode,
                        UsageFile: usage.File,
                        UsageLine: usage.Line,
                        Severity: SeverityWarning));
                }
            }

            // ---------------- Rule 3 driven by per-usage override rows ------------
            foreach (var row in snapshot.RenderModes)
            {
                // Skip class-level rows — they have no usage location and
                // cannot themselves target a non-component.
                if (row.UsageFile is null)
                {
                    continue;
                }

                if (knownComponentFqns.Contains(row.ComponentFullName))
                {
                    continue;
                }

                conflicts.Add(new RenderModeConflict(
                    ConflictType: ConflictNonComponentOverride,
                    ParentFqn: string.Empty,
                    ChildFqn: row.ComponentFullName,
                    ParentMode: null,
                    ChildMode: row.DeclaredMode,
                    UsageFile: row.UsageFile,
                    UsageLine: row.UsageLine,
                    Severity: SeverityError));
            }

            // WHY: deterministic ordering is a correctness requirement —
            // snapshot diffs must be stable across rebuilds. Sort on
            // (ParentFqn, ChildFqn) with ConflictType as a tiebreaker so
            // two rules hitting the same pair produce a fixed order.
            conflicts.Sort(static (a, b) =>
            {
                var parentCompare = string.CompareOrdinal(a.ParentFqn, b.ParentFqn);
                if (parentCompare != 0)
                {
                    return parentCompare;
                }

                var childCompare = string.CompareOrdinal(a.ChildFqn, b.ChildFqn);
                if (childCompare != 0)
                {
                    return childCompare;
                }

                var typeCompare = string.CompareOrdinal(a.ConflictType, b.ConflictType);
                if (typeCompare != 0)
                {
                    return typeCompare;
                }

                var fileCompare = string.CompareOrdinal(a.UsageFile ?? string.Empty, b.UsageFile ?? string.Empty);
                if (fileCompare != 0)
                {
                    return fileCompare;
                }

                return a.UsageLine.CompareTo(b.UsageLine);
            });

            return conflicts;
        }

        /// <summary>
        /// Builds a map from <c>.razor</c> file path → owning component
        /// FQN using <see cref="IndexSnapshot.ComponentApis"/>. Mirrors
        /// <c>CascadeTools.BuildChildToParentAdjacency</c> so usage rows
        /// can be attributed to their declaring component without an
        /// extra Roslyn round-trip.
        /// </summary>
        private static Dictionary<string, string> BuildFileToOwningComponent(IndexSnapshot snapshot)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var api in snapshot.ComponentApis)
            {
                if (string.IsNullOrEmpty(api.File))
                {
                    continue;
                }

                // First-writer-wins — rare but possible for partial-class files.
                if (!map.ContainsKey(api.File))
                {
                    map[api.File] = api.ComponentFullName;
                }
            }

            return map;
        }

        private static bool IsInteractive(string mode) =>
            string.Equals(mode, ModeInteractiveServer, StringComparison.Ordinal)
            || string.Equals(mode, ModeInteractiveWebAssembly, StringComparison.Ordinal)
            || string.Equals(mode, ModeInteractiveAuto, StringComparison.Ordinal);

        private static bool IsInteractiveAuto(string mode) =>
            string.Equals(mode, ModeInteractiveAuto, StringComparison.Ordinal);
    }

    /// <summary>
    /// Evaluates the dead-route rule engine against the current
    /// <see cref="IndexSnapshot"/> and returns every detected dead or
    /// yellow-dead route row.
    /// </summary>
    [McpServerTool(Name = "find_dead_routes")]
    [Description(
        "Finds Blazor @page routes that have no live in-app navigation " +
        "target pointing at them. Computes a set-difference of RazorPages " +
        "routes against the union of NavLink href literals, imperative " +
        "NavigationManager.NavigateTo(string) literal call targets, and " +
        "raw <a href=\"/...\"> anchor literals collected from .razor.g.cs " +
        "emissions. Parameterized route templates (e.g. /users/{id}, " +
        "/files/{**catchall}) are matched segment-by-segment against each " +
        "candidate — any template segment wrapped in {} matches any path " +
        "segment, and a {**catch-all} parameter matches any number of " +
        "trailing segments. Returns one row per route with zero structural " +
        "matches (resolved=true, hard dead route) plus one yellow row per " +
        "route that is only reached via interpolated nav calls " +
        "(resolved=false, reason populated). Interpolated / " +
        "concatenated NavigateTo + NavLink hrefs are a documented coverage " +
        "gap — the walker emits them as yellow rows so the dead-route " +
        "classifier can flag routes whose only potential reachers sit " +
        "inside a yellow gap.")]
    public async Task<FindDeadRoutesResponse> FindDeadRoutesAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var rows = DeadRouteRuleEngine.Evaluate(snapshot);

            return new FindDeadRoutesResponse(
                Total: rows.Count,
                Rows: rows,
                Error: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "find_dead_routes failed");
            return new FindDeadRoutesResponse(
                Total: 0,
                Rows: Array.Empty<DeadRouteRow>(),
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Pure, side-effect-free dead-route classifier. Separated from the
    /// tool method so the rule logic can be exercised against a synthesised
    /// <see cref="IndexSnapshot"/> without spinning up <see cref="IndexService"/>.
    /// </summary>
    internal static class DeadRouteRuleEngine
    {
        public static IReadOnlyList<DeadRouteRow> Evaluate(IndexSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);

            if (snapshot.RazorPages.IsDefaultOrEmpty)
            {
                return Array.Empty<DeadRouteRow>();
            }

            // WHY: the candidate set is every resolved nav target — we
            // intentionally union NavLink hrefs, NavigateTo literal paths,
            // and raw <a href=/...> anchors. Anchors have no Resolved flag
            // (walker filters literals only) and are treated as resolved.
            var liveTargets = new List<string>();
            var yellowTargets = new List<string>();

            if (!snapshot.NavLinkUsages.IsDefaultOrEmpty)
            {
                foreach (var row in snapshot.NavLinkUsages)
                {
                    if (row.Resolved && !string.IsNullOrEmpty(row.Href))
                    {
                        liveTargets.Add(row.Href);
                    }
                    else if (!row.Resolved)
                    {
                        yellowTargets.Add(row.Href ?? string.Empty);
                    }
                }
            }

            if (!snapshot.NavigateToCalls.IsDefaultOrEmpty)
            {
                foreach (var row in snapshot.NavigateToCalls)
                {
                    if (row.Resolved && !string.IsNullOrEmpty(row.TargetPath))
                    {
                        liveTargets.Add(row.TargetPath);
                    }
                    else if (!row.Resolved)
                    {
                        yellowTargets.Add(row.TargetPath ?? string.Empty);
                    }
                }
            }

            if (!snapshot.AnchorHrefs.IsDefaultOrEmpty)
            {
                foreach (var row in snapshot.AnchorHrefs)
                {
                    if (!string.IsNullOrEmpty(row.Href))
                    {
                        liveTargets.Add(row.Href);
                    }
                }
            }

            // Pre-tokenize candidate paths once so the matcher doesn't split
            // the same string for every route pattern.
            var liveSegmented = SegmentizeCandidates(liveTargets);
            var yellowSegmented = SegmentizeCandidates(yellowTargets);

            var result = new List<DeadRouteRow>();

            foreach (var page in snapshot.RazorPages)
            {
                if (string.IsNullOrEmpty(page.RouteTemplate))
                {
                    continue;
                }

                var templateSegments = SegmentizeTemplate(page.RouteTemplate);

                var hasLive = AnyCandidateMatches(templateSegments, liveSegmented);
                if (hasLive)
                {
                    continue;
                }

                var hasYellow = AnyCandidateMatches(templateSegments, yellowSegmented);
                if (hasYellow)
                {
                    result.Add(new DeadRouteRow(
                        RouteTemplate: page.RouteTemplate,
                        DefiningComponent: page.ComponentFullName ?? string.Empty,
                        File: page.File,
                        Line: page.DeclLine,
                        Resolved: false,
                        Reason: DeadRouteReasonInterpolatedOnly));
                    continue;
                }

                result.Add(new DeadRouteRow(
                    RouteTemplate: page.RouteTemplate,
                    DefiningComponent: page.ComponentFullName ?? string.Empty,
                    File: page.File,
                    Line: page.DeclLine,
                    Resolved: true,
                    Reason: null));
            }

            // WHY: deterministic ordering so snapshot diffs are stable across
            // rebuilds. Sort by (RouteTemplate, DefiningComponent).
            result.Sort(static (a, b) =>
            {
                var routeCompare = string.CompareOrdinal(a.RouteTemplate, b.RouteTemplate);
                if (routeCompare != 0)
                {
                    return routeCompare;
                }

                return string.CompareOrdinal(a.DefiningComponent, b.DefiningComponent);
            });

            return result;
        }

        private static List<string[]> SegmentizeCandidates(List<string> candidates)
        {
            var result = new List<string[]>(candidates.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in candidates)
            {
                if (string.IsNullOrEmpty(path))
                {
                    continue;
                }

                if (!seen.Add(path))
                {
                    continue;
                }

                result.Add(SplitPathSegments(path));
            }

            return result;
        }

        private static bool AnyCandidateMatches(string[] templateSegments, List<string[]> candidates)
        {
            foreach (var candidate in candidates)
            {
                if (RouteMatches(templateSegments, candidate))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Segment-by-segment parameterized route matcher. Accepts
        /// Blazor/ASP.NET routing templates with plain segments, type-less
        /// parameter placeholders (<c>{id}</c>), typed parameters
        /// (<c>{id:int}</c>), optional parameters (<c>{slug?}</c>), and
        /// catch-all parameters (<c>{*rest}</c>, <c>{**catchall}</c>).
        /// Case-insensitive segment comparison — ASP.NET routing is
        /// case-insensitive by default.
        /// </summary>
        /// <remarks>
        /// Microsoft.AspNetCore.Routing.Patterns.RoutePattern.Parse is not
        /// guaranteed to be on the BlazeDex.Mcp server reference surface —
        /// the indexer pulls Roslyn + MSBuild but not ASP.NET Routing. We
        /// implement the simple subset inline to keep the dependency graph
        /// tight.
        /// </remarks>
        internal static bool RouteMatches(string[] templateSegments, string[] pathSegments)
        {
            var t = 0;
            var p = 0;
            while (t < templateSegments.Length)
            {
                var seg = templateSegments[t];

                if (IsCatchAllParameter(seg))
                {
                    // WHY: a catch-all parameter consumes the rest of the
                    // path regardless of segment count. It must be the last
                    // template segment (enforced by ASP.NET routing); we
                    // short-circuit unconditionally.
                    return true;
                }

                if (IsOptionalParameter(seg))
                {
                    if (p >= pathSegments.Length)
                    {
                        // WHY: no path segment left but the parameter is
                        // optional — walk the remaining template segments
                        // and require they all also be optional / catch-all
                        // for the match to hold.
                        for (var i = t; i < templateSegments.Length; i++)
                        {
                            var remaining = templateSegments[i];
                            if (!IsOptionalParameter(remaining) && !IsCatchAllParameter(remaining))
                            {
                                return false;
                            }
                        }

                        return true;
                    }

                    t++;
                    p++;
                    continue;
                }

                if (p >= pathSegments.Length)
                {
                    return false;
                }

                if (IsParameter(seg))
                {
                    // WHY: plain parameter consumes any single path segment.
                    t++;
                    p++;
                    continue;
                }

                if (!string.Equals(seg, pathSegments[p], StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                t++;
                p++;
            }

            // WHY: template exhausted — match only when the path is also
            // exhausted. Extra path segments without a catch-all fall through
            // as a mismatch.
            return p == pathSegments.Length;
        }

        internal static string[] SegmentizeTemplate(string template) => SplitPathSegments(template);

        private static string[] SplitPathSegments(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return Array.Empty<string>();
            }

            // WHY: trim an optional leading '/' so splits don't produce an
            // empty leading segment. Query strings are stripped — ASP.NET
            // routing discards the query when resolving templates.
            var working = path;
            var queryIdx = working.IndexOf('?');
            if (queryIdx >= 0)
            {
                working = working[..queryIdx];
            }

            if (working.StartsWith("/", StringComparison.Ordinal))
            {
                working = working[1..];
            }

            if (working.EndsWith("/", StringComparison.Ordinal))
            {
                working = working[..^1];
            }

            if (working.Length == 0)
            {
                return Array.Empty<string>();
            }

            return working.Split('/');
        }

        private static bool IsParameter(string segment) =>
            segment.Length >= 2
            && segment[0] == '{'
            && segment[^1] == '}';

        /// <summary>
        /// Strips constraint, default-value, and regex annotations from a
        /// parameterized route segment's inner text so downstream predicates
        /// only see the bare parameter name (and an optional trailing <c>?</c>).
        /// Handles: <c>{id:int}</c>, <c>{id=42}</c>, <c>{id:regex(^\\d+$)}</c>,
        /// <c>{id:int:min(1)}</c>. The simplest correct approach is to strip
        /// everything from the first <c>=</c> (default) and the first <c>:</c>
        /// (constraint chain), whichever comes first.
        /// </summary>
        private static string StripConstraints(string inner)
        {
            // WHY: default values (`{slug=home}`) — strip from `=` onwards.
            var eqIdx = inner.IndexOf('=');
            if (eqIdx >= 0)
            {
                inner = inner[..eqIdx];
            }

            // WHY: type/regex/chained constraints (`{id:int}`, `{id:regex(...)}`,
            // `{id:int:min(1)}`) — strip from the first `:` onwards. The optional
            // `?` suffix always appears BEFORE any constraint in the spec grammar
            // (`{slug?}`, `{slug:int?}`), but some authors write `{slug?:int}`.
            // Stripping at `:` preserves the `?` when it precedes the constraint.
            var colonIdx = inner.IndexOf(':');
            if (colonIdx >= 0)
            {
                // WHY: the optional `?` sometimes appears after constraints in the
                // form `{slug:int?}` — preserve it by appending if the last char
                // of the original inner was `?`.
                var hadTrailingOptional = inner.EndsWith('?');
                inner = inner[..colonIdx];
                if (hadTrailingOptional && !inner.EndsWith('?'))
                {
                    inner += '?';
                }
            }

            return inner;
        }

        private static bool IsOptionalParameter(string segment)
        {
            if (!IsParameter(segment))
            {
                return false;
            }

            var inner = StripConstraints(segment[1..^1]);
            return inner.EndsWith('?');
        }

        private static bool IsCatchAllParameter(string segment)
        {
            if (!IsParameter(segment))
            {
                return false;
            }

            // Catch-all parameters start with `*` or `**` inside the braces
            // (e.g. `{*rest}` / `{**catchall}`).
            var inner = StripConstraints(segment[1..^1]);
            return inner.StartsWith("*", StringComparison.Ordinal);
        }
    }
}

/// <summary>
/// Top-level response envelope for <c>find_render_mode_conflicts</c>.
/// </summary>
/// <param name="Total">Number of conflict rows returned.</param>
/// <param name="Rows">Conflict rows, sorted deterministically by parent FQN, child FQN, conflict type, usage file, usage line.</param>
/// <param name="Error">Populated when the tool failed entirely.</param>
public sealed record FindRenderModeConflictsResponse(
    int Total,
    IReadOnlyList<RenderModeConflict> Rows,
    string? Error);

/// <summary>
/// One render-mode conflict row emitted by
/// <c>WedgeTools.RenderModeRuleEngine</c>.
/// </summary>
/// <param name="ConflictType">
/// Rule identifier: <c>"CrossMode"</c> | <c>"InteractiveUnderSsr"</c> |
/// <c>"NonComponentOverride"</c>.
/// </param>
/// <param name="ParentFqn">Fully qualified type name of the parent component hosting the usage. Empty string for <c>NonComponentOverride</c> rows (no parent context).</param>
/// <param name="ChildFqn">Fully qualified type name of the child component the conflict is attributed to.</param>
/// <param name="ParentMode">Parent component's declared render mode; <see langword="null"/> for SSR/inherit.</param>
/// <param name="ChildMode">Child component's declared render mode; <see langword="null"/> when the override was an unrecognized expression.</param>
/// <param name="UsageFile">Absolute path to the <c>.razor</c> source file containing the usage site; <see langword="null"/> when the row has no usage location.</param>
/// <param name="UsageLine">1-based line number of the usage site inside <see cref="UsageFile"/>.</param>
/// <param name="Severity">Severity classification: <c>"error"</c> for hard conflicts (Rules 1 + 3) or <c>"warning"</c> for the heuristic Rule 2.</param>
public sealed record RenderModeConflict(
    string ConflictType,
    string ParentFqn,
    string ChildFqn,
    string? ParentMode,
    string? ChildMode,
    string? UsageFile,
    int UsageLine,
    string Severity);

/// <summary>
/// Top-level response envelope for <c>find_dead_routes</c>.
/// </summary>
/// <param name="Total">Number of dead-route rows returned.</param>
/// <param name="Rows">Dead-route rows, sorted deterministically by route template then defining component.</param>
/// <param name="Error">Populated when the tool failed entirely.</param>
public sealed record FindDeadRoutesResponse(
    int Total,
    IReadOnlyList<DeadRouteRow> Rows,
    string? Error);

/// <summary>
/// One dead-route row emitted by <c>WedgeTools.DeadRouteRuleEngine</c>.
/// </summary>
/// <param name="RouteTemplate">The <c>@page</c> directive template that cannot be reached by any resolved nav target.</param>
/// <param name="DefiningComponent">Fully qualified type name of the component that declares the route; empty string when the walker could not resolve it.</param>
/// <param name="File">Absolute path to the <c>.razor</c> source file that contains the <c>@page</c> directive.</param>
/// <param name="Line">1-based line number of the <c>@page</c> directive inside <see cref="File"/>; <c>0</c> when the position was not recovered.</param>
/// <param name="Resolved"><see langword="true"/> for a hard-dead route (no candidate reachers at all); <see langword="false"/> for a yellow-dead route where only interpolated nav targets were seen.</param>
/// <param name="Reason">Populated when <see cref="Resolved"/> is <see langword="false"/> — explains the coverage gap.</param>
public sealed record DeadRouteRow(
    string RouteTemplate,
    string DefiningComponent,
    string File,
    int Line,
    bool Resolved,
    string? Reason);
