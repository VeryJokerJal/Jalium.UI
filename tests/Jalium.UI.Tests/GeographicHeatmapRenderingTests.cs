using System.Reflection;
using System.Runtime.CompilerServices;
using Jalium.UI.Controls;
using Jalium.UI.Interop;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class GeographicHeatmapRenderingTests : IDisposable
{
    public GeographicHeatmapRenderingTests() => ScrollBarTemplateTestHelper.Register();
    public void Dispose() => ScrollBarTemplateTestHelper.Reset();

    [Fact]
    public void PointEditsRefreshTheNativeImageAndCacheVersion()
    {
        using var context = RenderContext.GetOrCreateCurrent(RenderBackend.Software);
        var points = new HeatPointCollection { new(0, 0) };
        var map = CreateMap(points);
        var surface = DocumentRenderingTestHelper.Descendants<GeographicHeatmapView>(map).Single();
        byte[] Paint() => DocumentRenderingTestHelper.Capture(context, surface, 160, 100);
        var initial = Paint();
        Assert.True(DocumentRenderingTestHelper.HasInk(initial));
        var firstImage = Field(map, "_cachedHeatmapImage");
        var version = (int)Field(map, "_pointsVersion")!;
        Assert.Equal(version, Field(map, "_cachedPointsVersion"));
        Assert.Equal(initial, Paint());
        Assert.Same(firstImage, Field(map, "_cachedHeatmapImage"));

        points.Add(new HeatPoint(6, 6));
        Assert.Equal(version + 1, Field(map, "_pointsVersion"));
        Assert.Equal(version, Field(map, "_cachedPointsVersion"));
        var added = Paint();
        Assert.False(initial.AsSpan().SequenceEqual(added));
        Assert.Equal(version + 1, Field(map, "_cachedPointsVersion"));
        Assert.NotSame(firstImage, Field(map, "_cachedHeatmapImage"));

        points[1] = new HeatPoint(-6, 6);
        var replaced = Paint();
        Assert.False(added.AsSpan().SequenceEqual(replaced));
        points.RemoveAt(1);
        Assert.Equal(initial, Paint());
        points.Clear();
        Assert.False(DocumentRenderingTestHelper.HasInk(Paint()));
        points.Add(new HeatPoint(-6, -6));
        var restored = Paint();
        Assert.True(DocumentRenderingTestHelper.HasInk(restored));
        Assert.False(initial.AsSpan().SequenceEqual(restored));
        Assert.Equal(Field(map, "_pointsVersion"), Field(map, "_cachedPointsVersion"));
    }

    [Fact]
    public void ReplacingPointsDetachesOldCollectionsWithoutDuplicatingNotifications()
    {
        using var context = RenderContext.GetOrCreateCurrent(RenderBackend.Software);
        var first = new HeatPointCollection { new(0, 0) };
        var second = new HeatPointCollection { new(5, 5) };
        var map = CreateMap(first);
        var surface = DocumentRenderingTestHelper.Descendants<GeographicHeatmapView>(map).Single();
        for (var round = 0; round < 4; ++round) { map.Points = second; map.Points = first; }
        map.Points = second;
        var current = DocumentRenderingTestHelper.Capture(context, surface, 160, 100);
        var image = Field(map, "_cachedHeatmapImage");
        var version = (int)Field(map, "_pointsVersion")!;
        first.Add(new HeatPoint(-5, -5));
        Assert.Equal(version, Field(map, "_pointsVersion"));
        Assert.Equal(current, DocumentRenderingTestHelper.Capture(context, surface, 160, 100));
        Assert.Same(image, Field(map, "_cachedHeatmapImage"));

        second.Add(new HeatPoint(-5, -5));
        Assert.Equal(version + 1, Field(map, "_pointsVersion"));
        var updated = DocumentRenderingTestHelper.Capture(context, surface, 160, 100);
        Assert.False(current.AsSpan().SequenceEqual(updated));
        map.ClearValue(GeographicHeatmap.PointsProperty);
        version = (int)Field(map, "_pointsVersion")!;
        second.Clear();
        Assert.Equal(version, Field(map, "_pointsVersion"));
    }

    [Fact]
    public void ALongLivedPointCollectionDoesNotKeepItsRetiredOwnerAlive()
    {
        var points = new HeatPointCollection { new(0, 0) };
        var owner = ObserveOwner(points);
        for (var round = 0; round < 3; ++round)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.False(owner.TryGetTarget(out _));
        points.Add(new HeatPoint(1, 1));
        GC.KeepAlive(points);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<GeographicHeatmap> ObserveOwner(HeatPointCollection points) =>
        new(new GeographicHeatmap { Points = points });

    private static GeographicHeatmap CreateMap(HeatPointCollection points)
    {
        var map = new GeographicHeatmap
        {
            Points = points, Bounds = new Rect(-10, -10, 20, 20),
            Radius = 12, RenderScale = 1, HeatmapOpacity = 1, ShowLegend = false,
            Width = 160, Height = 100
        };
        DocumentRenderingTestHelper.Layout(map, 160, 100);
        return map;
    }

    private static object? Field(GeographicHeatmap map, string name) =>
        typeof(GeographicHeatmap).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(map);
}
