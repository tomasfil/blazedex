using System.Collections.Immutable;
using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Tests.Helpers;
using BlazeDex.Mcp.Tools;
using FluentAssertions;
using Xunit;

namespace BlazeDex.Mcp.Tests.Tools;

public sealed class EditToolsValidationTests
{
    private static ComponentApiRow MakeApi(string fqn) =>
        new(
            ComponentName: fqn.Split('.')[^1],
            ComponentFullName: fqn,
            File: fqn.Split('.')[^1] + ".razor",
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
            ClassAttributes: ImmutableArray<ClassAttributeRow>.Empty,
            GenericConstraints: ImmutableArray<GenericConstraintRow>.Empty,
            DocComment: null,
            Fragments: ImmutableArray<ComponentFragmentRow>.Empty);

    [Theory]
    [InlineData("int", true)]
    [InlineData("string", true)]
    [InlineData("bool", true)]
    [InlineData("System.DateTime", true)]
    [InlineData("RenderFragment", true)]
    [InlineData("EventCallback", true)]
    [InlineData("EventCallback<bool>", true)]
    [InlineData("MyApp.Models.Foo", false)]
    [InlineData("SomeUnknownType", false)]
    public void IsKnownResolvableType_VariousTypes_ReturnsExpected(string paramType, bool expected)
    {
        var component = MakeApi("App.TestComponent");

        var result = EditTools.IsKnownResolvableType(paramType, component);

        result.Should().Be(expected);
    }

    [Fact]
    public void IsKnownResolvableType_NullableInt_ReturnsTrue()
    {
        var component = MakeApi("App.TestComponent");

        var result = EditTools.IsKnownResolvableType("int?", component);

        result.Should().BeTrue();
    }

    [Fact]
    public void ResolveComponent_EmptySnapshot_ReturnsNull()
    {
        var snapshot = SnapshotFactory.EmptySnapshot();

        var result = EditTools.ResolveComponent(snapshot, "SomeComponent");

        result.Should().BeNull();
    }

    [Fact]
    public void ResolveComponent_ByShortName_ReturnsRow()
    {
        var api = MakeApi("App.Components.MyWidget");
        var snapshot = SnapshotFactory.EmptySnapshot() with
        {
            ComponentApis = ImmutableArray.Create(api),
        };

        var result = EditTools.ResolveComponent(snapshot, "MyWidget");

        result.Should().NotBeNull();
        result!.ComponentFullName.Should().Be("App.Components.MyWidget"); // WHY: guarded by NotBeNull assertion above
    }

    [Fact]
    public void ResolveComponent_BySuffix_ReturnsRow()
    {
        var api = MakeApi("App.Components.MyWidget");
        var snapshot = SnapshotFactory.EmptySnapshot() with
        {
            ComponentApis = ImmutableArray.Create(api),
        };

        var result = EditTools.ResolveComponent(snapshot, "Components.MyWidget");

        result.Should().NotBeNull();
        result!.ComponentFullName.Should().Be("App.Components.MyWidget"); // WHY: guarded by NotBeNull assertion above
    }

    [Fact]
    public void ResolveComponent_ExactShortNamePreferredOverSuffix()
    {
        var exact = MakeApi("App.MyWidget") with { ComponentName = "MyWidget" };
        var suffix = MakeApi("App.Components.MyWidget") with { ComponentName = "SomeOther" };
        var snapshot = SnapshotFactory.EmptySnapshot() with
        {
            ComponentApis = ImmutableArray.Create(exact, suffix),
        };

        var result = EditTools.ResolveComponent(snapshot, "MyWidget");

        result.Should().NotBeNull();
        result!.ComponentFullName.Should().Be("App.MyWidget"); // WHY: guarded by NotBeNull assertion above
    }
}
