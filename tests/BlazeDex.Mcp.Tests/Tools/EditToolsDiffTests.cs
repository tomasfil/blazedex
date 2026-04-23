using BlazeDex.Mcp.Tools;
using FluentAssertions;
using Xunit;

namespace BlazeDex.Mcp.Tests.Tools;

public sealed class EditToolsDiffTests
{
    [Fact]
    public void BuildUnifiedDiff_IdenticalFiles_NoHunks()
    {
        var text = "line1\nline2\nline3\n";

        var result = EditTools.BuildUnifiedDiff("test.cs", text, text);

        result.Should().Contain("--- a/test.cs");
        result.Should().Contain("+++ b/test.cs");
        result.Should().NotContain("@@");
    }

    [Fact]
    public void BuildUnifiedDiff_CompletelyDifferent_ContainsHunks()
    {
        var original = "aaa\nbbb\n";
        var modified = "xxx\nyyy\n";

        var result = EditTools.BuildUnifiedDiff("test.cs", original, modified);

        result.Should().Contain("@@");
        result.Should().Contain("-aaa");
        result.Should().Contain("+xxx");
    }

    [Fact]
    public void BuildUnifiedDiff_SingleLineChange_VerifyHunkHeader()
    {
        var original = "line1\nline2\nline3\n";
        var modified = "line1\nchanged\nline3\n";

        var result = EditTools.BuildUnifiedDiff("test.cs", original, modified);

        result.Should().Contain("@@");
        result.Should().Contain("-line2");
        result.Should().Contain("+changed");
    }

    [Fact]
    public void BuildUnifiedDiff_AdditionsOnly_ContainsAddedLines()
    {
        var original = "line1\n";
        var modified = "line1\nnew_line\n";

        var result = EditTools.BuildUnifiedDiff("test.cs", original, modified);

        result.Should().Contain("+new_line");
    }

    [Fact]
    public void BuildUnifiedDiff_DeletionsOnly_ContainsRemovedLines()
    {
        var original = "line1\nline2\n";
        var modified = "line1\n";

        var result = EditTools.BuildUnifiedDiff("test.cs", original, modified);

        result.Should().Contain("-line2");
    }

    [Fact]
    public void BuildUnifiedDiff_EmptyOriginal_AllAdditions()
    {
        var original = "";
        var modified = "line1\nline2\n";

        var result = EditTools.BuildUnifiedDiff("test.cs", original, modified);

        result.Should().Contain("+line1");
        result.Should().Contain("+line2");
    }

    [Fact]
    public void BuildUnifiedDiff_EmptyModified_AllDeletions()
    {
        var original = "line1\nline2\n";
        var modified = "";

        var result = EditTools.BuildUnifiedDiff("test.cs", original, modified);

        result.Should().Contain("-line1");
        result.Should().Contain("-line2");
    }

    [Fact]
    public void ComputeLcs_KnownInput_ReturnsExpectedLength()
    {
        var a = new[] { "a", "b", "c" };
        var b = new[] { "b", "c", "d" };

        var table = EditTools.ComputeLcs(a, b);

        table[3, 3].Should().Be(2);
    }

    [Fact]
    public void ComputeLcs_IdenticalArrays_LcsEqualsLength()
    {
        var a = new[] { "x", "y", "z" };

        var table = EditTools.ComputeLcs(a, a);

        table[3, 3].Should().Be(3);
    }

    [Fact]
    public void ComputeLcs_NoCommon_LcsIsZero()
    {
        var a = new[] { "a", "b" };
        var b = new[] { "c", "d" };

        var table = EditTools.ComputeLcs(a, b);

        table[2, 2].Should().Be(0);
    }

    [Fact]
    public void BuildHunks_NoChanges_ReturnsEmptyList()
    {
        var lines = new[] { "a", "b", "c" };
        var lcs = EditTools.ComputeLcs(lines, lines);

        var hunks = EditTools.BuildHunks(lines, lines, lcs);

        hunks.Should().BeEmpty();
    }

    [Fact]
    public void BuildHunks_WithChanges_HunkPositionsCorrect()
    {
        var orig = new[] { "a", "b", "c" };
        var mod = new[] { "a", "x", "c" };
        var lcs = EditTools.ComputeLcs(orig, mod);

        var hunks = EditTools.BuildHunks(orig, mod, lcs);

        hunks.Should().NotBeEmpty();
        var hunk = hunks[0];
        hunk.OrigStart.Should().BeGreaterThanOrEqualTo(0);
        hunk.ModStart.Should().BeGreaterThanOrEqualTo(0);
    }
}
