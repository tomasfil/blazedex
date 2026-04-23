using System.Collections.Immutable;
using BlazeDex.Mcp.Freshness;

namespace BlazeDex.Mcp.Indexing;

/// <summary>
/// Layer 1 per-project slice of the in-memory index. Holds POCO rows
/// contributed by a single loaded project plus the stat fingerprint of
/// that project's directory. Never references Roslyn types (<c>ISymbol</c>,
/// <c>SyntaxNode</c>, <c>SyntaxTree</c>, <c>Compilation</c>) so it can
/// safely outlive the <c>MSBuildWorkspace</c> that produced it.
/// </summary>
/// <remarks>
/// Per-project partitioning is the precondition for both
/// per-project invalidation (task 04) and the Tier 2 SQLite persistence
/// layer (task 07). The solution-wide <see cref="IndexSnapshot"/> folds
/// every <see cref="ProjectSnapshot"/> into its Layer 2 union arrays.
/// </remarks>
/// <param name="ProjectPath">
/// Absolute, case-normalized path to the <c>.csproj</c>. Used as the
/// stable identity key inside <see cref="IndexSnapshot.ProjectSnapshots"/>
/// (matches the key SQLite Tier 2 will persist under).
/// </param>
/// <param name="ProjectDirectory">
/// Absolute path to the directory containing the <c>.csproj</c>. The
/// fingerprint is scoped to this directory.
/// </param>
/// <param name="Fingerprint">
/// Per-project stat fingerprint covering only this project's directory.
/// Freshness validation iterates these fingerprints independently so a
/// single-project edit never invalidates sibling projects.
/// </param>
public sealed record ProjectSnapshot(
    string ProjectPath,
    string ProjectDirectory,
    Fingerprint Fingerprint,
    ImmutableArray<ComponentUsageRow> ComponentUsages,
    ImmutableArray<RazorComponentRow> RazorComponents,
    ImmutableArray<RazorPageRow> RazorPages,
    ImmutableArray<HandlerBindingRow> HandlerBindings,
    ImmutableArray<ComponentApiRow> ComponentApis,
    ImmutableArray<ComponentFragmentRow> RenderFragmentDefs,
    ImmutableArray<RenderFragmentUsageRow> RenderFragmentUsages,
    ImmutableArray<CascadingValueProviderRow> CascadingProviders,
    ImmutableArray<CascadingValueConsumerRow> CascadingConsumers,
    ImmutableArray<ComponentAttributeBindingRow> AttributeBindings,
    ImmutableArray<RenderModeRow> RenderModes,
    ImmutableArray<NavLinkUsageRow> NavLinkUsages,
    ImmutableArray<NavigateToCallRow> NavigateToCalls,
    ImmutableArray<AnchorHrefRow> AnchorHrefs,
    ImmutableArray<string> LoadErrors,
    ImmutableArray<string> ParseErrors);
