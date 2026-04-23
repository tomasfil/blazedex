using System.Collections.Immutable;
using BlazeDex.Mcp.Freshness;
using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Services;
using BlazeDex.Mcp.Tests.Helpers;
using FluentAssertions;
using Xunit;

namespace BlazeDex.Mcp.Tests.Services;

public sealed class FoldWarmSnapshotsTests
{
    [Fact]
    public void FoldSnapshots_EmptyList_ReturnsZeroProjectCount()
    {
        var result = IndexService.FoldSnapshots(Array.Empty<ProjectSnapshot>(), null);

        result.ProjectCount.Should().Be(0);
        result.SolutionPath.Should().BeNull();
        result.DependencyGraph.Should().Be(ProjectDependencyGraph.Empty);
        result.ComponentUsages.Should().BeEmpty();
        result.RazorComponents.Should().BeEmpty();
        result.RazorPages.Should().BeEmpty();
        result.HandlerBindings.Should().BeEmpty();
        result.ComponentApis.Should().BeEmpty();
        result.RenderFragmentDefs.Should().BeEmpty();
        result.RenderFragmentUsages.Should().BeEmpty();
        result.CascadingProviders.Should().BeEmpty();
        result.CascadingConsumers.Should().BeEmpty();
        result.AttributeBindings.Should().BeEmpty();
        result.RenderModes.Should().BeEmpty();
        result.NavLinkUsages.Should().BeEmpty();
        result.NavigateToCalls.Should().BeEmpty();
        result.AnchorHrefs.Should().BeEmpty();
    }

    [Fact]
    public void FoldSnapshots_OneProject_PreservesRenderModesAndNavLinks()
    {
        var project = SnapshotFactory.EmptyProject("A.csproj") with
        {
            RenderModes = ImmutableArray.Create(
                new RenderModeRow("App.A", "InteractiveServer", null, 0, 0, true, null),
                new RenderModeRow("App.B", "InteractiveWebAssembly", null, 0, 0, true, null)),
            NavLinkUsages = ImmutableArray.Create(
                new NavLinkUsageRow("/home", "App.Nav", "Nav.razor", 5, true, null, null)),
        };

        var result = IndexService.FoldSnapshots([project], null);

        result.RenderModes.Should().HaveCount(2);
        result.NavLinkUsages.Should().ContainSingle();
    }

    [Fact]
    public void FoldSnapshots_TwoProjects_UnionsComponentUsages()
    {
        var projectA = SnapshotFactory.EmptyProject("A.csproj") with
        {
            ComponentUsages = ImmutableArray.Create(
                new ComponentUsageRow("Foo", "App.Foo", "A.razor", 1, 1, true, null)),
        };
        var projectB = SnapshotFactory.EmptyProject("B.csproj") with
        {
            ComponentUsages = ImmutableArray.Create(
                new ComponentUsageRow("Bar", "App.Bar", "B.razor", 2, 1, true, null)),
        };

        var result = IndexService.FoldSnapshots([projectA, projectB], null);

        result.ComponentUsages.Should().HaveCount(2);
        result.ProjectCount.Should().Be(2);
    }

    [Fact]
    public void FoldSnapshots_TwoProjects_AllFourteenArraysHaveEntries()
    {
        var projectA = MakeProjectWithOneRowPerArray("A.csproj", "App.Alpha");
        var projectB = MakeProjectWithOneRowPerArray("B.csproj", "App.Bravo");

        var result = IndexService.FoldSnapshots([projectA, projectB], "test.sln");

        result.ComponentUsages.Length.Should().BeGreaterThanOrEqualTo(1);
        result.RazorComponents.Length.Should().BeGreaterThanOrEqualTo(1);
        result.RazorPages.Length.Should().BeGreaterThanOrEqualTo(1);
        result.HandlerBindings.Length.Should().BeGreaterThanOrEqualTo(1);
        result.ComponentApis.Length.Should().BeGreaterThanOrEqualTo(1);
        result.RenderFragmentDefs.Length.Should().BeGreaterThanOrEqualTo(1);
        result.RenderFragmentUsages.Length.Should().BeGreaterThanOrEqualTo(1);
        result.CascadingProviders.Length.Should().BeGreaterThanOrEqualTo(1);
        result.CascadingConsumers.Length.Should().BeGreaterThanOrEqualTo(1);
        result.AttributeBindings.Length.Should().BeGreaterThanOrEqualTo(1);
        result.RenderModes.Length.Should().BeGreaterThanOrEqualTo(1);
        result.NavLinkUsages.Length.Should().BeGreaterThanOrEqualTo(1);
        result.NavigateToCalls.Length.Should().BeGreaterThanOrEqualTo(1);
        result.AnchorHrefs.Length.Should().BeGreaterThanOrEqualTo(1);
        result.SolutionPath.Should().Be("test.sln");
    }

    [Fact]
    public void FoldSnapshots_IdenticalRenderModes_DeduplicatedToOne()
    {
        var sharedRow = new RenderModeRow("App.Shared", "InteractiveServer", null, 0, 0, true, null);

        var projectA = SnapshotFactory.EmptyProject("A.csproj") with
        {
            RenderModes = ImmutableArray.Create(sharedRow),
        };
        var projectB = SnapshotFactory.EmptyProject("B.csproj") with
        {
            RenderModes = ImmutableArray.Create(sharedRow),
        };

        var result = IndexService.FoldSnapshots([projectA, projectB], null);

        result.RenderModes.Should().ContainSingle();
    }

    private static ProjectSnapshot MakeProjectWithOneRowPerArray(string path, string fqnPrefix)
    {
        var shortName = fqnPrefix.Split('.')[^1];
        return SnapshotFactory.EmptyProject(path) with
        {
            ComponentUsages = ImmutableArray.Create(
                new ComponentUsageRow(shortName, fqnPrefix + ".Comp", path, 1, 1, true, null)),
            RazorComponents = ImmutableArray.Create(
                new RazorComponentRow(path, shortName, fqnPrefix + ".Comp", false, true, null, null, null, "public")),
            RazorPages = ImmutableArray.Create(
                new RazorPageRow(path, shortName, fqnPrefix + ".Page", "/" + shortName.ToLowerInvariant(), 1, true, null)),
            HandlerBindings = ImmutableArray.Create(
                new HandlerBindingRow(path, 1, 1, "OnClick", fqnPrefix + ".OnClick", shortName, true, null)),
            ComponentApis = ImmutableArray.Create(
                new ComponentApiRow(
                    shortName, fqnPrefix + ".Comp", path,
                    ImmutableArray<ComponentApiRow.ComponentParameterRow>.Empty,
                    ImmutableArray<ComponentApiRow.ComponentEventRow>.Empty,
                    ImmutableArray<ComponentApiRow.ComponentInjectRow>.Empty,
                    true, null, null, null,
                    ImmutableArray<ComponentApiRow.ComponentCascadingParameterRow>.Empty,
                    ImmutableArray<ComponentApiRow.ComponentMethodRow>.Empty,
                    ImmutableArray<ComponentApiRow.ComponentMethodRow>.Empty,
                    ImmutableArray<ComponentApiRow.ComponentFieldRow>.Empty,
                    ImmutableArray<ClassAttributeRow>.Empty,
                    ImmutableArray<GenericConstraintRow>.Empty,
                    null,
                    ImmutableArray<ComponentFragmentRow>.Empty)),
            RenderFragmentDefs = ImmutableArray.Create(
                new ComponentFragmentRow("ChildContent", fqnPrefix + ".Comp", true, null, path, true, null)),
            RenderFragmentUsages = ImmutableArray.Create(
                new RenderFragmentUsageRow(fqnPrefix + ".Parent", "ChildContent", true, null, "", path, 1, 1, true, null)),
            CascadingProviders = ImmutableArray.Create(
                new CascadingValueProviderRow(fqnPrefix + ".Provider", path, 1, "string", null, false, true, null)),
            CascadingConsumers = ImmutableArray.Create(
                new CascadingValueConsumerRow(fqnPrefix + ".Consumer", "ThemeValue", "string", null, false)),
            AttributeBindings = ImmutableArray.Create(
                new ComponentAttributeBindingRow(fqnPrefix + ".Parent", fqnPrefix + ".Child", "Title", "parameter", "\"hello\"", null, path, 1, 1, true, null)),
            RenderModes = ImmutableArray.Create(
                new RenderModeRow(fqnPrefix + ".Comp", "InteractiveServer", null, 0, 0, true, null)),
            NavLinkUsages = ImmutableArray.Create(
                new NavLinkUsageRow("/" + shortName.ToLowerInvariant(), fqnPrefix + ".Nav", path, 1, true, null, null)),
            NavigateToCalls = ImmutableArray.Create(
                new NavigateToCallRow("/" + shortName.ToLowerInvariant(), fqnPrefix + ".Redirector", path, 1, true, null)),
            AnchorHrefs = ImmutableArray.Create(
                new AnchorHrefRow("/" + shortName.ToLowerInvariant(), fqnPrefix + ".Layout", path, 1)),
        };
    }
}
