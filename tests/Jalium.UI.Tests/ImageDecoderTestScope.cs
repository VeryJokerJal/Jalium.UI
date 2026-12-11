using System.Reflection;
using Jalium.UI.Media.Imaging;

namespace Jalium.UI.Tests;

/// <summary>
/// Opt-in fixture lifetime for tests that replace BitmapImage's process-wide decoder.
/// xUnit disposes each test instance after its async body and method-local resources.
/// </summary>
public abstract class ImageDecoderTestBase : IDisposable
{
    private readonly ImageDecoderTestScope _decoderScope = new();

    public void Dispose() => _decoderScope.Dispose();
}

/// <summary>
/// Preserves the exact registration, including the uninitialized lazy-default state.
/// This is deliberately local to decoder-injecting tests, not a global runner reset.
/// </summary>
internal sealed class ImageDecoderTestScope : IDisposable
{
    private static readonly FieldInfo DecoderField = typeof(BitmapImage).GetField(
        "s_decoder", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly object DecoderGate = typeof(BitmapImage).GetField(
        "s_decoderLock", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    private readonly INativeImageDecoder? _previous = Registration;
    private int _disposed;

    internal static INativeImageDecoder? Registration
    {
        get { lock (DecoderGate) return (INativeImageDecoder?)DecoderField.GetValue(null); }
        set { lock (DecoderGate) DecoderField.SetValue(null, value); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            // RequestDecodeAsync completes on publication, which can precede the
            // worker's final bookkeeping or an upgrade. Do not replace its decoder
            // until all queued/active work has actually left this test's scope.
            if (!ImagePipelineTestHarness.SpinUntil(
                    () => BitmapDecodeScheduler.QueueLength == 0 && BitmapDecodeScheduler.ActiveWorkers == 0,
                    ImagePipelineTestHarness.DecodeTimeout))
            {
                throw new InvalidOperationException(
                    $"Decoder fixture ended with live work (queue={BitmapDecodeScheduler.QueueLength}, workers={BitmapDecodeScheduler.ActiveWorkers}).");
            }
        }
        finally
        {
            Registration = _previous;
        }
    }
}
