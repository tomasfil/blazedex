using System.Collections.Immutable;
using BlazeDex.Mcp.Indexing;
using FluentAssertions;
using Xunit;

namespace BlazeDex.Mcp.Tests.Indexing;

public sealed class DeduplicateRenderModesTests
{
    [Fact]
    public void DeduplicateRenderModes_EmptyBuilder_ReturnsEmpty()
    {
        var builder = ImmutableArray.CreateBuilder<RenderModeRow>();

        var result = ProjectIndexer.DeduplicateRenderModes(builder);

        result.Should().BeEmpty();
    }

    [Fact]
    public void DeduplicateRenderModes_ThreeDistinct_AllKept()
    {
        var builder = ImmutableArray.CreateBuilder<RenderModeRow>();
        builder.Add(new RenderModeRow("App.A", "InteractiveServer", null, 0, 0, true, null));
        builder.Add(new RenderModeRow("App.B", "InteractiveWebAssembly", null, 0, 0, true, null));
        builder.Add(new RenderModeRow("App.C", "InteractiveAuto", null, 0, 0, true, null));

        var result = ProjectIndexer.DeduplicateRenderModes(builder);

        result.Should().HaveCount(3);
    }

    [Fact]
    public void DeduplicateRenderModes_TwoIdentical_OneKept()
    {
        var builder = ImmutableArray.CreateBuilder<RenderModeRow>();
        builder.Add(new RenderModeRow("App.A", "InteractiveServer", null, 0, 0, true, null));
        builder.Add(new RenderModeRow("App.A", "InteractiveServer", null, 0, 0, true, null));

        var result = ProjectIndexer.DeduplicateRenderModes(builder);

        result.Should().ContainSingle();
    }

    [Fact]
    public void DeduplicateRenderModes_SameFqnModeDifferentUsageLine_BothKept()
    {
        var builder = ImmutableArray.CreateBuilder<RenderModeRow>();
        builder.Add(new RenderModeRow("App.A", "InteractiveServer", "Parent.razor", 10, 5, true, null));
        builder.Add(new RenderModeRow("App.A", "InteractiveServer", "Parent.razor", 20, 5, true, null));

        var result = ProjectIndexer.DeduplicateRenderModes(builder);

        result.Should().HaveCount(2);
    }

    [Fact]
    public void DeduplicateRenderModes_MixedDuplicatesAndDistinct_CorrectCount()
    {
        var builder = ImmutableArray.CreateBuilder<RenderModeRow>();
        builder.Add(new RenderModeRow("App.A", "InteractiveServer", null, 0, 0, true, null));
        builder.Add(new RenderModeRow("App.A", "InteractiveServer", null, 0, 0, true, null));
        builder.Add(new RenderModeRow("App.B", "InteractiveWebAssembly", null, 0, 0, true, null));
        builder.Add(new RenderModeRow("App.C", "InteractiveAuto", "Parent.razor", 5, 1, true, null));
        builder.Add(new RenderModeRow("App.C", "InteractiveAuto", "Parent.razor", 5, 1, true, null));

        var result = ProjectIndexer.DeduplicateRenderModes(builder);

        result.Should().HaveCount(3);
    }
}
