using System.Numerics;

namespace Jalium.UI.Media;

internal sealed partial class PolygonClipping
{
    private static (Vertex[] Vertices, Fragment[] Fragments) SplitContours(
        IReadOnlyList<Point[]> first, IReadOnlyList<Point[]> second, CoordinateFrame frame)
    {
        var lines = new Dictionary<(GridPoint Start, GridPoint End), Winding>();
        AddLines(first, new Winding(1, 0));
        AddLines(second, new Winding(0, 1));

        var vertexIds = new Dictionary<Vertex, int>();
        var vertices = new List<Vertex>();
        var inputs = new List<InputEdge>(lines.Count);
        foreach (var (line, delta) in lines)
        {
            if (delta.IsZero)
                continue;
            var start = GetVertex(Vertex.OnGrid(line.Start));
            var end = GetVertex(Vertex.OnGrid(line.End));
            inputs.Add(new InputEdge(line.Start, line.End, start, end, delta));
        }
        if (inputs.Count == 0)
            return ([], []);

        var index = new BoundsIndex(inputs.Select(edge => edge.Bounds).ToArray());
        for (var edge = 0; edge < inputs.Count; edge++)
            SplitCandidates(edge, index.Root);

        var fragments = new Dictionary<(int Start, int End), Fragment>();
        Comparison<int> orderVertices = (a, b) => vertices[a].CompareTo(vertices[b]);
        foreach (var input in inputs)
        {
            if (input.Splits is not { } splits)
            {
                AddFragment(input, input.StartVertex, input.EndVertex);
                continue;
            }

            splits.Sort(orderVertices);
            var start = splits[0];
            for (var part = 1; part < splits.Count; part++)
            {
                var end = splits[part];
                if (start != end)
                    AddFragment(input, start, end);
                start = end;
            }
        }

        return (vertices.ToArray(), fragments.Values.Where(fragment => !fragment.Delta.IsZero).ToArray());

        void AddLines(IReadOnlyList<Point[]> contours, Winding delta)
        {
            foreach (var contour in contours)
            {
                if (contour.Length < 3)
                    continue;

                var start = frame.Snap(contour[^1]);
                foreach (var point in contour)
                {
                    var end = frame.Snap(point);
                    var order = start.CompareTo(end);
                    if (order != 0)
                    {
                        var line = order < 0 ? (start, end) : (end, start);
                        var winding = order < 0 ? delta : -delta;
                        lines[line] = lines.GetValueOrDefault(line) + winding;
                    }
                    start = end;
                }
            }
        }

        int GetVertex(Vertex point)
        {
            if (vertexIds.TryGetValue(point, out var id))
                return id;

            id = vertices.Count;
            vertexIds.Add(point, id);
            vertices.Add(point);
            return id;
        }

        void SplitCandidates(int edge, BoundsNode node)
        {
            var first = inputs[edge];
            if (!first.Bounds.Overlaps(node.Bounds))
                return;

            if (node.Left is { } left)
            {
                SplitCandidates(edge, left);
                SplitCandidates(edge, node.Right!);
                return;
            }

            for (var slot = node.Start; slot < node.Start + node.Count; slot++)
            {
                var candidate = index.Order[slot];
                if (candidate > edge && first.Bounds.Overlaps(inputs[candidate].Bounds))
                    SplitPair(first, inputs[candidate]);
            }
        }

        void SplitPair(InputEdge a, InputEdge b)
        {
            var betweenStarts = b.Start - a.Start;
            var determinant = Cross(a.Direction, b.Direction);
            if (determinant == 0)
            {
                if (Cross(betweenStarts, a.Direction) == 0)
                {
                    // Split both intervals at each endpoint of the overlap. The
                    // coincident fragments will then share one winding delta.
                    a.SplitAtEndpoint(b.Start, b.StartVertex);
                    a.SplitAtEndpoint(b.End, b.EndVertex);
                    b.SplitAtEndpoint(a.Start, a.StartVertex);
                    b.SplitAtEndpoint(a.End, a.EndVertex);
                }
                return;
            }

            var alongA = Cross(betweenStarts, b.Direction);
            var alongB = Cross(betweenStarts, a.Direction);
            if (determinant < 0)
            {
                determinant = -determinant;
                alongA = -alongA;
                alongB = -alongB;
            }
            if (alongA < 0 || alongA > determinant || alongB < 0 || alongB > determinant)
                return;

            // An intersection at an existing endpoint uses that vertex immediately.
            // Proper crossings use exact shared rational coordinates.
            int vertex;
            if (alongA == 0)
                vertex = a.StartVertex;
            else if (alongA == determinant)
                vertex = a.EndVertex;
            else if (alongB == 0)
                vertex = b.StartVertex;
            else if (alongB == determinant)
                vertex = b.EndVertex;
            else
                vertex = GetVertex(Vertex.AtIntersection(a.Start, a.Direction, alongA, determinant));
            a.SplitAt(vertex);
            b.SplitAt(vertex);
        }

        void AddFragment(InputEdge edge, int start, int end)
        {
            var key = (start, end);
            if (fragments.TryGetValue(key, out var fragment))
                fragments[key] = fragment with { Delta = fragment.Delta + edge.Delta };
            else
                fragments.Add(key, new Fragment(start, end, edge.Start, edge.Direction, edge.Delta));
        }
    }

    private Winding WindingToLeft(Vertex point, BoundsIndex index, Winding[] windings)
    {
        var pointBounds = point.GetBounds();
        var bestEdge = -1;
        var bestNumerator = BigInteger.Zero;
        var bestDenominator = BigInteger.One;
        var bestFloor = long.MinValue;
        Search(index.Root);

        // At the closest crossing, the face east of the edge extends all the
        // way to the query. That edge belongs to an already visited component.
        return bestEdge < 0 ? default : windings[_edgeFace[bestEdge]];

        void Search(BoundsNode node)
        {
            if (node.Bounds.Left >= pointBounds.Right || node.Bounds.Right < bestFloor ||
                node.Bounds.Top > pointBounds.Top || node.Bounds.Bottom < pointBounds.Bottom)
                return;

            if (node.Left is { } left)
            {
                var right = node.Right!;
                if (left.Bounds.Right < right.Bounds.Right)
                    (left, right) = (right, left);
                Search(left);
                Search(right);
                return;
            }

            for (var slot = node.Start; slot < node.Start + node.Count; slot++)
                Consider(index.Order[slot]);
        }

        void Consider(int candidate)
        {
            var fragment = _fragments[candidate];
            var direction = fragment.Direction;
            if (direction.Y == 0)
                return;

            var ascending = direction.Y > 0;
            var lower = _vertices[ascending ? fragment.Start : fragment.End];
            var upper = _vertices[ascending ? fragment.End : fragment.Start];
            if (point.CompareY(lower) < 0 || point.CompareY(upper) >= 0)
                return;

            var upward = ascending ? direction : -direction;
            var denominator = point.Denominator * upward.Y;
            var numerator = denominator * fragment.Origin.X +
                            (point.Y - point.Denominator * fragment.Origin.Y) * upward.X;
            if (CompareFractions(numerator, denominator, point.X, point.Denominator) >= 0)
                return;

            if (bestEdge >= 0)
            {
                var order = CompareFractions(numerator, denominator, bestNumerator, bestDenominator);
                if (order < 0)
                    return;
                if (order == 0)
                {
                    // The half-open height test models a ray infinitesimally above
                    // a vertex. Its rightmost crossing follows the greater dx/dy.
                    var bestDirection = _fragments[bestEdge / 2].Direction;
                    var bestUpward = bestDirection.Y > 0 ? bestDirection : -bestDirection;
                    if (Cross(upward, bestUpward) <= 0)
                        return;
                }
            }

            bestEdge = candidate * 2 + (ascending ? 1 : 0);
            bestNumerator = numerator;
            bestDenominator = denominator;
            bestFloor = FloorFraction(numerator, denominator);
        }
    }

    private static Int128 Cross(GridPoint a, GridPoint b) => (Int128)a.X * b.Y - (Int128)a.Y * b.X;

    private static int CompareFractions(BigInteger a, BigInteger aDenominator, BigInteger b, BigInteger bDenominator) =>
        aDenominator == bDenominator ? a.CompareTo(b) : (a * bDenominator).CompareTo(b * aDenominator);

    private static long FloorFraction(BigInteger numerator, BigInteger denominator)
    {
        var whole = BigInteger.DivRem(numerator, denominator, out var remainder);
        return (long)whole - (remainder.Sign < 0 ? 1 : 0);
    }

    private readonly record struct Vertex(BigInteger X, BigInteger Y, BigInteger Denominator) : IComparable<Vertex>
    {
        internal static Vertex OnGrid(GridPoint point) => new(point.X, point.Y, BigInteger.One);

        internal static Vertex AtIntersection(GridPoint start, GridPoint direction, Int128 step, Int128 determinant)
        {
            var denominator = (BigInteger)determinant;
            var x = start.X * denominator + (BigInteger)step * direction.X;
            var y = start.Y * denominator + (BigInteger)step * direction.Y;
            var common = BigInteger.GreatestCommonDivisor(BigInteger.GreatestCommonDivisor(x, y), denominator);
            return new Vertex(x / common, y / common, denominator / common);
        }

        public int CompareTo(Vertex other)
        {
            var xOrder = CompareFractions(X, Denominator, other.X, other.Denominator);
            return xOrder != 0 ? xOrder : CompareY(other);
        }

        internal int CompareY(Vertex other) => CompareFractions(Y, Denominator, other.Y, other.Denominator);

        internal Bounds GetBounds()
        {
            if (Denominator.IsOne)
                return new Bounds((long)X, (long)Y, (long)X, (long)Y);

            return new Bounds(FloorFraction(X, Denominator), FloorFraction(Y, Denominator),
                -FloorFraction(-X, Denominator), -FloorFraction(-Y, Denominator));
        }

        internal Point ToLocalPoint(double scale) =>
            new((double)X / (double)Denominator / scale, (double)Y / (double)Denominator / scale);
    }

    private readonly record struct GridPoint(long X, long Y) : IComparable<GridPoint>
    {
        public int CompareTo(GridPoint other)
        {
            var order = X.CompareTo(other.X);
            return order != 0 ? order : Y.CompareTo(other.Y);
        }

        public static GridPoint operator -(GridPoint point) => new(-point.X, -point.Y);

        public static GridPoint operator -(GridPoint a, GridPoint b) => new(a.X - b.X, a.Y - b.Y);
    }

    private readonly record struct CoordinateFrame(Point Origin, double Scale)
    {
        internal static CoordinateFrame Create(IReadOnlyList<Point[]> first, IReadOnlyList<Point[]> second)
        {
            var minX = double.PositiveInfinity;
            var minY = double.PositiveInfinity;
            var maxX = double.NegativeInfinity;
            var maxY = double.NegativeInfinity;
            Include(first);
            Include(second);
            if (double.IsPositiveInfinity(minX))
                return new CoordinateFrame(default, 1);

            var x = minX / 2 + maxX / 2;
            var y = minY / 2 + maxY / 2;
            var extent = Math.Max(Math.Max(Math.Abs(minX - x), Math.Abs(maxX - x)),
                Math.Max(Math.Abs(minY - y), Math.Abs(maxY - y)));
            if (!double.IsFinite(extent) || extent > 1e14)
                throw new ArgumentOutOfRangeException(nameof(first), "Geometry polygon extent exceeds the supported clipping range.");

            // Bound working coordinates so products and differences of input edge
            // vectors fit in Int128. Retain up to eight decimal places near the origin.
            var precision = Math.Clamp((int)Math.Floor(14 - Math.Log10(Math.Max(extent, 1))), 0, 8);
            return new CoordinateFrame(new Point(x, y), Math.Pow(10, precision));

            void Include(IReadOnlyList<Point[]> contours)
            {
                foreach (var contour in contours)
                foreach (var point in contour)
                {
                    if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
                        throw new ArgumentException("Geometry polygon coordinates must be finite.");
                    minX = Math.Min(minX, point.X);
                    minY = Math.Min(minY, point.Y);
                    maxX = Math.Max(maxX, point.X);
                    maxY = Math.Max(maxY, point.Y);
                }
            }
        }

        internal GridPoint Snap(Point point) => new(
            (long)Math.Round((point.X - Origin.X) * Scale, MidpointRounding.AwayFromZero),
            (long)Math.Round((point.Y - Origin.Y) * Scale, MidpointRounding.AwayFromZero));
    }

    private sealed class InputEdge(GridPoint start, GridPoint end, int startVertex, int endVertex, Winding delta)
    {
        internal GridPoint Start { get; } = start;
        internal GridPoint End { get; } = end;
        internal GridPoint Direction { get; } = end - start;
        internal Bounds Bounds { get; } = new(start.X, Math.Min(start.Y, end.Y), end.X, Math.Max(start.Y, end.Y));
        internal int StartVertex { get; } = startVertex;
        internal int EndVertex { get; } = endVertex;
        internal Winding Delta { get; } = delta;
        internal List<int>? Splits { get; private set; }

        internal void SplitAt(int vertex)
        {
            if (vertex != StartVertex && vertex != EndVertex)
                (Splits ??= [StartVertex, EndVertex]).Add(vertex);
        }

        internal void SplitAtEndpoint(GridPoint point, int vertex)
        {
            if (Start.CompareTo(point) < 0 && End.CompareTo(point) > 0)
                SplitAt(vertex);
        }
    }

    private readonly record struct Bounds(long Left, long Top, long Right, long Bottom)
    {
        internal bool Overlaps(Bounds other) =>
            Left <= other.Right && other.Left <= Right && Top <= other.Bottom && other.Top <= Bottom;

        internal static Bounds Union(Bounds a, Bounds b) =>
            new(Math.Min(a.Left, b.Left), Math.Min(a.Top, b.Top), Math.Max(a.Right, b.Right), Math.Max(a.Bottom, b.Bottom));
    }

    private sealed record BoundsNode(Bounds Bounds, int Start, int Count, BoundsNode? Left = null, BoundsNode? Right = null);

    private sealed class BoundsIndex
    {
        internal int[] Order { get; }
        internal BoundsNode Root { get; }

        internal BoundsIndex(Bounds[] bounds)
        {
            Order = Enumerable.Range(0, bounds.Length).ToArray();
            var byX = Comparer<int>.Create((a, b) =>
                (bounds[a].Left + bounds[a].Right).CompareTo(bounds[b].Left + bounds[b].Right));
            var byY = Comparer<int>.Create((a, b) =>
                (bounds[a].Top + bounds[a].Bottom).CompareTo(bounds[b].Top + bounds[b].Bottom));
            Root = Build(0, bounds.Length);

            BoundsNode Build(int start, int count)
            {
                var box = bounds[Order[start]];
                for (var slot = start + 1; slot < start + count; slot++)
                    box = Bounds.Union(box, bounds[Order[slot]]);

                if (count <= 8)
                    return new BoundsNode(box, start, count);

                var comparer = box.Right - box.Left >= box.Bottom - box.Top ? byX : byY;
                Array.Sort(Order, start, count, comparer);
                var split = count / 2;
                return new BoundsNode(box, start, count, Build(start, split), Build(start + split, count - split));
            }
        }
    }
}
