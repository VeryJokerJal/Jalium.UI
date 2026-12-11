namespace Jalium.UI.Media;

/// <summary>Filled-region operations after curves and child transforms are resolved.</summary>
internal static class GeometryBoolean
{
    internal static PathGeometry Combine(PathGeometry first, PathGeometry second, GeometryCombineMode mode, Transform? transform) =>
        CreatePath(Resolve(first, second), mode, transform);

    internal static PathGeometry OutlineStrokePolygons(IReadOnlyList<Point[]> polygons) =>
        CreatePath(new PolygonClipping(polygons, FillRule.Nonzero, [], FillRule.Nonzero), GeometryCombineMode.Union, null);

    internal static PathGeometry Outline(PathGeometry path) =>
        CreatePath(Resolve(path), GeometryCombineMode.Union, null);

    internal static IntersectionDetail Relate(PathGeometry first, PathGeometry second) =>
        Resolve(first, second).Relate();

    internal static double Area(PathGeometry path)
    {
        var twiceArea = 0.0;
        var correction = 0.0;
        foreach (var contour in Resolve(path).GetContours(GeometryCombineMode.Union))
        {
            var origin = contour[0];
            for (var index = 1; index < contour.Length - 1; index++)
            {
                var a = contour[index];
                var b = contour[index + 1];
                // Center each sum and retain the sign so holes subtract from the area.
                var term = (a.X - origin.X) * (b.Y - origin.Y) - (a.Y - origin.Y) * (b.X - origin.X);
                var adjusted = term - correction;
                var next = twiceArea + adjusted;
                correction = (next - twiceArea) - adjusted;
                twiceArea = next;
            }
        }
        return Math.Abs(twiceArea) * 0.5;
    }

    internal static bool BoundaryContains(PathGeometry path, Point point)
    {
        var region = Resolve(path);
        var x = point.X - region.Origin.X;
        var y = point.Y - region.Origin.Y;
        const double epsilon = 1e-8;
        foreach (var contour in region.GetContours(GeometryCombineMode.Union))
        {
            for (var index = 0; index < contour.Length; index++)
            {
                var a = contour[index];
                var b = contour[(index + 1) % contour.Length];
                if (x < Math.Min(a.X, b.X) - epsilon || x > Math.Max(a.X, b.X) + epsilon ||
                    y < Math.Min(a.Y, b.Y) - epsilon || y > Math.Max(a.Y, b.Y) + epsilon)
                    continue;

                var dx = b.X - a.X;
                var dy = b.Y - a.Y;
                if (Math.Abs((x - a.X) * dy - (y - a.Y) * dx) <= epsilon * Math.Sqrt(dx * dx + dy * dy))
                    return true;
            }
        }
        return false;
    }

    private static PolygonClipping Resolve(PathGeometry first, PathGeometry second) =>
        new(Contours(first), first.FillRule, Contours(second), second.FillRule);

    private static PolygonClipping Resolve(PathGeometry path) =>
        new(Contours(path), path.FillRule, [], FillRule.Nonzero);

    private static PathGeometry CreatePath(PolygonClipping region, GeometryCombineMode mode, Transform? transform)
    {
        var result = new PathGeometry { FillRule = FillRule.Nonzero };
        foreach (var contour in region.GetContours(mode))
        {
            var figure = new PathFigure { StartPoint = Restore(contour[0]), IsClosed = true, IsFilled = true };
            for (var index = 1; index < contour.Length; index++)
                figure.Segments.Add(new LineSegment(Restore(contour[index]), true));
            result.Figures.Add(figure);
        }
        return result;

        Point Restore(Point local)
        {
            var world = new Point(local.X + region.Origin.X, local.Y + region.Origin.Y);
            return transform is null ? world : transform.Value.Transform(world);
        }
    }

    private static List<Point[]> Contours(PathGeometry path)
    {
        var result = new List<Point[]>();
        foreach (var figure in path.Figures)
        {
            if (!figure.IsFilled)
                continue;

            var contour = new List<Point> { figure.StartPoint };
            foreach (var segment in figure.Segments)
            {
                if (segment is LineSegment line)
                    contour.Add(line.Point);
                else if (segment is PolyLineSegment poly)
                    contour.AddRange(poly.Points);
            }
            if (contour.Count >= 3)
                result.Add(contour.ToArray());
        }
        return result;
    }
}
