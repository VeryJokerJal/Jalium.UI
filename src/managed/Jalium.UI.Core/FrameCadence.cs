namespace Jalium.UI.Media;

/// <summary>
/// Keeps timer deadlines on a rational refresh grid instead of accumulating
/// timer, dispatcher, or render latency into every subsequent frame.
/// </summary>
internal struct FrameCadence
{
    private long _frequency;
    private int _frameRate;
    private long _anchor;
    private long _lastObserved;
    private long _nextDeadline;

    internal long GetNextDeadline(long now, long frequency, int frameRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frequency);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRate);

        if (_frequency != frequency || _frameRate != frameRate || now < _lastObserved)
        {
            _frequency = frequency;
            _frameRate = frameRate;
            _anchor = now;
            _nextDeadline = DeadlineForFrame(1);
        }
        else if (now >= _nextDeadline)
        {
            Int128 frame = ((Int128)now - _anchor) * frameRate / frequency + 1;
            _nextDeadline = DeadlineForFrame(frame);

            // After a stall, skip an almost-expired slot. Rendering catch-up
            // frames back-to-back adds latency and cannot recover missed presents.
            if (((Int128)_nextDeadline - now) * frameRate * 2 < frequency)
                _nextDeadline = DeadlineForFrame(frame + 1);
        }

        _lastObserved = now;
        return _nextDeadline;
    }

    internal void Reset() => this = default;

    private readonly long DeadlineForFrame(Int128 frame) =>
        _anchor + (long)((frame * _frequency + _frameRate - 1) / _frameRate);
}
