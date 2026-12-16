using Jalium.UI.Media;

namespace Jalium.UI.Tests;

public class PolygonClippingTests
{
    [Theory]
    [InlineData(GeometryCombineMode.Union, 28.0 / 15)]
    [InlineData(GeometryCombineMode.Intersect, 7.0 / 15)]
    [InlineData(GeometryCombineMode.Exclude, 13.0 / 15)]
    [InlineData(GeometryCombineMode.Xor, 21.0 / 15)]
    public void BooleanRegionsShareTheVertexOfThreeCrossingEdges(GeometryCombineMode mode, double area)
    {
        // Both diagonals of the self-intersecting contour meet the clip's sloped
        // edge at (2/3, 2/3), which has no exact representation on the input grid.
        var first = Geometry.Parse("M0,0 L2,2 L0,1 L2,0 Z");
        var second = Geometry.Parse("M0,2 L1,0 L0,0 Z");

        var result = Geometry.Combine(first, second, mode, null);

        Assert.Equal(area, result.GetArea(), 7);
        Assert.All(result.Figures, figure => Assert.True(figure.IsClosed && figure.IsFilled));
    }

    [Fact]
    public void SharedPartialEdgeBecomesInteriorWithoutCreatingIntersectionArea()
    {
        var first = new RectangleGeometry(new Rect(0, 0, 8, 4));
        var second = new RectangleGeometry(new Rect(2, 4, 4, 2));

        var union = Geometry.Combine(first, second, GeometryCombineMode.Union, null);
        var intersection = Geometry.Combine(first, second, GeometryCombineMode.Intersect, null);

        Assert.Single(union.Figures);
        Assert.Equal(40, union.GetArea(), 8);
        Assert.True(union.FillContains(new Point(4, 4)));
        Assert.Empty(intersection.Figures);
        Assert.Equal(IntersectionDetail.Empty, first.FillContainsWithDetail(second));
    }

    [Fact]
    public void DisconnectedContoursInheritBothOperandsWindingAtTheirExterior()
    {
        var first = Geometry.Parse("F1 M0,0 H40 V40 H0 Z M5,5 V35 H35 V5 Z M10,10 H30 V30 H10 Z");
        var second = Geometry.Parse("F0 M12,12 H28 V28 H12 Z M14,14 H26 V26 H14 Z");

        var result = Geometry.Combine(first, second, GeometryCombineMode.Exclude, null);

        Assert.Equal(988, result.GetArea(), 8);
        Assert.False(result.FillContains(new Point(7, 7)));
        Assert.True(result.FillContains(new Point(11, 11)));
        Assert.False(result.FillContains(new Point(13, 13)));
        Assert.True(result.FillContains(new Point(15, 15)));
        Assert.Equal(IntersectionDetail.FullyContains, first.FillContainsWithDetail(second));
    }
}
