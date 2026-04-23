using System.Collections.Immutable;
using BlazeDex.Mcp.Freshness;
using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Services;

namespace BlazeDex.Mcp.Tests.Helpers;

internal static class SnapshotFactory
{
    internal static IndexSnapshot EmptySnapshot() =>
        new(
            SolutionPath: null,
            ProjectSnapshots: ImmutableDictionary<string, ProjectSnapshot>.Empty,
            DependencyGraph: ProjectDependencyGraph.Empty,
            ProjectCount: 0,
            BuiltAtUtc: DateTime.UtcNow,
            BuildDuration: TimeSpan.Zero,
            ComponentUsages: ImmutableArray<ComponentUsageRow>.Empty,
            RazorComponents: ImmutableArray<RazorComponentRow>.Empty,
            RazorPages: ImmutableArray<RazorPageRow>.Empty,
            HandlerBindings: ImmutableArray<HandlerBindingRow>.Empty,
            ComponentApis: ImmutableArray<ComponentApiRow>.Empty,
            LoadErrors: ImmutableArray<string>.Empty,
            ParseErrors: ImmutableArray<string>.Empty);

    internal static ProjectSnapshot EmptyProject(string path = "test.csproj") =>
        new(
            ProjectPath: path,
            ProjectDirectory: System.IO.Path.GetDirectoryName(path) ?? ".",
            Fingerprint: Fingerprint.Empty,
            ComponentUsages: ImmutableArray<ComponentUsageRow>.Empty,
            RazorComponents: ImmutableArray<RazorComponentRow>.Empty,
            RazorPages: ImmutableArray<RazorPageRow>.Empty,
            HandlerBindings: ImmutableArray<HandlerBindingRow>.Empty,
            ComponentApis: ImmutableArray<ComponentApiRow>.Empty,
            RenderFragmentDefs: ImmutableArray<ComponentFragmentRow>.Empty,
            RenderFragmentUsages: ImmutableArray<RenderFragmentUsageRow>.Empty,
            CascadingProviders: ImmutableArray<CascadingValueProviderRow>.Empty,
            CascadingConsumers: ImmutableArray<CascadingValueConsumerRow>.Empty,
            AttributeBindings: ImmutableArray<ComponentAttributeBindingRow>.Empty,
            RenderModes: ImmutableArray<RenderModeRow>.Empty,
            NavLinkUsages: ImmutableArray<NavLinkUsageRow>.Empty,
            NavigateToCalls: ImmutableArray<NavigateToCallRow>.Empty,
            AnchorHrefs: ImmutableArray<AnchorHrefRow>.Empty,
            LoadErrors: ImmutableArray<string>.Empty,
            ParseErrors: ImmutableArray<string>.Empty);

    internal static IndexSnapshot SnapshotWithRenderModes(
        IEnumerable<RenderModeRow> renderModes,
        ComponentApiRow[]? componentApis = null,
        ComponentUsageRow[]? componentUsages = null,
        RazorComponentRow[]? razorComponents = null)
    {
        var snapshot = EmptySnapshot();
        return snapshot with
        {
            RenderModes = renderModes.ToImmutableArray(),
            ComponentApis = componentApis is not null
                ? ImmutableArray.Create(componentApis)
                : snapshot.ComponentApis,
            ComponentUsages = componentUsages is not null
                ? ImmutableArray.Create(componentUsages)
                : snapshot.ComponentUsages,
            RazorComponents = razorComponents is not null
                ? ImmutableArray.Create(razorComponents)
                : snapshot.RazorComponents,
        };
    }

    internal static IndexSnapshot SnapshotWithPages(
        IEnumerable<RazorPageRow> pages,
        NavLinkUsageRow[]? navLinkUsages = null,
        NavigateToCallRow[]? navigateToCalls = null,
        AnchorHrefRow[]? anchorHrefs = null)
    {
        var snapshot = EmptySnapshot();
        return snapshot with
        {
            RazorPages = pages.ToImmutableArray(),
            NavLinkUsages = navLinkUsages is not null
                ? ImmutableArray.Create(navLinkUsages)
                : snapshot.NavLinkUsages,
            NavigateToCalls = navigateToCalls is not null
                ? ImmutableArray.Create(navigateToCalls)
                : snapshot.NavigateToCalls,
            AnchorHrefs = anchorHrefs is not null
                ? ImmutableArray.Create(anchorHrefs)
                : snapshot.AnchorHrefs,
        };
    }

    internal static IndexSnapshot TwoProjectSnapshot(ProjectSnapshot a, ProjectSnapshot b)
    {
        var dict = ImmutableDictionary.CreateBuilder<string, ProjectSnapshot>(StringComparer.OrdinalIgnoreCase);
        dict[a.ProjectPath] = a;
        dict[b.ProjectPath] = b;

        return new IndexSnapshot(
            SolutionPath: null,
            ProjectSnapshots: dict.ToImmutable(),
            DependencyGraph: ProjectDependencyGraph.Empty,
            ProjectCount: 2,
            BuiltAtUtc: DateTime.UtcNow,
            BuildDuration: TimeSpan.Zero,
            ComponentUsages: a.ComponentUsages.AddRange(b.ComponentUsages),
            RazorComponents: a.RazorComponents.AddRange(b.RazorComponents),
            RazorPages: a.RazorPages.AddRange(b.RazorPages),
            HandlerBindings: a.HandlerBindings.AddRange(b.HandlerBindings),
            ComponentApis: a.ComponentApis.AddRange(b.ComponentApis),
            LoadErrors: ImmutableArray<string>.Empty,
            ParseErrors: ImmutableArray<string>.Empty)
        {
            RenderFragmentDefs = a.RenderFragmentDefs.AddRange(b.RenderFragmentDefs),
            RenderFragmentUsages = a.RenderFragmentUsages.AddRange(b.RenderFragmentUsages),
            CascadingProviders = a.CascadingProviders.AddRange(b.CascadingProviders),
            CascadingConsumers = a.CascadingConsumers.AddRange(b.CascadingConsumers),
            AttributeBindings = a.AttributeBindings.AddRange(b.AttributeBindings),
            RenderModes = a.RenderModes.AddRange(b.RenderModes),
            NavLinkUsages = a.NavLinkUsages.AddRange(b.NavLinkUsages),
            NavigateToCalls = a.NavigateToCalls.AddRange(b.NavigateToCalls),
            AnchorHrefs = a.AnchorHrefs.AddRange(b.AnchorHrefs),
        };
    }
}
