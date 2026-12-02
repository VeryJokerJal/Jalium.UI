using Jalium.UI.Controls.Virtualization;
using System.Reflection;

namespace Jalium.UI.Tests;

/// <summary>
/// Validates ItemHeightIndex, in particular that the incremental estimate-drift path in
/// SetMeasuredHeight (which replaced a full O(itemCount) RebuildBlockSums) stays numerically
/// consistent with the ground-truth "offset = sum of resolved heights" invariant.
/// </summary>
public class ItemHeightIndexTests
{
    [Fact]
    public void SetMeasuredHeight_IncrementalEstimateDrift_OffsetsMatchResolvedHeights()
    {
        const int count = 3000; // spans ~24 blocks of 128
        var index = new ItemHeightIndex(28d);
        index.Reset(count, 28d);

        var measured = new Dictionary<int, double>();
        // Measure a scattered subset with heights well above the 28 seed, so the running
        // average drifts past 0.5px repeatedly and exercises the incremental estimate-change
        // path (the one that used to do a full O(itemCount) rebuild on every drift).
        for (int i = 0; i < count; i += 5)
        {
            double h = 40 + (i % 4) * 5; // 40 / 45 / 50 / 55
            index.SetMeasuredHeight(i, h);
            measured[i] = h;
        }

        // The estimate must have moved off the seed, proving the drift path was taken.
        Assert.True(index.EstimatedHeight > 35,
            $"estimate did not converge upward: {index.EstimatedHeight}");

        double estimate = index.EstimatedHeight;
        double Resolved(int i) => measured.TryGetValue(i, out var h) ? h : estimate;

        // Ground-truth prefix offsets: measured rows use their height, others the estimate.
        var expected = new double[count + 1];
        for (int i = 0; i < count; i++)
        {
            expected[i + 1] = expected[i] + Resolved(i);
        }

        for (int i = 0; i <= count; i++)
        {
            Assert.True(Math.Abs(expected[i] - index.GetOffsetForIndex(i)) < 1.0,
                $"offset[{i}] expected {expected[i]:F2}, got {index.GetOffsetForIndex(i):F2}");
        }

        Assert.True(Math.Abs(expected[count] - index.TotalHeight) < 1.0,
            $"total expected {expected[count]:F2}, got {index.TotalHeight:F2}");
    }

    [Fact]
    public void DelayingEstimateChangesKeepsTheMeasuredWindowStartStable()
    {
        var index = new ItemHeightIndex(28d);
        index.Reset(300, 28d);
        for (int i = 0; i < 8; i++)
            index.SetMeasuredHeight(i, 28d);

        const int firstRow = 130;
        var start = index.GetOffsetForIndex(firstRow);
        index.SetMeasuredHeight(firstRow, 100d, updateEstimate: false);

        Assert.Equal(28d, index.EstimatedHeight);
        Assert.Equal(start, index.GetOffsetForIndex(firstRow));
        Assert.Equal(start + 100d, index.GetOffsetForIndex(firstRow + 1));
        Assert.Equal(300 * 28d + 72d, index.TotalHeight);

        index.SetMeasuredHeight(firstRow, 100d);

        Assert.Equal(36d, index.EstimatedHeight);
        Assert.Equal(8 * 28d + (firstRow - 8) * 36d, index.GetOffsetForIndex(firstRow));
    }

    [Fact]
    public void GetIndexAtOffset_RoundTripsWithOffsets()
    {
        const int count = 2000;
        var index = new ItemHeightIndex(28d);
        index.Reset(count, 28d);

        for (int i = 0; i < count; i += 3)
        {
            index.SetMeasuredHeight(i, 50d);
        }

        for (int i = 0; i < count; i += 91)
        {
            var offset = index.GetOffsetForIndex(i);
            // A point just inside row i must map back to index i.
            var found = index.GetIndexAtOffset(offset + 0.1);
            Assert.Equal(i, found);
        }
    }

    [Fact]
    public void BlockLookupsReflectChangesBeforeAndAfterAPartialLookup()
    {
        const int count = 900;
        var index = new ItemHeightIndex(28d);
        index.Reset(count, 28d);

        index.SetMeasuredHeight(5, 36d);
        index.SetMeasuredHeight(132, 36d);
        index.SetMeasuredHeight(385, 29d);
        Assert.Equal(150 * 28d + 16d, index.GetOffsetForIndex(150));

        index.SetMeasuredHeight(386, 40d);
        Assert.Equal(512, index.GetIndexAtOffset(512 * 28d + 29d));
        Assert.Equal(512 * 28d + 29d, index.GetOffsetForIndex(512));

        index.SetMeasuredHeight(8, 28.25d);
        Assert.Equal(count * 28d + 29.25d, index.TotalHeight);
        Assert.Equal(384 * 28d + 16.25d, index.GetOffsetForIndex(384));
        Assert.Equal(count - 1, index.GetIndexAtOffset(index.TotalHeight - 0.5d));
    }

    [Fact]
    public void RemeasuringAnUnchangedRowRefreshesTheEstimateAfterRemoval()
    {
        var index = new ItemHeightIndex(28d);
        index.Reset(512, 28d);
        for (int i = 0; i < 16; i++)
        {
            index.SetMeasuredHeight(i, i < 8 ? 40d : 100d);
        }

        index.RemoveRange(8, 8);
        Assert.True(index.EstimatedHeight > 40d);
        index.SetMeasuredHeight(0, 40d);

        Assert.Equal(40d, index.EstimatedHeight);
        Assert.Equal(400 * 40d, index.GetOffsetForIndex(400));
        Assert.Equal(400, index.GetIndexAtOffset(400 * 40d));
    }

    [Fact]
    public void ConsecutiveOffsetsTrackCorrectionsAndEstimateChanges()
    {
        var index = new ItemHeightIndex(28);
        index.Reset(512, 28);
        var cursor = new ItemHeightIndex.OffsetCursor();

        Assert.Equal(192 * 28d, index.GetOffsetForIndex(192, ref cursor));
        Assert.Equal(193 * 28d, index.GetOffsetForIndex(193, ref cursor));
        index.SetMeasuredHeight(170, 34, updateEstimate: false);
        index.SetMeasuredHeight(12, 30, updateEstimate: false);
        Assert.Equal(194 * 28d + 8, index.GetOffsetForIndex(194, ref cursor));

        // These later rows change the estimate used by the cached prefix.
        for (int i = 220; i < 229; i++)
            index.SetMeasuredHeight(i, 40);
        Assert.NotEqual(28, index.EstimatedHeight);
        Assert.Equal(193 * index.EstimatedHeight + 34 + 30, index.GetOffsetForIndex(195, ref cursor));

        index.MoveRange(170, 280, 1);
        Assert.Equal(195 * index.EstimatedHeight + 30, index.GetOffsetForIndex(196, ref cursor));
        index.Reset(512, 32);
        Assert.Equal(197 * 32d, index.GetOffsetForIndex(197, ref cursor));
    }

    [Fact]
    public void GetOffsetAfterMeasuredItem_MatchesLookupAcrossEstimateChangesAndBlockBoundaries()
    {
        const int count = 266;
        const int start = 119;
        var index = new ItemHeightIndex(28d);
        index.Reset(count, 28d);
        var offset = index.GetOffsetForIndex(start);
        var estimateChanged = false;

        for (int i = start; i < count; i++)
        {
            var previousEstimate = index.EstimatedHeight;
            index.SetMeasuredHeight(i, 50 + (i % 5) * 0.37);

            offset = index.GetOffsetAfterMeasuredItem(i, offset, previousEstimate);
            Assert.Equal(index.GetOffsetForIndex(i + 1), offset);
            estimateChanged |= previousEstimate != index.EstimatedHeight;
        }

        Assert.True(estimateChanged);
    }

    [Fact]
    public void AllRowsMeasuredUniform_GivesExactOffsetsAndConvergedEstimate()
    {
        const int count = 1000;
        const double h = 40d;
        var index = new ItemHeightIndex(28d);
        index.Reset(count, 28d);

        for (int i = 0; i < count; i++)
        {
            index.SetMeasuredHeight(i, h);
        }

        Assert.True(Math.Abs(count * h - index.TotalHeight) < 1.0);
        Assert.True(Math.Abs(500 * h - index.GetOffsetForIndex(500)) < 1.0);
        // With every row the same height, the estimate converges to that height.
        Assert.Equal(h, index.EstimatedHeight, precision: 3);
    }

    [Fact]
    public void SetMeasuredHeight_ThenRemeasureSameHeight_IsStable()
    {
        const int count = 600;
        var index = new ItemHeightIndex(28d);
        index.Reset(count, 28d);

        for (int i = 0; i < count; i++)
        {
            index.SetMeasuredHeight(i, 32d);
        }

        var totalBefore = index.TotalHeight;
        var offsetBefore = index.GetOffsetForIndex(300);

        // Re-measuring already-measured rows to the same height must not drift state.
        for (int i = 0; i < count; i++)
        {
            index.SetMeasuredHeight(i, 32d);
        }

        Assert.Equal(totalBefore, index.TotalHeight, precision: 3);
        Assert.Equal(offsetBefore, index.GetOffsetForIndex(300), precision: 3);
    }

    [Fact]
    public void ResetSameCountReusesBuffersAndClearsMeasurements()
    {
        const int count = 1024;
        var index = new ItemHeightIndex(28d);
        index.Reset(count, 28d);

        var measuredHeights = GetBuffer<float>(index, "_measuredHeights");
        var blockSums = GetBuffer<double>(index, "_blockSums");
        var blockPrefixes = GetBuffer<double>(index, "_blockPrefixes");
        var blockUnmeasured = GetBuffer<int>(index, "_blockUnmeasured");

        index.SetMeasuredHeight(17, 72d);
        index.Reset(count, 32d);

        Assert.Same(measuredHeights, GetBuffer<float>(index, "_measuredHeights"));
        Assert.Same(blockSums, GetBuffer<double>(index, "_blockSums"));
        Assert.Same(blockPrefixes, GetBuffer<double>(index, "_blockPrefixes"));
        Assert.Same(blockUnmeasured, GetBuffer<int>(index, "_blockUnmeasured"));
        Assert.Equal(32d, index.GetHeightAt(17));
        Assert.Equal(count * 32d, index.TotalHeight);
        Assert.Equal(17 * 32d, index.GetOffsetForIndex(17));
    }

    private static T[] GetBuffer<T>(ItemHeightIndex index, string fieldName) =>
        (T[])typeof(ItemHeightIndex)
            .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(index)!;
}
