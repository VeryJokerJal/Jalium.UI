namespace Jalium.UI.Controls.Virtualization;

/// <summary>
/// Stores measured item heights and provides fast offset/index conversion.
/// </summary>
internal sealed class ItemHeightIndex
{
    private const int BlockSize = 128;
    private const float MinHeight = 1f;
    private const float MaxHeight = float.MaxValue;

    // Per-item heights stay float to keep a million-entry index at four megabytes.
    // Expanded tree branches can be taller than4096 pixels; preserve their actual height
    // instead of silently shortening the scroll extent. Prefix sums remain double.
    private float[] _measuredHeights = [];

    // Cumulative arrays MUST be double. On a million-row list the running offsets reach tens of
    // millions of pixels, where float (24-bit mantissa) only resolves integers to ~16.7M and
    // quantizes values near 40M to multiples of 4px. Sub-pixel — and even few-pixel — per-item
    // corrections then get rounded away while propagating through the prefix sums, and the loss
    // accumulates across a 128-item block into a several-hundred-pixel block-boundary gap
    // (rows appear with a large blank band between them, or blank space below the last row).
    // double keeps these sums exact across the full 10,000,000-row range.
    private double[] _blockSums = [];
    private double[] _blockPrefixes = [0d];
    private int _blockPrefixesValidThrough;
    private long _offsetVersion;

    // A cursor belongs to one traversal of this index. A reentrant layout
    // callback can still change measured heights between two lookups.
    internal struct OffsetCursor
    {
        internal int Index;
        internal double Offset;
        internal long Version;
    }

    // Per-block count of still-unmeasured items. Lets an estimate change be applied to the
    // unmeasured items incrementally across blocks (O(blocks)) instead of rebuilding the whole
    // index (O(itemCount)). Maintained alongside _blockSums (rebuilt together, decremented when
    // an item becomes measured).
    private int[] _blockUnmeasured = [];
    private int _count;
    private float _estimatedHeight;
    private int _measuredCount;
    private double _measuredTotal;
    private double _totalHeight;
    private bool _estimateNeedsRecheck;

    public ItemHeightIndex(double estimatedHeight = 28d)
    {
        _estimatedHeight = CoerceHeight(estimatedHeight);
    }

    public int Count => _count;

    public double EstimatedHeight => _estimatedHeight;

    public double TotalHeight => _totalHeight;

    public void Reset(int count, double estimatedHeight)
    {
        _offsetVersion++;
        _estimatedHeight = CoerceHeight(estimatedHeight);
        _count = Math.Max(0, count);
        _estimateNeedsRecheck = false;

        if (_count == 0)
        {
            _measuredHeights = [];
            _blockSums = [];
            _blockPrefixes = [0d];
            _blockPrefixesValidThrough = 0;
            _blockUnmeasured = [];
            _measuredCount = 0;
            _measuredTotal = 0;
            _totalHeight = 0;
            return;
        }

        if (_measuredHeights.Length != _count)
        {
            _measuredHeights = new float[_count];
        }
        else if (_measuredCount > 0)
        {
            // A reset discards measurements, but repeated pre-layout resets have no
            // measured entries and can skip touching the million-item buffer entirely.
            Array.Clear(_measuredHeights);
        }

        _measuredCount = 0;
        _measuredTotal = 0;
        InitializeUnmeasuredBlockSums();
    }

    public void EnsureCount(int count)
    {
        count = Math.Max(0, count);
        if (count == _count)
        {
            return;
        }

        if (_count == 0)
        {
            Reset(count, _estimatedHeight);
            return;
        }

        var newHeights = new float[count];
        var copyCount = Math.Min(_count, count);
        if (copyCount > 0)
        {
            Array.Copy(_measuredHeights, newHeights, copyCount);
        }

        _measuredHeights = newHeights;
        _count = count;
        RebuildBlockSums();
    }

    public void InsertRange(int index, int count)
    {
        if (count <= 0)
        {
            return;
        }

        index = Math.Clamp(index, 0, _count);
        var newHeights = new float[_count + count];
        if (index > 0)
        {
            Array.Copy(_measuredHeights, 0, newHeights, 0, index);
        }

        if (index < _count)
        {
            Array.Copy(_measuredHeights, index, newHeights, index + count, _count - index);
        }

        _measuredHeights = newHeights;
        _count += count;
        RebuildBlockSums();
    }

    public void RemoveRange(int index, int count)
    {
        if (_count == 0 || count <= 0)
        {
            return;
        }

        index = Math.Clamp(index, 0, _count - 1);
        count = Math.Min(count, _count - index);
        if (count <= 0)
        {
            return;
        }

        var newCount = _count - count;
        if (newCount == 0)
        {
            Reset(0, _estimatedHeight);
            return;
        }

        var newHeights = new float[newCount];
        if (index > 0)
        {
            Array.Copy(_measuredHeights, 0, newHeights, 0, index);
        }

        var tailCount = _count - (index + count);
        if (tailCount > 0)
        {
            Array.Copy(_measuredHeights, index + count, newHeights, index, tailCount);
        }

        _measuredHeights = newHeights;
        _count = newCount;
        RebuildBlockSums();
    }

    public void MoveRange(int oldIndex, int newIndex, int count)
    {
        if (count <= 0 || _count == 0)
        {
            return;
        }

        oldIndex = Math.Clamp(oldIndex, 0, _count - 1);
        count = Math.Min(count, _count - oldIndex);
        if (count <= 0)
        {
            return;
        }

        newIndex = Math.Clamp(newIndex, 0, _count - count);
        if (newIndex == oldIndex)
        {
            return;
        }

        var moved = new float[count];
        Array.Copy(_measuredHeights, oldIndex, moved, 0, count);

        if (oldIndex < newIndex)
        {
            Array.Copy(_measuredHeights, oldIndex + count, _measuredHeights, oldIndex, newIndex - oldIndex);
        }
        else
        {
            Array.Copy(_measuredHeights, newIndex, _measuredHeights, newIndex + count, oldIndex - newIndex);
        }

        Array.Copy(moved, 0, _measuredHeights, newIndex, count);
        RebuildBlockSums();
    }

    public void SetMeasuredHeight(int index, double height, bool updateEstimate = true)
    {
        if (index < 0 || index >= _count)
        {
            return;
        }

        var newHeight = CoerceHeight(height);
        var oldMeasured = _measuredHeights[index];
        if (newHeight == oldMeasured && (!_estimateNeedsRecheck || !updateEstimate))
        {
            return;
        }

        var wasUnmeasured = oldMeasured <= 0;
        var oldResolved = wasUnmeasured ? _estimatedHeight : oldMeasured;

        if (!wasUnmeasured)
        {
            _measuredTotal += newHeight - oldMeasured;
        }
        else
        {
            _measuredCount++;
            _measuredTotal += newHeight;
        }

        _measuredHeights[index] = newHeight;

        var block = index / BlockSize;
        if (block < 0 || block >= _blockSums.Length || _blockUnmeasured.Length != _blockSums.Length)
        {
            // Structure desynced (shouldn't happen) — rebuild defensively.
            RebuildBlockSums();
            return;
        }

        // This item just became measured: drop it from its block's unmeasured count so a
        // subsequent estimate change is no longer applied to it.
        if (wasUnmeasured && _blockUnmeasured[block] > 0)
        {
            _blockUnmeasured[block]--;
        }

        var candidate = updateEstimate && _measuredCount > 0
            ? CoerceHeight((float)(_measuredTotal / _measuredCount))
            : _estimatedHeight;
        _estimateNeedsRecheck = !updateEstimate;

        // When the running average drifts materially from the estimate, retarget it so unknown
        // items converge quickly — but apply the change to the still-unmeasured items
        // INCREMENTALLY across blocks (O(blocks)), instead of rebuilding the whole index from
        // _measuredHeights (O(itemCount)). The full rebuild was an O(itemCount) cliff that fired
        // repeatedly during convergence — pathological on huge lists (e.g. 1,000,000 rows),
        // showing up as multi-millisecond layout spikes while scrolling. Both this item's own
        // height delta and the estimate delta are folded into the block sums, then prefixes and
        // total are recomputed once (O(blocks)).
        if (_measuredCount >= 8 && Math.Abs(candidate - _estimatedHeight) > 0.5f)
        {
            _offsetVersion++;
            double itemDelta = newHeight - oldResolved;
            if (itemDelta != 0d)
            {
                _blockSums[block] += itemDelta;
            }

            double estimateDelta = candidate - _estimatedHeight;
            _estimatedHeight = candidate;
            double total = 0d;
            for (int b = 0; b < _blockSums.Length; b++)
            {
                _blockPrefixes[b] = total;
                var unmeasured = _blockUnmeasured[b];
                if (unmeasured > 0)
                {
                    _blockSums[b] += estimateDelta * unmeasured;
                }
                total += _blockSums[b];
            }

            _blockPrefixes[_blockSums.Length] = total;
            _blockPrefixesValidThrough = _blockSums.Length;
            _totalHeight = total;
            return;
        }

        // No estimate change — propagate just this item's height delta.
        double delta = newHeight - oldResolved;
        if (Math.Abs(delta) <= double.Epsilon)
        {
            return;
        }

        _blockSums[block] += delta;
        _offsetVersion++;
        // Several rows may be measured in this block before a lookup needs
        // the next prefix. Invalidate the suffix once and rebuild it on demand.
        _blockPrefixesValidThrough = Math.Min(_blockPrefixesValidThrough, block);
        _totalHeight += delta;
    }

    public double GetHeightAt(int index)
    {
        if (index < 0 || index >= _count)
        {
            return _estimatedHeight;
        }

        var measured = _measuredHeights[index];
        return measured > 0 ? measured : _estimatedHeight;
    }

    public double GetOffsetForIndex(int index)
    {
        if (_count == 0 || index <= 0)
        {
            return 0;
        }

        if (index >= _count)
        {
            return _totalHeight;
        }

        var block = index / BlockSize;
        UpdateBlockPrefixesThrough(block);
        var offset = _blockPrefixes[block];
        var blockStart = block * BlockSize;
        for (int i = blockStart; i < index; i++)
        {
            var measured = _measuredHeights[i];
            offset += measured > 0 ? measured : _estimatedHeight;
        }

        return offset;
    }

    public double GetOffsetForIndex(int index, ref OffsetCursor cursor)
    {
        if (index <= 0 || index >= _count)
            return GetOffsetForIndex(index);

        // Layout requests consecutive row offsets. Continue the previous
        // prefix within this block, keeping the same order of additions.
        int blockStart = index / BlockSize * BlockSize;
        double offset;
        if (cursor.Version == _offsetVersion && cursor.Index > blockStart && cursor.Index <= index)
        {
            offset = cursor.Offset;
            for (int i = cursor.Index; i < index; i++)
            {
                var measured = _measuredHeights[i];
                offset += measured > 0 ? measured : _estimatedHeight;
            }
        }
        else
        {
            offset = GetOffsetForIndex(index);
        }

        cursor.Index = index;
        cursor.Offset = offset;
        cursor.Version = _offsetVersion;
        return offset;
    }

    // Measuring the current item leaves the prefix before it intact within
    // the block, unless the estimate for unmeasured items changed.
    public double GetOffsetAfterMeasuredItem(int index, double offset, double previousEstimate)
    {
        var next = index + 1;
        if (next >= _count || next % BlockSize == 0 || previousEstimate != _estimatedHeight)
            return GetOffsetForIndex(next);

        return offset + GetHeightAt(index);
    }

    public int GetIndexAtOffset(double offset)
    {
        if (_count == 0)
        {
            return -1;
        }

        if (offset <= 0)
        {
            return 0;
        }

        if (offset >= _totalHeight)
        {
            return _count - 1;
        }

        int block = GetBlockAtOffset(offset);
        var remaining = offset - _blockPrefixes[block];
        var start = block * BlockSize;
        var end = Math.Min(start + BlockSize, _count);
        for (int i = start; i < end; i++)
        {
            var h = _measuredHeights[i];
            var resolved = h > 0 ? h : _estimatedHeight;
            if (remaining < resolved)
            {
                return i;
            }

            remaining -= resolved;
        }

        return Math.Min(_count - 1, end);
    }

    private void UpdateBlockPrefixesThrough(int block)
    {
        for (int i = _blockPrefixesValidThrough; i < block; i++)
        {
            _blockPrefixes[i + 1] = _blockPrefixes[i] + _blockSums[i];
        }

        _blockPrefixesValidThrough = Math.Max(_blockPrefixesValidThrough, block);
    }

    private int GetBlockAtOffset(double offset)
    {
        int block = _blockPrefixesValidThrough;
        double prefix = _blockPrefixes[block];
        if (block < _blockSums.Length && offset >= prefix)
        {
            // A nearby scroll only needs the blocks through its new viewport.
            do
            {
                prefix += _blockSums[block];
                _blockPrefixes[++block] = prefix;
            }
            while (block < _blockSums.Length && offset >= prefix);

            _blockPrefixesValidThrough = block;
            return block - 1;
        }

        int low = 0;
        int high = block - 1;
        while (low <= high)
        {
            int mid = (low + high) / 2;
            if (offset < _blockPrefixes[mid])
            {
                high = mid - 1;
            }
            else if (offset >= _blockPrefixes[mid + 1])
            {
                low = mid + 1;
            }
            else
            {
                return mid;
            }
        }

        return Math.Min(low, _blockSums.Length - 1);
    }

    private static float CoerceHeight(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return 28f;
        }

        return (float)Math.Clamp(value, MinHeight, MaxHeight);
    }

    private void RebuildBlockSums()
    {
        _offsetVersion++;
        // Removing or moving measured rows can change the running average.
        // Preserve the next measurement's estimate check even if its height repeats.
        _estimateNeedsRecheck = true;
        if (_count == 0)
        {
            _blockSums = [];
            _blockPrefixes = [0d];
            _blockPrefixesValidThrough = 0;
            _blockUnmeasured = [];
            _measuredCount = 0;
            _measuredTotal = 0;
            _totalHeight = 0;
            return;
        }

        var blockCount = (_count + BlockSize - 1) / BlockSize;
        if (_blockSums.Length != blockCount)
            _blockSums = new double[blockCount];
        else
            Array.Clear(_blockSums);

        if (_blockPrefixes.Length != blockCount + 1)
            _blockPrefixes = new double[blockCount + 1];
        else
            _blockPrefixes[0] = 0;

        if (_blockUnmeasured.Length != blockCount)
            _blockUnmeasured = new int[blockCount];
        else
            Array.Clear(_blockUnmeasured);

        _measuredCount = 0;
        _measuredTotal = 0;
        _totalHeight = 0;

        for (int i = 0; i < _count; i++)
        {
            var measured = _measuredHeights[i];
            var resolved = measured > 0 ? measured : _estimatedHeight;
            var block = i / BlockSize;
            if (measured > 0)
            {
                _measuredCount++;
                _measuredTotal += measured;
            }
            else
            {
                _blockUnmeasured[block]++;
            }

            _blockSums[block] += resolved;
            _totalHeight += resolved;
        }

        _blockPrefixesValidThrough = 0;
    }

    private void InitializeUnmeasuredBlockSums()
    {
        var blockCount = (_count + BlockSize - 1) / BlockSize;
        if (_blockSums.Length != blockCount)
            _blockSums = new double[blockCount];

        if (_blockPrefixes.Length != blockCount + 1)
            _blockPrefixes = new double[blockCount + 1];

        if (_blockUnmeasured.Length != blockCount)
            _blockUnmeasured = new int[blockCount];

        double running = 0;
        for (int block = 0; block < blockCount; block++)
        {
            var itemCount = Math.Min(BlockSize, _count - block * BlockSize);
            var blockHeight = itemCount * (double)_estimatedHeight;
            _blockSums[block] = blockHeight;
            _blockPrefixes[block] = running;
            _blockUnmeasured[block] = itemCount;
            running += blockHeight;
        }

        _blockPrefixes[blockCount] = running;
        _blockPrefixesValidThrough = blockCount;
        _totalHeight = running;
    }
}
