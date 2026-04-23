using BlazeDex.Mcp.Tools;
using FluentAssertions;
using Xunit;

namespace BlazeDex.Mcp.Tests.Tools;

public sealed class CascadeToolsHeuristicTests
{
    [Theory]
    [InlineData("Foo", "Foo")]
    [InlineData("IFoo<Bar>", "IFoo")]
    [InlineData("CascadingValue<IFoo<Bar>>", "CascadingValue")]
    [InlineData("Dictionary<string,int>", "Dictionary")]
    [InlineData("", "")]
    [InlineData("Outer<A,Inner<B,C>>", "Outer")]
    public void StripGenericSuffix_VariousInputs_ReturnsExpected(string input, string expected)
    {
        var result = CascadeTools.StripGenericSuffix(input);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("System.ComponentModel.INotifyPropertyChanged", true)]
    [InlineData("INotifyPropertyChanged", true)]
    [InlineData("global::System.ComponentModel.INotifyPropertyChanged", true)]
    [InlineData("global::Microsoft.AspNetCore.Components.Forms.EditContext", true)]
    [InlineData("Microsoft.AspNetCore.Components.Forms.EditContext", true)]
    [InlineData("EditContext", true)]
    [InlineData("SomeApp.MyModel", false)]
    [InlineData("string", false)]
    public void IsInpcLike_VariousTypes_ReturnsExpected(string typeFqn, bool expected)
    {
        var result = CascadeTools.IsInpcLike(typeFqn);

        result.Should().Be(expected);
    }
}
