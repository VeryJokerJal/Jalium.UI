namespace Jalium.UI.Media;

/// <summary>Builds the planar arrangement of two sets of closed polygon contours.</summary>
internal sealed partial class PolygonClipping
{
    private readonly CoordinateFrame _frame;
    private readonly Vertex[] _vertices;
    private readonly Fragment[] _fragments;
    private readonly int[] _nextEdge;
    private readonly int[] _edgeFace;
    private readonly Coverage[] _faces;

    internal PolygonClipping(
        IReadOnlyList<Point[]> first, FillRule firstRule,
        IReadOnlyList<Point[]> second, FillRule secondRule)
    {
        _frame = CoordinateFrame.Create(first, second);
        (_vertices, _fragments) = SplitContours(first, second, _frame);
        var outgoing = OrderOutgoingEdges();
        _nextEdge = ConnectFaceEdges(outgoing);
        _edgeFace = new int[_nextEdge.Length];
        var faceStarts = TraceFaces();
        _faces = ClassifyFaces(faceStarts, outgoing, firstRule, secondRule);
    }

    internal Point Origin => _frame.Origin;

    internal List<Point[]> GetContours(GeometryCombineMode mode)
    {
        Func<Coverage, bool> include = mode switch
        {
            GeometryCombineMode.Union => static coverage => coverage != Coverage.Neither,
            GeometryCombineMode.Intersect => static coverage => coverage == Coverage.Both,
            GeometryCombineMode.Exclude => static coverage => coverage == Coverage.First,
            GeometryCombineMode.Xor => static coverage => coverage is Coverage.First or Coverage.Second,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        var filled = new bool[_faces.Length];
        for (var face = 0; face < filled.Length; face++)
            filled[face] = include(_faces[face]);

        var boundary = new bool[_nextEdge.Length];
        for (var edge = 0; edge < boundary.Length; edge++)
            boundary[edge] = filled[_edgeFace[edge]] && !filled[_edgeFace[edge ^ 1]];

        var contours = new List<Point[]>();
        var visited = new bool[boundary.Length];
        for (var start = 0; start < boundary.Length; start++)
        {
            if (!boundary[start] || visited[start])
                continue;

            var contour = new List<Point>();
            var edge = start;
            do
            {
                visited[edge] = true;
                contour.Add(_vertices[StartOf(edge)].ToLocalPoint(_frame.Scale));
                edge = _nextEdge[edge];

                // An interior edge can separate two selected faces. Continue around the
                // vertex until the selected region meets its exterior.
                while (!boundary[edge])
                    edge = _nextEdge[edge ^ 1];
            }
            while (edge != start);

            contours.Add(contour.ToArray());
        }
        return contours;
    }

    internal IntersectionDetail Relate()
    {
        if (!Array.Exists(_faces, face => face == Coverage.Both))
            return IntersectionDetail.Empty;
        if (!Array.Exists(_faces, face => face == Coverage.Second))
            return IntersectionDetail.FullyContains;
        if (!Array.Exists(_faces, face => face == Coverage.First))
            return IntersectionDetail.FullyInside;
        return IntersectionDetail.Intersects;
    }

    private List<int>?[] OrderOutgoingEdges()
    {
        var outgoing = new List<int>?[_vertices.Length];
        for (var index = 0; index < _fragments.Length; index++)
        {
            var fragment = _fragments[index];
            (outgoing[fragment.Start] ??= []).Add(index * 2);
            (outgoing[fragment.End] ??= []).Add(index * 2 + 1);
        }

        foreach (var edges in outgoing)
            edges?.Sort(CompareDirections);
        return outgoing;
    }

    private int[] ConnectFaceEdges(List<int>?[] outgoing)
    {
        var next = new int[_fragments.Length * 2];
        foreach (var edges in outgoing)
        {
            if (edges is null)
                continue;

            // The outgoing rays are counterclockwise. The predecessor of the
            // reverse edge continues along the same face on the left.
            var previous = edges[^1];
            foreach (var edge in edges)
            {
                next[edge ^ 1] = previous;
                previous = edge;
            }
        }
        return next;
    }

    private List<int> TraceFaces()
    {
        Array.Fill(_edgeFace, -1);
        var faces = new List<int>();
        for (var start = 0; start < _edgeFace.Length; start++)
        {
            if (_edgeFace[start] >= 0)
                continue;

            var edge = start;
            do
            {
                _edgeFace[edge] = faces.Count;
                edge = _nextEdge[edge];
            }
            while (edge != start);
            faces.Add(start);
        }
        return faces;
    }

    private Coverage[] ClassifyFaces(List<int> faceStarts, List<int>?[] outgoing, FillRule firstRule, FillRule secondRule)
    {
        var coverage = new Coverage[faceStarts.Count];
        Array.Fill(coverage, Coverage.Unknown);
        var windings = new Winding[faceStarts.Count];
        var pending = new Queue<int>();
        BoundsIndex? index = null;
        var haveComponent = false;

        foreach (var vertex in Enumerable.Range(0, _vertices.Length)
                     .Where(vertex => outgoing[vertex] is not null)
                     .OrderBy(vertex => _vertices[vertex]))
        {
            var edges = outgoing[vertex]!;
            if (coverage[_edgeFace[edges[0]]] != Coverage.Unknown)
                continue;

            // This is the component's leftmost vertex. Its sector facing left is
            // exterior to this component, and can still be inside an earlier one.
            var seedEdge = edges[^1];
            foreach (var edge in edges)
            {
                if (!IsUpperHalf(DirectionOf(edge)))
                    break;
                seedEdge = edge;
            }

            var seedWinding = default(Winding);
            if (haveComponent)
            {
                index ??= new BoundsIndex(_fragments.Select(fragment =>
                    Bounds.Union(_vertices[fragment.Start].GetBounds(), _vertices[fragment.End].GetBounds())).ToArray());
                seedWinding = WindingToLeft(_vertices[vertex], index, windings);
            }
            haveComponent = true;
            Assign(_edgeFace[seedEdge], seedWinding);

            while (pending.TryDequeue(out var face))
            {
                var start = faceStarts[face];
                var edge = start;
                do
                {
                    var opposite = _edgeFace[edge ^ 1];
                    if (coverage[opposite] == Coverage.Unknown)
                        Assign(opposite, windings[face] - WindingAcross(edge));
                    edge = _nextEdge[edge];
                }
                while (edge != start);
            }
        }
        return coverage;

        void Assign(int face, Winding winding)
        {
            windings[face] = winding;
            var firstFilled = IsFilled(winding.First, firstRule);
            var secondFilled = IsFilled(winding.Second, secondRule);
            coverage[face] = (firstFilled ? Coverage.First : Coverage.Neither) |
                             (secondFilled ? Coverage.Second : Coverage.Neither);
            pending.Enqueue(face);
        }
    }

    private static bool IsFilled(int winding, FillRule rule) =>
        rule == FillRule.EvenOdd ? (winding & 1) != 0 : winding != 0;

    private int StartOf(int edge) => (edge & 1) == 0 ? _fragments[edge / 2].Start : _fragments[edge / 2].End;

    private GridPoint DirectionOf(int edge) =>
        (edge & 1) == 0 ? _fragments[edge / 2].Direction : -_fragments[edge / 2].Direction;

    private Winding WindingAcross(int edge) =>
        (edge & 1) == 0 ? _fragments[edge / 2].Delta : -_fragments[edge / 2].Delta;

    private int CompareDirections(int first, int second)
    {
        var a = DirectionOf(first);
        var b = DirectionOf(second);
        var aUpper = IsUpperHalf(a);
        if (aUpper != IsUpperHalf(b))
            return aUpper ? -1 : 1;
        return Int128.Sign(Cross(b, a));
    }

    private static bool IsUpperHalf(GridPoint direction) => direction.Y > 0 || direction.Y == 0 && direction.X > 0;

    private enum Coverage : byte
    {
        Neither = 0,
        First = 1,
        Second = 2,
        Both = First | Second,
        Unknown = byte.MaxValue
    }

    private readonly record struct Winding(int First, int Second)
    {
        internal bool IsZero => First == 0 && Second == 0;

        public static Winding operator +(Winding a, Winding b) => new(a.First + b.First, a.Second + b.Second);

        public static Winding operator -(Winding a, Winding b) => new(a.First - b.First, a.Second - b.Second);

        public static Winding operator -(Winding winding) => new(-winding.First, -winding.Second);
    }

    private readonly record struct Fragment(int Start, int End, GridPoint Origin, GridPoint Direction, Winding Delta);
}
