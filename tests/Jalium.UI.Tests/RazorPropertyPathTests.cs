using Jalium.UI.Markup;
using Xunit;

namespace Jalium.UI.Tests;

public class RazorPropertyPathTests
{
    [Theory]
    [InlineData("Rows", "Rows")]
    [InlineData("TileCount", "TileCount")]
    [InlineData("Order1.Customer.Name", "Order1")]
    [InlineData("#.Value", "#")]
    [InlineData("$.IsEnabled", "$")]
    public void SimplePaths_AgreeWithTheCSharpAnalyzer(string path, string root)
    {
        Assert.True(RazorDependencyPath.IsSimplePropertyPath(path));
        var expected = RazorCSharpDependencyAnalyzer.AnalyzeExpression(path);
        var plan = RazorExpressionAnalyzer.GetPlan(path);
        Assert.Equal(path, Assert.Single(plan.Dependencies));
        Assert.Equal(root, Assert.Single(plan.RootIdentifiers));
        Assert.Equal(expected.Dependencies, plan.Dependencies);
        Assert.Equal(expected.RootIdentifiers, plan.RootIdentifiers);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".Rows")]
    [InlineData("Rows.")]
    [InlineData("Rows..Name")]
    [InlineData("Rows.1")]
    [InlineData("#.")]
    [InlineData("true")]
    [InlineData("this.Key")]
    [InlineData("Rows.class")]
    [InlineData("Data?.Name")]
    [InlineData("Items[0].Name")]
    [InlineData("Data.Key ?? Fallback")]
    [InlineData("Data.Value.ToString(\"F1\")")]
    [InlineData("First + Last")]
    [InlineData("Customer.@class")]
    [InlineData("Data__razor_self__.Value")]
    public void OtherSyntax_UsesTheExistingAnalyzer(string expression)
    {
        Assert.False(RazorDependencyPath.IsSimplePropertyPath(expression));
    }

    [Fact]
    public void GeneratedMetadata_TakesPrecedenceOverSimplePropertyInference()
    {
        const string expression = "RegisteredPathForRazorPropertyPathTests";
        RazorExpressionRegistry.RegisterMetadata(expression, expression, ["Other.Name", "Other.Count"]);
        var plan = RazorExpressionAnalyzer.GetPlan(expression);
        Assert.Equal(["Other.Name", "Other.Count"], plan.Dependencies);
        Assert.Equal("Other", Assert.Single(plan.RootIdentifiers));
    }
}
