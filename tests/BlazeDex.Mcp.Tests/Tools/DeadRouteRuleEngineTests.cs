using System.Collections.Immutable;
using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Tests.Helpers;
using BlazeDex.Mcp.Tools;
using FluentAssertions;
using Xunit;

namespace BlazeDex.Mcp.Tests.Tools;

public sealed class DeadRouteRuleEngineTests
{
    [Theory]
    [InlineData("/users/{id}", "/users/42", true)]
    [InlineData("/users/{id:int}", "/users/99", true)]
    [InlineData("/files/{**rest}", "/files/a/b/c", true)]
    [InlineData("/about", "/about/team", false)]
    [InlineData("/users/{id}", "/users", false)]
    [InlineData("/", "/", true)]
    [InlineData("/about", "/about", true)]
    public void RouteMatches_VariousPatterns_ReturnsExpected(
        string template, string path, bool expected)
    {
        var templateSegments = WedgeTools.DeadRouteRuleEngine.SegmentizeTemplate(template);
        var pathSegments = WedgeTools.DeadRouteRuleEngine.SegmentizeTemplate(path);

        var result = WedgeTools.DeadRouteRuleEngine.RouteMatches(templateSegments, pathSegments);

        result.Should().Be(expected);
    }

    [Fact]
    public void RouteMatches_OptionalParameter_MatchesAbsentSegment()
    {
        var templateSegments = new[] { "posts", "{slug?}" };
        var pathSegments = new[] { "posts" };

        var result = WedgeTools.DeadRouteRuleEngine.RouteMatches(templateSegments, pathSegments);

        result.Should().BeTrue();
    }

    [Fact]
    public void SegmentizeTemplate_OptionalParamSuffix_StrippedAsQueryStringDelimiter()
    {
        var segments = WedgeTools.DeadRouteRuleEngine.SegmentizeTemplate("/posts/{slug?}");

        segments.Should().HaveCount(2);
        segments[0].Should().Be("posts");
        segments[1].Should().Be("{slug");
    }

    [Theory]
    [InlineData("/", 0)]
    [InlineData("/about", 1)]
    [InlineData("/users/{id}/posts", 3)]
    public void SegmentizeTemplate_VariousTemplates_ReturnsExpectedSegmentCount(
        string template, int expectedCount)
    {
        var segments = WedgeTools.DeadRouteRuleEngine.SegmentizeTemplate(template);

        segments.Should().HaveCount(expectedCount);
    }

    [Fact]
    public void SegmentizeTemplate_About_ReturnsCorrectSegment()
    {
        var segments = WedgeTools.DeadRouteRuleEngine.SegmentizeTemplate("/about");

        segments.Should().ContainSingle()
            .Which.Should().Be("about");
    }

    [Fact]
    public void Evaluate_EmptySnapshot_ReturnsNoDeadRoutes()
    {
        var snapshot = SnapshotFactory.EmptySnapshot();

        var result = WedgeTools.DeadRouteRuleEngine.Evaluate(snapshot);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_LiveNavLink_NotDead()
    {
        var pages = new RazorPageRow[]
        {
            new("Counter.razor", "Counter", "App.Counter", "/counter", 1, true, null),
        };
        var navLinks = new NavLinkUsageRow[]
        {
            new("/counter", "App.NavMenu", "NavMenu.razor", 5, true, null, null),
        };

        var snapshot = SnapshotFactory.SnapshotWithPages(pages, navLinkUsages: navLinks);

        var result = WedgeTools.DeadRouteRuleEngine.Evaluate(snapshot);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_YellowOnlyNavLink_DeadWithResolvedFalse()
    {
        var pages = new RazorPageRow[]
        {
            new("Counter.razor", "Counter", "App.Counter", "/counter", 1, true, null),
        };
        var navLinks = new NavLinkUsageRow[]
        {
            new("/counter", "App.NavMenu", "NavMenu.razor", 5, false, "interpolated href", "$\"/counter\""),
        };

        var snapshot = SnapshotFactory.SnapshotWithPages(pages, navLinkUsages: navLinks);

        var result = WedgeTools.DeadRouteRuleEngine.Evaluate(snapshot);

        result.Should().ContainSingle();
        var row = result[0];
        row.Resolved.Should().BeFalse();
        row.Reason.Should().NotBeNull();
        row.RouteTemplate.Should().Be("/counter");
    }

    [Fact]
    public void Evaluate_NoReferences_DeadWithResolvedTrue()
    {
        var pages = new RazorPageRow[]
        {
            new("Orphan.razor", "Orphan", "App.Orphan", "/orphan", 1, true, null),
        };

        var snapshot = SnapshotFactory.SnapshotWithPages(pages);

        var result = WedgeTools.DeadRouteRuleEngine.Evaluate(snapshot);

        result.Should().ContainSingle();
        var row = result[0];
        row.Resolved.Should().BeTrue();
        row.Reason.Should().BeNull();
        row.RouteTemplate.Should().Be("/orphan");
    }

    [Fact]
    public void Evaluate_AnchorHrefMatchesRoute_NotDead()
    {
        var pages = new RazorPageRow[]
        {
            new("About.razor", "About", "App.About", "/about", 1, true, null),
        };
        var anchors = new AnchorHrefRow[]
        {
            new("/about", "App.Layout", "Layout.razor", 3),
        };

        var snapshot = SnapshotFactory.SnapshotWithPages(pages, anchorHrefs: anchors);

        var result = WedgeTools.DeadRouteRuleEngine.Evaluate(snapshot);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_NavigateToMatchesRoute_NotDead()
    {
        var pages = new RazorPageRow[]
        {
            new("Settings.razor", "Settings", "App.Settings", "/settings", 1, true, null),
        };
        var navCalls = new NavigateToCallRow[]
        {
            new("/settings", "App.Redirector.GoToSettings", "Redirector.cs", 10, true, null),
        };

        var snapshot = SnapshotFactory.SnapshotWithPages(pages, navigateToCalls: navCalls);

        var result = WedgeTools.DeadRouteRuleEngine.Evaluate(snapshot);

        result.Should().BeEmpty();
    }
}
