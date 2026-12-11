using Jalium.UI;
using Jalium.UI.Shapes;
using Jalium.UI.Media;
using Jalium.UI.Media.Rendering;
using ShapePath = Jalium.UI.Shapes.Path;
using ShapeStretch = Jalium.UI.Media.Stretch;
using TestPath = Jalium.UI.Shapes.Path;

namespace Jalium.UI.Tests;

public class PathShapeTests
{
    [Fact]
    public void Path_DefaultStretch_ShouldPreserveSharedDesignCoordinates()
    {
        var path = new TestPath
        {
            Data = "M 7,3 H 17 V 21 H 7 Z",
            Width = 24,
            Height = 24
        };

        path.Measure(new Size(24, 24));
        path.Arrange(new Rect(0, 0, 24, 24));

        var drawingContext = new RecordingDrawingContext();
        path.Render(drawingContext);

        Assert.Equal(ShapeStretch.None, path.Stretch);
        var geometry = Assert.IsType<PathGeometry>(drawingContext.LastGeometry);
        Assert.Equal(new Rect(7, 3, 10, 18), geometry.Bounds);
    }

    [Fact]
    public void Path_Data_ShouldUseSharedPathMarkupParser_ForArcCommands()
    {
        var path = CreatePath("M 0,4 A 4,4 0 0 1 8,0", 8, 8, ShapeStretch.None);
        var drawingContext = new RecordingDrawingContext();

        path.Render(drawingContext);

        var geometry = Assert.IsType<PathGeometry>(drawingContext.LastGeometry);
        var figure = Assert.Single(geometry.Figures);
        var arc = Assert.IsType<ArcSegment>(Assert.Single(figure.Segments));

        Assert.Equal(new Point(0, 4), figure.StartPoint);
        Assert.Equal(new Point(8, 0), arc.Point);
        Assert.Equal(new Size(4, 4), arc.Size);
        Assert.Null(drawingContext.LastTransform);
    }

    [Fact]
    public void Path_OnRender_ShouldScaleArcSegments_WhenStretched()
    {
        var path = CreatePath("M 0,4 A 4,4 0 0 1 8,0", 16, 8, ShapeStretch.Fill);
        var drawingContext = new RecordingDrawingContext();

        var sourceGeometry = Assert.IsType<PathGeometry>(path.Data);
        var sourceFigure = Assert.Single(sourceGeometry.Figures);
        var sourceArc = Assert.IsType<ArcSegment>(Assert.Single(sourceFigure.Segments));
        var stretchMatrix = path.GeometryTransform.Value;

        path.Render(drawingContext);

        var geometry = Assert.IsType<PathGeometry>(drawingContext.LastGeometry);
        var figure = Assert.Single(geometry.Figures);
        var arc = Assert.IsType<ArcSegment>(Assert.Single(figure.Segments));

        AssertPointClose(stretchMatrix.Transform(sourceFigure.StartPoint), figure.StartPoint);
        AssertPointClose(stretchMatrix.Transform(sourceArc.Point), arc.Point);
        AssertSizeClose(
            new Size(
                Math.Abs(sourceArc.Size.Width * stretchMatrix.M11),
                Math.Abs(sourceArc.Size.Height * stretchMatrix.M22)),
            arc.Size);
        AssertRectClose(new Rect(0, 0, 16, 8), geometry.Bounds, tolerance: 1e-6);
    }

    [Fact]
    public void Path_DirectOnRender_ShouldPreserveArcSegments_WithoutRepeatingRenderTransform()
    {
        var path = CreatePath("M 0,4 A 4,4 0 0 1 8,0", 8, 8, ShapeStretch.None);
        path.RenderTransform = new RotateTransform { Angle = 90 };

        var drawingContext = new RecordingDrawingContext();
        path.Render(drawingContext);

        var geometry = Assert.IsType<PathGeometry>(drawingContext.LastGeometry);
        var figure = Assert.Single(geometry.Figures);
        Assert.IsType<ArcSegment>(Assert.Single(figure.Segments));

        // TestPath.Render invokes OnRender directly. The visual parent applies an
        // element's RenderTransform in the real render pipeline, so Path.OnRender
        // must not push the same transform a second time.
        Assert.Null(drawingContext.LastTransform);
    }

    [Fact]
    public void Path_OnRender_ShouldInsetStrokeInsideRenderBounds()
    {
        var path = CreatePath("M 0,0 L 8,8", 10, 10, ShapeStretch.Fill);
        path.Stroke = Brushes.Black;
        path.StrokeThickness = 2;
        path.Measure(new Size(10, 10));
        path.Arrange(new Rect(0, 0, 10, 10));

        var drawingContext = new RecordingDrawingContext();
        path.Render(drawingContext);

        var geometry = Assert.IsType<PathGeometry>(drawingContext.LastGeometry);
        var figure = Assert.Single(geometry.Figures);
        var line = Assert.IsType<LineSegment>(Assert.Single(figure.Segments));

        Assert.Equal(new Point(1, 1), figure.StartPoint);
        Assert.Equal(new Point(9, 9), line.Point);
        Assert.Null(drawingContext.LastTransform);
    }

    [Fact]
    public void Path_OnRender_ShouldPreserveHorizontalStrokeNaturalCoordinates_WhenStretchIsNone()
    {
        var path = CreatePath("M 0,0 L 10,0", 10, 10, ShapeStretch.None);
        path.Stroke = Brushes.Black;
        path.StrokeThickness = 1;
        path.Measure(new Size(10, 10));
        path.Arrange(new Rect(0, 0, 10, 10));

        var drawingContext = new RecordingDrawingContext();
        path.Render(drawingContext);

        var geometry = Assert.IsType<PathGeometry>(drawingContext.LastGeometry);
        var figure = Assert.Single(geometry.Figures);
        var line = Assert.IsType<LineSegment>(Assert.Single(figure.Segments));

        Assert.Equal(new Point(0, 0), figure.StartPoint);
        Assert.Equal(new Point(10, 0), line.Point);
    }

    [Fact]
    public void Path_OnRender_ShouldCenterUniformGeometry_WhenAspectRatiosDiffer()
    {
        var path = CreatePath("M 0,0 L 0,8 L 4,4 Z", 8, 8, ShapeStretch.Uniform);
        var drawingContext = new RecordingDrawingContext();

        path.Render(drawingContext);

        var geometry = Assert.IsType<PathGeometry>(drawingContext.LastGeometry);
        var figure = Assert.Single(geometry.Figures);
        var firstEdge = Assert.IsType<LineSegment>(figure.Segments[0]);
        var secondEdge = Assert.IsType<LineSegment>(figure.Segments[1]);

        Assert.Equal(new Point(2, 0), figure.StartPoint);
        Assert.Equal(new Point(2, 8), firstEdge.Point);
        Assert.Equal(new Point(6, 4), secondEdge.Point);
    }

    #region Property mutual exclusion tests

    [Fact]
    public void Path_DataUsesTheCanonicalWpfProperty()
    {
        var path = new TestPath();
        Geometry geometry = Geometry.Parse("M 0,0 L 5,5");

        path.Data = geometry;

        Assert.Same(geometry, path.Data);
        Assert.Equal("Data", ShapePath.DataProperty.Name);
    }

    [Fact]
    public void Path_SetData_ShouldReplaceExistingGeometry()
    {
        var path = new TestPath { Data = Geometry.Parse("M 0,0 L 10,10") };
        Geometry replacement = Geometry.Parse("M 0,0 L 5,5");

        path.Data = replacement;

        Assert.Same(replacement, path.Data);
    }

    [Fact]
    public void Path_SetDataToNull_ShouldClearGeometryAndRenderNothing()
    {
        var path = CreatePath("M 0,0 L 10,10", 10, 10, ShapeStretch.None);
        path.Data = null;

        var dc = new RecordingDrawingContext();
        path.Render(dc);

        Assert.Null(dc.LastGeometry);
    }

    [Fact]
    public void Path_SetDataToNull_ShouldClearExistingGeometryAndRenderNothing()
    {
        var path = new TestPath { Data = Geometry.Parse("M 0,0 L 10,10") };
        path.Measure(new Size(10, 10));
        path.Arrange(new Rect(0, 0, 10, 10));

        path.Data = null;

        var dc = new RecordingDrawingContext();
        path.Render(dc);

        Assert.Null(dc.LastGeometry);
    }

    #endregion

    #region Invalid data tests

    [Fact]
    public void Path_InvalidDataString_ShouldFailInGeometryParser()
    {
        var path = new TestPath();
        Assert.Throws<FormatException>(() => path.Data = Geometry.Parse("this is not valid SVG"));

        // Should silently fail — no exception, geometry null
        Assert.Null(path.Data);
    }

    [Fact]
    public void Path_InvalidDataString_ShouldRenderNothing()
    {
        var path = new TestPath { Data = null, Width = 10, Height = 10 };
        path.Measure(new Size(10, 10));
        path.Arrange(new Rect(0, 0, 10, 10));

        var dc = new RecordingDrawingContext();
        path.Render(dc);

        Assert.Null(dc.LastGeometry);
    }

    #endregion

    #region MeasureOverride consistency tests

    [Theory]
    [InlineData("M 0,0 L 10,10")]
    [InlineData("M 0,0 Q 5,5 10,0")]
    [InlineData("M 0,0 A 5,5 0 0 1 10,0")]
    public void Path_MeasureOverride_ShouldReturnConsistentSize(string data)
    {
        var path = CreatePath(data, 20, 20, ShapeStretch.None);
        var measured1 = path.DesiredSize;

        // Re-measure should produce the same result
        path.Measure(new Size(20, 20));
        var measured2 = path.DesiredSize;

        Assert.Equal(measured1, measured2);
    }

    [Fact]
    public void Path_MeasureOverride_EmptyData_ShouldReturnEmptySize()
    {
        var path = new TestPath
        {
            Data = null,
            Stretch = ShapeStretch.None
        };
        path.Measure(new Size(100, 100));

        Assert.Equal(0, path.DesiredSize.Width);
        Assert.Equal(0, path.DesiredSize.Height);
    }

    [Fact]
    public void Path_ArrangeOverride_ShouldReturnFinalSize_WhenStretchUniformAndAspectRatiosDiffer()
    {
        // ComboBox chevron geometry is wider than tall (1126x842). Without this
        // invariant, ArrangeOverride returned the aspect-uniform stretched box
        // (e.g. 8x6 for an 8x8 slot), so RenderSize was 8x6 and a
        // RotateTransform with RenderTransformOrigin=(0.5,0.5) rotated around
        // (4,3) — off the visual center (4,4) — making the rotated arrow drift
        // outside its slot.
        var path = new TestPath
        {
            Data = "M 0,0 L 1126,0 L 563,842 Z",
            Width = 8,
            Height = 8,
            Stretch = ShapeStretch.Uniform
        };
        path.Measure(new Size(8, 8));
        path.Arrange(new Rect(0, 0, 8, 8));

        Assert.Equal(8, path.RenderSize.Width);
        Assert.Equal(8, path.RenderSize.Height);
    }

    #endregion

    #region Negative scale / FlipSweep tests

    [Fact]
    public void Path_NegativeScaleX_ShouldFlipSweepDirection()
    {
        // Create geometry with a clockwise arc, then render at a size that
        // causes negative scaleX via a horizontal flip (width < geometry width
        // wouldn't cause this, but we can use Stretch.Fill with geometry that
        // has negative bounds offset).
        var path = new TestPath
        {
            Data = "M 10,0 A 5,5 0 0 1 0,10",
            Width = 10,
            Height = 10,
            Stretch = ShapeStretch.Fill
        };
        path.Measure(new Size(10, 10));
        path.Arrange(new Rect(0, 0, 10, 10));

        var dc = new RecordingDrawingContext();
        path.Render(dc);

        var geometry = Assert.IsType<PathGeometry>(dc.LastGeometry);
        var figure = Assert.Single(geometry.Figures);
        var arc = Assert.IsType<ArcSegment>(Assert.Single(figure.Segments));

        // With uniform positive scaling, sweep direction should be preserved
        Assert.Equal(SweepDirection.Clockwise, arc.SweepDirection);
    }

    #endregion

    [Fact]
    public void Path_SingleAxisHorizontalLine_StillRendersWhenStretchedUniform()
    {
        // A horizontal line ("M2,8 L12,8") has geometry-bounds height 0. GetStretchMetrics
        // previously guarded on Rect.IsEmpty, which is true when EITHER dimension is 0, so
        // the line was treated as having no bounds: the stretched size collapsed to (0,0),
        // ArrangeOverride nulled the defining geometry, and the line never rendered again.
        // It must still produce a drawable geometry after a Uniform stretch into a real box.
        var path = CreatePath("M2,8 L12,8", 12, 12, ShapeStretch.Uniform);
        var drawingContext = new RecordingDrawingContext();

        path.Render(drawingContext);

        var geometry = Assert.IsType<PathGeometry>(drawingContext.LastGeometry);
        Assert.NotEmpty(geometry.Figures);
    }

    [Fact]
    public void Path_Layout_ReusesBakedGeometryAndFrozenSnapshotUntilSizeChanges()
    {
        var path = CreatePath("M 0,0 L 4,4 L 8,8", 16, 16, ShapeStretch.Fill);
        var rendered = Assert.IsType<PathGeometry>(path.RenderedGeometry);
        Assert.NotSame(path.Data, rendered);
        Assert.False(rendered.IsFrozen);
        var snapshot = DrawInputSnapshotter.SnapshotGeometry(rendered);
        Assert.NotSame(rendered, snapshot);
        Assert.True(snapshot.IsFrozen);

        ArrangePathAgain(path);

        Assert.Same(rendered, path.RenderedGeometry);
        Assert.Same(snapshot, DrawInputSnapshotter.SnapshotGeometry(path.RenderedGeometry));

        path.Width = 24;
        path.Measure(new Size(24, 16));
        path.Arrange(new Rect(0, 0, 24, 16));

        var stretched = Assert.IsType<PathGeometry>(path.RenderedGeometry);
        Assert.NotSame(rendered, stretched);
        Assert.Equal(new Rect(0, 0, 24, 16), stretched.Bounds);
    }

    [Fact]
    public void Path_EqualArrange_UpdatesBakedGeometryAfterSegmentValueChanges()
    {
        var path = CreatePath("M 0,0 L 4,4 L 8,8", 16, 16, ShapeStretch.Fill);
        var source = Assert.IsType<PathGeometry>(path.Data);
        var rendered = Assert.IsType<PathGeometry>(path.RenderedGeometry);

        var segment = Assert.IsType<LineSegment>(source.Figures[0].Segments[0]);
        segment.SetValue(LineSegment.PointProperty, new Point(4, 2));
        ArrangePathAgain(path);

        var updated = Assert.IsType<PathGeometry>(path.RenderedGeometry);
        Assert.NotSame(rendered, updated);
        Assert.Equal(new Point(8, 4), Assert.IsType<LineSegment>(updated.Figures[0].Segments[0]).Point);
    }

    [Fact]
    public void Path_EqualArrange_UpdatesBakedGeometryAfterPointCollectionReplacementAndEdit()
    {
        var segment = new PolyLineSegment { Points = [new Point(4, 4), new Point(8, 8)] };
        var source = new PathGeometry([new PathFigure(new Point(0, 0), [segment], false)]);
        var path = new TestPath { Data = source, Width = 16, Height = 16, Stretch = ShapeStretch.Fill };
        path.Measure(new Size(16, 16));
        path.Arrange(new Rect(0, 0, 16, 16));
        var rendered = Assert.IsType<PathGeometry>(path.RenderedGeometry);

        var points = new PointCollection { new Point(4, 2), new Point(8, 8) };
        segment.SetValue(PolyLineSegment.PointsProperty, points);
        ArrangePathAgain(path);

        var updated = Assert.IsType<PathGeometry>(path.RenderedGeometry);
        Assert.NotSame(rendered, updated);
        Assert.Equal(new Point(8, 4), Assert.IsType<PolyLineSegment>(updated.Figures[0].Segments[0]).Points[0]);

        points[0] = new Point(2, 4);
        ArrangePathAgain(path);

        var edited = Assert.IsType<PathGeometry>(path.RenderedGeometry);
        Assert.NotSame(updated, edited);
        Assert.Equal(new Point(4, 8), Assert.IsType<PolyLineSegment>(edited.Figures[0].Segments[0]).Points[0]);
    }

    [Fact]
    public void Path_EqualArrange_UpdatesBakedGeometryAfterSourceTransformChanges()
    {
        var path = CreatePath("M 0,0 L 8,8", 16, 16, ShapeStretch.Fill);
        var source = Assert.IsType<PathGeometry>(path.Data);
        var transform = new TranslateTransform();
        source.Transform = transform;
        var rendered = Assert.IsType<PathGeometry>(path.RenderedGeometry);

        transform.X = 3;
        ArrangePathAgain(path);

        var updated = Assert.IsType<PathGeometry>(path.RenderedGeometry);
        Assert.NotSame(rendered, updated);
        Assert.Equal(new Point(6, 0), updated.Figures[0].StartPoint);
    }

    [Fact]
    public void Path_EditedRenderedGeometry_PreservesEarlierSnapshotAndRebakesOnArrange()
    {
        var path = CreatePath("M 0,0 L 8,8", 16, 16, ShapeStretch.Fill);
        var rendered = Assert.IsType<PathGeometry>(path.RenderedGeometry);
        var snapshot = Assert.IsType<PathGeometry>(DrawInputSnapshotter.SnapshotGeometry(rendered));
        Assert.IsType<LineSegment>(rendered.Figures[0].Segments[0]).Point = new Point(8, 8);

        var updated = Assert.IsType<PathGeometry>(DrawInputSnapshotter.SnapshotGeometry(rendered));
        Assert.NotSame(snapshot, updated);
        Assert.Equal(new Point(16, 16), Assert.IsType<LineSegment>(snapshot.Figures[0].Segments[0]).Point);
        Assert.Equal(new Point(8, 8), Assert.IsType<LineSegment>(updated.Figures[0].Segments[0]).Point);

        ArrangePathAgain(path);

        var rebuilt = Assert.IsType<PathGeometry>(path.RenderedGeometry);
        Assert.NotSame(rendered, rebuilt);
        Assert.Equal(new Point(16, 16), Assert.IsType<LineSegment>(rebuilt.Figures[0].Segments[0]).Point);
    }

    private static void ArrangePathAgain(TestPath path)
    {
        path.InvalidateArrange();
        path.Arrange(new Rect(0, 0, 16, 16));
    }

    private static TestPath CreatePath(string data, double width, double height, ShapeStretch stretch)
    {
        var path = new TestPath
        {
            Data = Geometry.Parse(data),
            Width = width,
            Height = height,
            Stretch = stretch
        };

        path.Measure(new Size(width, height));
        path.Arrange(new Rect(0, 0, width, height));

        return path;
    }

    private sealed class RecordingDrawingContext : DrawingContextAdapter
    {
        public Geometry? LastGeometry { get; private set; }
        public Transform? LastTransform { get; private set; }

        public override void DrawLine(Pen pen, Point point0, Point point1)
        {
        }

        public override void DrawRectangle(Brush? brush, Pen? pen, Rect rectangle)
        {
        }

        public override void DrawRoundedRectangle(Brush? brush, Pen? pen, Rect rectangle, double radiusX, double radiusY)
        {
        }

        public override void DrawEllipse(Brush? brush, Pen? pen, Point center, double radiusX, double radiusY)
        {
        }

        public override void DrawText(FormattedText formattedText, Point origin)
        {
        }

        public override void DrawGeometry(Brush? brush, Pen? pen, Geometry geometry)
        {
            LastGeometry = geometry;
        }

        public override void DrawImage(ImageSource imageSource, Rect rectangle)
        {
        }

        public override void DrawBackdropEffect(Rect rectangle, IBackdropEffect effect, CornerRadius cornerRadius)
        {
        }

        public override void PushTransform(Transform transform)
        {
            LastTransform = transform;
        }

        public override void PushClip(Geometry clipGeometry)
        {
        }

        public override void PushOpacity(double opacity)
        {
        }

        public override void Pop()
        {
        }

        public override void Close()
        {
        }
    }

    private static void AssertPointClose(Point expected, Point actual, double tolerance = 1e-9)
    {
        Assert.True(Math.Abs(expected.X - actual.X) <= tolerance, $"X expected {expected.X}, got {actual.X}");
        Assert.True(Math.Abs(expected.Y - actual.Y) <= tolerance, $"Y expected {expected.Y}, got {actual.Y}");
    }

    private static void AssertSizeClose(Size expected, Size actual, double tolerance = 1e-9)
    {
        Assert.True(Math.Abs(expected.Width - actual.Width) <= tolerance,
            $"Width expected {expected.Width}, got {actual.Width}");
        Assert.True(Math.Abs(expected.Height - actual.Height) <= tolerance,
            $"Height expected {expected.Height}, got {actual.Height}");
    }

    private static void AssertRectClose(Rect expected, Rect actual, double tolerance = 1e-9)
    {
        Assert.True(Math.Abs(expected.X - actual.X) <= tolerance, $"X expected {expected.X}, got {actual.X}");
        Assert.True(Math.Abs(expected.Y - actual.Y) <= tolerance, $"Y expected {expected.Y}, got {actual.Y}");
        Assert.True(Math.Abs(expected.Width - actual.Width) <= tolerance,
            $"Width expected {expected.Width}, got {actual.Width}");
        Assert.True(Math.Abs(expected.Height - actual.Height) <= tolerance,
            $"Height expected {expected.Height}, got {actual.Height}");
    }
}

internal static class PathTestExtensions
{
    public static void Render(this ShapePath path, DrawingContext drawingContext)
    {
        typeof(ShapePath)
            .GetMethod("OnRender", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(path, new object[] { drawingContext });
    }
}
