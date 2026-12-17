using Jalium.UI.Media;

namespace Jalium.UI.Controls.Primitives;

/// <summary>Computes the painted phase and the next invalidation from the same blink cycle.</summary>
internal static class CaretBlinkTiming
{
    internal const int HoldMs = 530;
    internal const int FadeMs = 150;
    private const int FadeTickMs = 33;

    // The timer still samples wall time while clipped. A scroll can bring the
    // editor back without a focus event, and its next visible tick must work.
    internal static bool ShouldRepaint(UIElement editor)
        => !OperatingSystem.IsAndroid() ||
           (!CompositionTarget.IsRenderingSuspended && AnimationViewport.CanRender(editor));

    // RichTextBox paints from a separate clock which it resets on rich edits.
    // Arming the inherited one too can trigger a full redraw between blinks.
    internal static bool UsesBaseTimer(TextBoxBase editor, bool android)
        => !android || editor is not RichTextBox;

    internal static TimeSpan TimerInterval(double elapsedMs)
        => TimerInterval(elapsedMs, fade: !OperatingSystem.IsAndroid());

    internal static TimeSpan TimerInterval(double elapsedMs, bool fade)
    {
        int next = Sample(elapsedMs, fade).NextTickMs;
        if (!fade)
        {
            // Android timers can wake just before the boundary. Aim one 60 Hz
            // frame into the new phase, still relative to the absolute clock.
            // A short retry must not subscribe a blinking caret to every frame
            // (DispatcherTimer uses up to 35 ms at a 30 Hz refresh rate).
            const int frameMs = 17;
            const int minimumMs = 36;
            next = Math.Max(minimumMs, next + frameMs);
        }

        return TimeSpan.FromMilliseconds(next);
    }

    internal static (double Opacity, int NextTickMs) Sample(double elapsedMs)
        => Sample(elapsedMs, fade: !OperatingSystem.IsAndroid());

    internal static (double Opacity, int NextTickMs) Sample(double elapsedMs, bool fade)
    {
        // A direct blink needs just one repaint per transition on Android.
        // Use elapsed time so a late tick never produces a burst of catch-up frames.
        int halfCycle = HoldMs + (fade ? FadeMs : 0);
        double phase = Math.Max(0, elapsedMs) % (2 * halfCycle);
        bool hidden = phase >= halfCycle;
        if (hidden) phase -= halfCycle;
        if (!fade || phase < HoldMs)
            return (hidden ? 0 : 1, Remaining(HoldMs - phase));

        double t = (phase - HoldMs) / FadeMs;
        double opacity = t < 0.5 ? 2 * t * t : 1 - 2 * (1 - t) * (1 - t);
        return (hidden ? opacity : 1 - opacity, Math.Min(FadeTickMs, Remaining(halfCycle - phase)));

        static int Remaining(double ms) => Math.Max(1, (int)Math.Ceiling(ms));
    }
}
