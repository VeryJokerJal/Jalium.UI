using System.Runtime.CompilerServices;

namespace Jalium.UI.Media.Imaging;

/// <summary>
/// 全局 LRU,把"大 source 小目标"的 BitmapImage 在 box-filter 后缓存成接近目标尺寸的缩略图。
/// 解决场景:像 Jalium.One CreateSolutionView 的 31 张 1.3MB PNG 显示成 168×190 / 72×72
/// —— GPU 上传 5MB RGBA 显示却只用 7K~32K 像素,resource 无法改时只能运行时压。
///
/// 关键决策:
///  - bucket 量化:next power-of-2,目标 72×72 → 128 bucket,168×190 → 256 bucket。
///    同 source 同 bucket 共享一份缓存;微小缩放变化不会让 cache miss 风暴。
///  - 仅对 <see cref="BitmapImage"/> 生效,<see cref="WriteableBitmap"/> 等动态像素源不参与
///    (每帧内容会变,反向 mip 反而拖后腿)。这一条通过 <c>is BitmapImage</c> 自然过滤,
///    因为 <c>WriteableBitmap</c> 继承自 <c>BitmapSource</c> 而不是 <c>BitmapImage</c>。
///  - 当 source 面积 ≤ target 面积 × 4 时不进 cache,直接用原图(收益不够,额外内存浪费)。
///  - Android 缓存最多 24 MiB，其余平台 100 MiB，按 LRU 淘汰。
///  - **合成异步化**:box-filter 在 <see cref="System.Threading.ThreadPool"/> 上做,UI 线程
///    永远只走 cache 查询。Cache miss 时调用方拿到原图 fallback、同时入队一份合成请求;
///    合成完成后下一帧 cache hit。 快速滚动期间 N 张 1.3MB 图同时 miss,UI 线程不再被
///    串行 box-filter 卡死。 同 (source,bucket) 的并发请求会去重 —— 已入队等待的不会
///    重复入队，清空缓存时取消旧任务。
/// </summary>
internal static class BitmapDownscaleCache
{
    /// <summary>
    /// Cache identity of one thumbnail: which source, at which bucket, synthesised from WHICH
    /// publication of that source's pixels.
    /// </summary>
    /// <remarks>
    /// <para>The generation is the load-bearing field and it is why this is a struct rather than
    /// the packed <c>ulong</c> it replaced. That layout was a 32-bit identity hash plus two 16-bit
    /// bucket edges — 64 bits with not one spare — so there was nowhere to put a generation. The
    /// consequence was silent and permanent: a deferred bitmap that upgraded its display bucket
    /// keeps its reference identity, so the key was unchanged, so every later frame was served the
    /// thumbnail synthesised from the SUPERSEDED small buffer. The upgrade decode ran in full and
    /// the picture never got sharper, with no crash and no log line to say why.</para>
    /// <para>Superseded entries are not purged explicitly: their key can never be produced again,
    /// so they simply age out of the LRU tail.</para>
    /// </remarks>
    /// <param name="SourceId">Identity hash of the source bitmap. A collision costs one cache
    /// miss, never a wrong image, because the generation must match too.</param>
    /// <param name="BucketW">Quantized target width.</param>
    /// <param name="BucketH">Quantized target height.</param>
    /// <param name="Generation">Publication id of the pixels the thumbnail was synthesised from.</param>
    private readonly record struct DownscaleKey(int SourceId, int BucketW, int BucketH, long Generation);

    private sealed class Entry
    {
        public DownscaleKey Key;
        public BitmapImage Thumbnail = null!;
        public long Bytes;
    }

    private static readonly LinkedList<Entry> s_lru = new();
    private static readonly Dictionary<DownscaleKey, LinkedListNode<Entry>> s_byKey = new();
    // Set of (source,bucket,generation) keys currently scheduled or being processed.
    // Guards against the same key being queued twice during a fast scroll
    // burst — the second DrawImage call hits this set and returns instead
    // of stacking another box-filter onto the thread pool.
    private static readonly HashSet<DownscaleKey> s_inFlight = new();
    private static long s_totalBytes;
    private static int s_epoch;
    // Android also keeps native uploads in RenderContext. Bound the managed
    // copies independently, even when the original page is no longer alive.
    private static readonly long MaxBytes = (OperatingSystem.IsAndroid() ? 24L : 100L) * 1024 * 1024;
    private const int MaxBucketDim = 4096;

    // Hard cap on outstanding async requests. A fast-scroll burst with 100+
    // distinct images would otherwise queue every single one onto the pool,
    // each waiting for the previous to finish — the user scrolls past them
    // before the work ever lands. Dropping excess requests is harmless:
    // the next frame that still needs that thumb re-enqueues it.
    private static readonly int MaxInFlight = OperatingSystem.IsAndroid() ? 2 : 8;

    // 触发阈值:source 面积必须至少是 target 的 4×,否则 box-filter 的代价 > 上传收益
    private const int MinPixelAreaRatio = 4;

    private static readonly object s_lock = new();

    /// <summary>
    /// 在缓存中查找接近 (targetW, targetH) 的 source 缩略图。命中时把 thumb 写到 out 参数
    /// 并返回 true;未命中(包括 source 太小、动态、解码失败)返回 false。 **永不在 UI 线程
    /// 合成**,合成请求通过 <see cref="TryGetOrCreate"/> 调用方在 fallback 同时入队的
    /// 异步路径完成。
    /// </summary>
    /// <param name="source">The bitmap being drawn; only its identity is used for the key.</param>
    /// <param name="snapshot">
    /// The caller's already-resolved publication of <paramref name="source"/>'s pixels. Passed in
    /// rather than re-read here so the dimensions used for the key, the ratio test and the
    /// box-filter all come from the SAME publication the caller is drawing — re-reading
    /// <c>RawPixelData</c>/<c>PixelWidth</c>/<c>PixelStride</c> as separate properties can
    /// interleave with a publishing decode worker and pair one decode's buffer with another's
    /// dimensions.
    /// </param>
    /// <param name="targetW">Target width in the caller's device-ish pixels.</param>
    /// <param name="targetH">Target height in the caller's device-ish pixels.</param>
    /// <param name="thumb">The cached thumbnail on a hit.</param>
    public static bool TryGetOrCreate(
        BitmapImage source,
        BitmapPixelSnapshot snapshot,
        int targetW,
        int targetH,
        out BitmapImage thumb)
    {
        thumb = null!;
        if (snapshot is null) return false;

        int srcW = snapshot.Width;
        int srcH = snapshot.Height;
        if (srcW <= 0 || srcH <= 0 || targetW <= 0 || targetH <= 0) return false;

        long srcPixels = (long)srcW * srcH;
        long tgtPixels = (long)targetW * targetH;
        // A transform can make both target dimensions approach Int32.MaxValue.
        if (tgtPixels > (srcPixels - 1) / MinPixelAreaRatio) return false;

        int bucketW = NextPow2Bucket(targetW);
        int bucketH = NextPow2Bucket(targetH);
        if (bucketW >= srcW && bucketH >= srcH) return false;  // 不算缩略
        if ((long)bucketW * bucketH * 4 > MaxBytes) return false;

        var key = MakeKey(source, snapshot, bucketW, bucketH);
        int epoch;

        lock (s_lock)
        {
            if (s_byKey.TryGetValue(key, out var node))
            {
                // LRU touch + return.
                s_lru.Remove(node);
                s_lru.AddFirst(node);
                thumb = node.Value.Thumbnail;
                return true;
            }

            // Reserve the slot and capture the cache lifetime in the same
            // critical section as the miss. Clear may run before we queue.
            if (s_inFlight.Count >= MaxInFlight || !s_inFlight.Add(key)) return false;
            epoch = s_epoch;
        }

        EnqueueSynthesis(snapshot, key, epoch);
        return false;
    }

    private static DownscaleKey MakeKey(
        BitmapImage source, BitmapPixelSnapshot snapshot, int bucketW, int bucketH) =>
        // identity hash 碰撞概率极低;碰撞最坏 cache miss 一次,无 crash。
        new(RuntimeHelpers.GetHashCode(source), bucketW, bucketH, snapshot.Generation);

    private static void EnqueueSynthesis(BitmapPixelSnapshot snapshot, DownscaleKey key, int epoch)
    {
        // The captured snapshot is immutable, so reading it from the worker thread is safe and —
        // unlike re-reading the source's mutable pixel fields — cannot observe a different decode
        // than the one this key describes. Holding the reference also keeps that exact buffer
        // alive for the duration of the filter, bounded by MaxInFlight.
        bool queued = false;
        try
        {
            queued = ThreadPool.UnsafeQueueUserWorkItem(
                static work => Synthesize(work.snapshot, work.key, work.epoch),
                (snapshot, key, epoch), preferLocal: false);
        }
        finally
        {
            if (!queued)
            {
                lock (s_lock) s_inFlight.Remove(key);
            }
        }
    }

    private static void Synthesize(BitmapPixelSnapshot snap, DownscaleKey k, int version)
    {
        try
        {
            int bw = k.BucketW, bh = k.BucketH;
            var thumbPixels = BoxFilterDownscale(
                snap.Pixels, snap.Width, snap.Height, snap.Stride, bw, bh, version);
            if (thumbPixels == null) return;
            var newThumb = BitmapImage.FromDecodedImage(new DecodedImage(
                thumbPixels, bw, bh, bw * 4, snap.Format, bufferIsExclusive: true));

            long newBytes = (long)bw * bh * 4;
            int evictedCount = 0;

            lock (s_lock)
            {
                if (version != s_epoch)
                {
                    // A trim during the last row or bitmap construction
                    // must not repopulate a cache Android just reclaimed.
                    newThumb.Dispose();
                    return;
                }

                var entry = new Entry { Key = k, Thumbnail = newThumb, Bytes = newBytes };
                var newNode = new LinkedListNode<Entry>(entry);
                s_lru.AddFirst(newNode);
                s_byKey[k] = newNode;
                s_totalBytes += newBytes;

                while (s_totalBytes > MaxBytes && s_lru.Last != null && s_lru.Last != newNode)
                {
                    var tail = s_lru.Last;
                    s_byKey.Remove(tail.Value.Key);
                    s_totalBytes -= tail.Value.Bytes;
                    tail.Value.Thumbnail.Dispose();
                    s_lru.RemoveLast();
                    ++evictedCount;
                }
            }

            if (evictedCount > 0)
            {
                try { Diagnostics.RenderDiagnostics.OnBitmapDownscaleEviction(evictedCount); }
                catch { /* diag disabled */ }
            }
        }
        finally
        {
            lock (s_lock) s_inFlight.Remove(k);
        }
    }

    /// <summary>
    /// 清空缓存(配合 idle-resource reclaimer)。释放所有 thumb 资源。
    /// </summary>
    public static void Clear()
    {
        lock (s_lock)
        {
            // Outstanding workers own their slots until they exit, so repeated
            // trims cannot queue more than MaxInFlight full-size source buffers.
            Interlocked.Increment(ref s_epoch);
            foreach (var node in s_lru)
            {
                node.Thumbnail.Dispose();
            }
            s_lru.Clear();
            s_byKey.Clear();
            s_totalBytes = 0;
        }
    }

    private static int NextPow2Bucket(int n)
    {
        if (n <= 1) return 1;
        if (n >= MaxBucketDim) return MaxBucketDim;
        int p = 1;
        while (p < n) p <<= 1;
        return p;
    }

    /// <summary>
    /// Averages each covered rectangle of four-channel pixels, preserving channel order.
    /// </summary>
    internal static byte[] BoxFilterDownscale(
        byte[] src, int srcW, int srcH, int srcStride, int dstW, int dstH) =>
        BoxFilterDownscale(src, srcW, srcH, srcStride, dstW, dstH, null)!;

    private static byte[]? BoxFilterDownscale(
        byte[] src, int srcW, int srcH, int srcStride, int dstW, int dstH, int? epoch)
    {
        if (epoch.HasValue && epoch.Value != Volatile.Read(ref s_epoch)) return null;
        byte[] dst;
        try
        {
            dst = new byte[(long)dstW * dstH * 4];
        }
        catch (OutOfMemoryException) when (epoch.HasValue && OperatingSystem.IsAndroid())
        {
            // The source is still drawable. Drop optional copies instead of
            // letting an allocation failure escape a ThreadPool callback.
            Clear();
            return null;
        }
        if (dst.Length == 0) return dst;

        // Every row uses the same horizontal partition. Compute byte offsets once.
        const int stackColumnLimit = 512;
        Span<int> sourceColumns = dstW < stackColumnLimit ? stackalloc int[dstW + 1] : new int[dstW + 1];
        for (var x = 0; x <= dstW; x++)
            sourceColumns[x] = (int)((long)x * srcW / dstW) * 4;

        var destination = 0;
        for (var y = 0; y < dstH; y++)
        {
            if (epoch.HasValue && epoch.Value != Volatile.Read(ref s_epoch)) return null;
            var firstRow = (int)((long)y * srcH / dstH);
            var endRow = Math.Max(firstRow + 1, (int)(((long)y + 1) * srcH / dstH));

            for (var x = 0; x < dstW; x++)
            {
                var firstColumn = sourceColumns[x];
                // A bucket can be wider than the source when only the height shrinks.
                var endColumn = Math.Max(firstColumn + 4, sourceColumns[x + 1]);
                var pixelCount = (long)(endRow - firstRow) * ((endColumn - firstColumn) / 4);
                long c0 = 0, c1 = 0, c2 = 0, c3 = 0;
                for (var row = firstRow; row < endRow; row++)
                {
                    var rowOffset = row * srcStride;
                    var end = rowOffset + endColumn;
                    for (var source = rowOffset + firstColumn; source < end; source += 4)
                    {
                        c0 += src[source];
                        c1 += src[source + 1];
                        c2 += src[source + 2];
                        c3 += src[source + 3];
                    }
                }

                dst[destination++] = (byte)(c0 / pixelCount);
                dst[destination++] = (byte)(c1 / pixelCount);
                dst[destination++] = (byte)(c2 / pixelCount);
                dst[destination++] = (byte)(c3 / pixelCount);
            }
        }
        return dst;
    }

    /// <summary>当前缓存总字节(thumb 像素)。</summary>
    public static long TotalBytes
    {
        get { lock (s_lock) return s_totalBytes; }
    }

    /// <summary>当前缓存条目数。</summary>
    public static int EntryCount
    {
        get { lock (s_lock) return s_byKey.Count; }
    }

    internal static int InFlightCount
    {
        get { lock (s_lock) return s_inFlight.Count; }
    }
}
