using System.Collections.Immutable;
using BlazeDex.Mcp.Services;

namespace BlazeDex.Mcp.Indexing;

/// <summary>
/// Immutable snapshot of the Tier 1 in-memory index for one workspace build.
/// Holds POCO rows only — NEVER any Roslyn object (<c>ISymbol</c>,
/// <c>SyntaxNode</c>, <c>SyntaxTree</c>, <c>Compilation</c>) because those
/// pin the entire compilation graph alive.
/// </summary>
/// <remarks>
/// Two-layer shape (Step 4 task 03):
/// <list type="bullet">
///   <item><description>
///     <b>Layer 1 — <see cref="ProjectSnapshots"/>:</b> one
///     <see cref="ProjectSnapshot"/> per loaded project, each owning its
///     own stat fingerprint + per-project row contributions. Enables
///     per-project freshness validation and per-project SQLite persistence.
///   </description></item>
///   <item><description>
///     <b>Layer 2 — derived union arrays:</b> <see cref="ComponentUsages"/>,
///     <see cref="RazorComponents"/>, <see cref="RazorPages"/>,
///     <see cref="HandlerBindings"/>, <see cref="ComponentApis"/> are the
///     flat concatenation of every <see cref="ProjectSnapshot"/>'s rows.
///     Tool code reads exclusively from these to preserve existing query
///     semantics without paying an O(projects) scan per call.
///   </description></item>
/// </list>
/// </remarks>
/// <param name="SolutionPath">
/// Absolute path to the loaded <c>.sln</c> / <c>.slnx</c>, or <see langword="null"/>
/// when the workspace was opened in single-project fallback mode via
/// <c>BLAZEDEX_PROJECT</c>.
/// </param>
/// <param name="ProjectSnapshots">
/// Layer 1 map keyed on the absolute, case-normalized <c>.csproj</c> path.
/// </param>
/// <param name="DependencyGraph">
/// Immutable project dependency graph built at workspace load time from
/// <c>Project.ProjectReferences</c>. Step 4 task 04 uses
/// <see cref="ProjectDependencyGraph.GetReverseClosure(IEnumerable{string})"/>
/// to log the rebuild scope on drift. Drift currently still triggers a full
/// solution rebuild per the locked Step 4 decision, but the graph is built
/// eagerly so task 07 (<c>project_dep</c> SQLite table) and a future partial
/// rebuild path can consume it without reshaping the snapshot.
/// </param>
public sealed record IndexSnapshot(
    string? SolutionPath,
    ImmutableDictionary<string, ProjectSnapshot> ProjectSnapshots,
    ProjectDependencyGraph DependencyGraph,
    int ProjectCount,
    DateTime BuiltAtUtc,
    TimeSpan BuildDuration,
    ImmutableArray<ComponentUsageRow> ComponentUsages,
    ImmutableArray<RazorComponentRow> RazorComponents,
    ImmutableArray<RazorPageRow> RazorPages,
    ImmutableArray<HandlerBindingRow> HandlerBindings,
    ImmutableArray<ComponentApiRow> ComponentApis,
    ImmutableArray<string> LoadErrors,
    ImmutableArray<string> ParseErrors)
{
    /// <summary>
    /// Layer 2 union array of every <see cref="ComponentFragmentRow"/>
    /// contributed by a <see cref="ProjectSnapshot.RenderFragmentDefs"/>
    /// bucket (A1 walker output). Init-only so cold-build and warm-load
    /// paths can populate it without extending the positional constructor.
    /// Defaults to an empty array for callers that have not yet wired it.
    /// </summary>
    public ImmutableArray<ComponentFragmentRow> RenderFragmentDefs { get; init; } = ImmutableArray<ComponentFragmentRow>.Empty;

    /// <summary>
    /// Layer 2 union array of every <see cref="RenderFragmentUsageRow"/>
    /// contributed by a <see cref="ProjectSnapshot.RenderFragmentUsages"/>
    /// bucket (A2 walker output). Init-only for the same reason as
    /// <see cref="RenderFragmentDefs"/>.
    /// </summary>
    public ImmutableArray<RenderFragmentUsageRow> RenderFragmentUsages { get; init; } = ImmutableArray<RenderFragmentUsageRow>.Empty;

    /// <summary>
    /// Layer 2 union array of every <see cref="CascadingValueProviderRow"/>
    /// contributed by a <see cref="ProjectSnapshot.CascadingProviders"/>
    /// bucket (A4 walker output). Init-only so cold-build and warm-load
    /// paths populate it without extending the positional constructor.
    /// </summary>
    public ImmutableArray<CascadingValueProviderRow> CascadingProviders { get; init; } = ImmutableArray<CascadingValueProviderRow>.Empty;

    /// <summary>
    /// Layer 2 union array of every <see cref="CascadingValueConsumerRow"/>
    /// contributed by a <see cref="ProjectSnapshot.CascadingConsumers"/>
    /// bucket (B1 branch of <c>CollectPropertyMember</c>). Init-only for
    /// the same reason as <see cref="CascadingProviders"/>.
    /// </summary>
    public ImmutableArray<CascadingValueConsumerRow> CascadingConsumers { get; init; } = ImmutableArray<CascadingValueConsumerRow>.Empty;

    /// <summary>
    /// Layer 2 union array of every <see cref="ComponentAttributeBindingRow"/>
    /// contributed by a <see cref="ProjectSnapshot.AttributeBindings"/>
    /// bucket (C3/C4/C8 walker output). Init-only so cold-build and
    /// warm-load paths populate it without extending the positional
    /// constructor.
    /// </summary>
    public ImmutableArray<ComponentAttributeBindingRow> AttributeBindings { get; init; } = ImmutableArray<ComponentAttributeBindingRow>.Empty;

    /// <summary>
    /// Layer 2 union array of every <see cref="RenderModeRow"/> contributed
    /// by a <see cref="ProjectSnapshot.RenderModes"/> bucket (C9 walker
    /// output). Init-only so cold-build and warm-load paths populate it
    /// without extending the positional constructor.
    /// </summary>
    public ImmutableArray<RenderModeRow> RenderModes { get; init; } = ImmutableArray<RenderModeRow>.Empty;

    /// <summary>
    /// Layer 2 union array of every <see cref="NavLinkUsageRow"/> contributed
    /// by a <see cref="ProjectSnapshot.NavLinkUsages"/> bucket (C10 walker
    /// output). Init-only so cold-build and warm-load paths populate it
    /// without extending the positional constructor.
    /// </summary>
    public ImmutableArray<NavLinkUsageRow> NavLinkUsages { get; init; } = ImmutableArray<NavLinkUsageRow>.Empty;

    /// <summary>
    /// Layer 2 union array of every <see cref="NavigateToCallRow"/> contributed
    /// by a <see cref="ProjectSnapshot.NavigateToCalls"/> bucket (C10 walker
    /// output). Init-only so cold-build and warm-load paths populate it
    /// without extending the positional constructor.
    /// </summary>
    public ImmutableArray<NavigateToCallRow> NavigateToCalls { get; init; } = ImmutableArray<NavigateToCallRow>.Empty;

    /// <summary>
    /// Layer 2 union array of every <see cref="AnchorHrefRow"/> contributed
    /// by a <see cref="ProjectSnapshot.AnchorHrefs"/> bucket (C10 walker
    /// output). Init-only so cold-build and warm-load paths populate it
    /// without extending the positional constructor.
    /// </summary>
    public ImmutableArray<AnchorHrefRow> AnchorHrefs { get; init; } = ImmutableArray<AnchorHrefRow>.Empty;

    /// <summary>
    /// Whether the most recent rebuild was a partial rebuild (subset of
    /// projects) rather than a full cold build. Defaults to <see langword="false"/>
    /// so cold-build and warm-load paths surface <c>false</c> without
    /// explicit assignment.
    /// </summary>
    public bool LastRebuildWasPartial { get; init; }

    /// <summary>
    /// Number of projects that were actually rebuilt (walked) in the most
    /// recent build. For a full build this equals <see cref="ProjectCount"/>;
    /// for a partial rebuild it equals only the subset that was re-walked.
    /// Defaults to <c>0</c> so warm-load paths surface zero without explicit
    /// assignment.
    /// </summary>
    public int LastRebuildProjectCount { get; init; }

    public int UsageCount => ComponentUsages.Length;

    /// <summary>
    /// Sum of every per-project fingerprint entry count. Surfaces through
    /// <c>get_index_status.fingerprintSize</c>.
    /// </summary>
    public int FingerprintSize
    {
        get
        {
            var total = 0;
            foreach (var snapshot in ProjectSnapshots.Values)
            {
                total += snapshot.Fingerprint.Count;
            }

            return total;
        }
    }
}
