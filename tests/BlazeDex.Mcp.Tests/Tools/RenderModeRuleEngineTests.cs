using System.Collections.Immutable;
using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Tests.Helpers;
using BlazeDex.Mcp.Tools;
using FluentAssertions;
using Xunit;

namespace BlazeDex.Mcp.Tests.Tools;

public sealed class RenderModeRuleEngineTests
{
    private static ComponentApiRow MakeApi(
        string fqn,
        string file,
        ImmutableArray<ClassAttributeRow>? classAttributes = null) =>
        new(
            ComponentName: fqn.Split('.')[^1],
            ComponentFullName: fqn,
            File: file,
            Parameters: ImmutableArray<ComponentApiRow.ComponentParameterRow>.Empty,
            Events: ImmutableArray<ComponentApiRow.ComponentEventRow>.Empty,
            Injects: ImmutableArray<ComponentApiRow.ComponentInjectRow>.Empty,
            Resolved: true,
            Reason: null,
            CodeBehindFile: null,
            StylesheetFile: null,
            CascadingParameters: ImmutableArray<ComponentApiRow.ComponentCascadingParameterRow>.Empty,
            Methods: ImmutableArray<ComponentApiRow.ComponentMethodRow>.Empty,
            LifecycleOverrides: ImmutableArray<ComponentApiRow.ComponentMethodRow>.Empty,
            Fields: ImmutableArray<ComponentApiRow.ComponentFieldRow>.Empty,
            ClassAttributes: classAttributes ?? ImmutableArray<ClassAttributeRow>.Empty,
            GenericConstraints: ImmutableArray<GenericConstraintRow>.Empty,
            DocComment: null,
            Fragments: ImmutableArray<ComponentFragmentRow>.Empty);

    [Fact]
    public void Evaluate_EmptySnapshot_ReturnsNoConflicts()
    {
        var snapshot = SnapshotFactory.EmptySnapshot();

        var result = WedgeTools.RenderModeRuleEngine.Evaluate(snapshot);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_CrossMode_ServerVsWebAssembly_ReturnsError()
    {
        var parentApi = MakeApi("App.Parent", "Parent.razor");
        var childApi = MakeApi("App.Child", "Child.razor");

        var renderModes = new RenderModeRow[]
        {
            new("App.Parent", "InteractiveServer", null, 0, 0, true, null),
            new("App.Child", "InteractiveWebAssembly", null, 0, 0, true, null),
        };
        var usages = new ComponentUsageRow[]
        {
            new("Child", "App.Child", "Parent.razor", 10, 5, true, null),
        };

        var snapshot = SnapshotFactory.SnapshotWithRenderModes(
            renderModes,
            componentApis: [parentApi, childApi],
            componentUsages: usages);

        var result = WedgeTools.RenderModeRuleEngine.Evaluate(snapshot);

        result.Should().ContainSingle();
        var conflict = result[0];
        conflict.ConflictType.Should().Be("CrossMode");
        conflict.ParentFqn.Should().Be("App.Parent");
        conflict.ChildFqn.Should().Be("App.Child");
        conflict.ParentMode.Should().Be("InteractiveServer");
        conflict.ChildMode.Should().Be("InteractiveWebAssembly");
        conflict.Severity.Should().Be("error");
    }

    [Fact]
    public void Evaluate_SameMode_NoConflict()
    {
        var parentApi = MakeApi("App.Parent", "Parent.razor");
        var childApi = MakeApi("App.Child", "Child.razor");

        var renderModes = new RenderModeRow[]
        {
            new("App.Parent", "InteractiveServer", null, 0, 0, true, null),
            new("App.Child", "InteractiveServer", null, 0, 0, true, null),
        };
        var usages = new ComponentUsageRow[]
        {
            new("Child", "App.Child", "Parent.razor", 10, 5, true, null),
        };

        var snapshot = SnapshotFactory.SnapshotWithRenderModes(
            renderModes,
            componentApis: [parentApi, childApi],
            componentUsages: usages);

        var result = WedgeTools.RenderModeRuleEngine.Evaluate(snapshot);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_AutoChildUnderServer_NoCrossModeConflict()
    {
        var parentApi = MakeApi("App.Parent", "Parent.razor");
        var childApi = MakeApi("App.Child", "Child.razor");

        var renderModes = new RenderModeRow[]
        {
            new("App.Parent", "InteractiveServer", null, 0, 0, true, null),
            new("App.Child", "InteractiveAuto", null, 0, 0, true, null),
        };
        var usages = new ComponentUsageRow[]
        {
            new("Child", "App.Child", "Parent.razor", 10, 5, true, null),
        };

        var snapshot = SnapshotFactory.SnapshotWithRenderModes(
            renderModes,
            componentApis: [parentApi, childApi],
            componentUsages: usages);

        var result = WedgeTools.RenderModeRuleEngine.Evaluate(snapshot);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_InteractiveUnderSsr_ReturnsWarning()
    {
        var parentApi = MakeApi("App.Parent", "Parent.razor");
        var childApi = MakeApi("App.Child", "Child.razor");

        var renderModes = new RenderModeRow[]
        {
            new("App.Child", "InteractiveServer", null, 0, 0, true, null),
        };
        var usages = new ComponentUsageRow[]
        {
            new("Child", "App.Child", "Parent.razor", 10, 5, true, null),
        };

        var snapshot = SnapshotFactory.SnapshotWithRenderModes(
            renderModes,
            componentApis: [parentApi, childApi],
            componentUsages: usages);

        var result = WedgeTools.RenderModeRuleEngine.Evaluate(snapshot);

        result.Should().ContainSingle();
        var conflict = result[0];
        conflict.ConflictType.Should().Be("InteractiveUnderSsr");
        conflict.ParentFqn.Should().Be("App.Parent");
        conflict.ChildFqn.Should().Be("App.Child");
        conflict.ParentMode.Should().BeNull();
        conflict.ChildMode.Should().Be("InteractiveServer");
        conflict.Severity.Should().Be("warning");
    }

    [Fact]
    public void Evaluate_StreamRenderingBoundary_SuppressesRule2()
    {
        var streamingAttr = new ClassAttributeRow("StreamRendering", null);
        var parentApi = MakeApi("App.Parent", "Parent.razor",
            classAttributes: ImmutableArray.Create(streamingAttr));
        var childApi = MakeApi("App.Child", "Child.razor");

        var renderModes = new RenderModeRow[]
        {
            new("App.Child", "InteractiveServer", null, 0, 0, true, null),
        };
        var usages = new ComponentUsageRow[]
        {
            new("Child", "App.Child", "Parent.razor", 10, 5, true, null),
        };

        var snapshot = SnapshotFactory.SnapshotWithRenderModes(
            renderModes,
            componentApis: [parentApi, childApi],
            componentUsages: usages);

        var result = WedgeTools.RenderModeRuleEngine.Evaluate(snapshot);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_NonComponentOverride_ReturnsError()
    {
        var parentApi = MakeApi("App.Parent", "Parent.razor");

        var renderModes = new RenderModeRow[]
        {
            new("App.UnknownType", "InteractiveServer", "Parent.razor", 5, 10, true, null),
        };

        var snapshot = SnapshotFactory.SnapshotWithRenderModes(
            renderModes,
            componentApis: [parentApi]);

        var result = WedgeTools.RenderModeRuleEngine.Evaluate(snapshot);

        result.Should().ContainSingle();
        var conflict = result[0];
        conflict.ConflictType.Should().Be("NonComponentOverride");
        conflict.ChildFqn.Should().Be("App.UnknownType");
        conflict.Severity.Should().Be("error");
    }

    [Fact]
    public void Evaluate_KnownComponentOverride_NoRule3Conflict()
    {
        var parentApi = MakeApi("App.Parent", "Parent.razor");
        var childApi = MakeApi("App.Child", "Child.razor");

        var renderModes = new RenderModeRow[]
        {
            new("App.Child", "InteractiveServer", "Parent.razor", 5, 10, true, null),
        };

        var snapshot = SnapshotFactory.SnapshotWithRenderModes(
            renderModes,
            componentApis: [parentApi, childApi]);

        var result = WedgeTools.RenderModeRuleEngine.Evaluate(snapshot);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_MultipleConflicts_SortedDeterministically()
    {
        var parentApi = MakeApi("App.Alpha", "Alpha.razor");
        var childBApi = MakeApi("App.Bravo", "Bravo.razor");
        var childCApi = MakeApi("App.Charlie", "Charlie.razor");

        var renderModes = new RenderModeRow[]
        {
            new("App.Alpha", "InteractiveServer", null, 0, 0, true, null),
            new("App.Bravo", "InteractiveWebAssembly", null, 0, 0, true, null),
            new("App.Charlie", "InteractiveWebAssembly", null, 0, 0, true, null),
        };
        var usages = new ComponentUsageRow[]
        {
            new("Charlie", "App.Charlie", "Alpha.razor", 20, 1, true, null),
            new("Bravo", "App.Bravo", "Alpha.razor", 10, 1, true, null),
        };

        var snapshot = SnapshotFactory.SnapshotWithRenderModes(
            renderModes,
            componentApis: [parentApi, childBApi, childCApi],
            componentUsages: usages);

        var result = WedgeTools.RenderModeRuleEngine.Evaluate(snapshot);

        result.Should().HaveCount(2);
        result[0].ChildFqn.Should().Be("App.Bravo");
        result[1].ChildFqn.Should().Be("App.Charlie");
    }
}
