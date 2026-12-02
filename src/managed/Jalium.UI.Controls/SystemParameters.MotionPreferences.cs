namespace Jalium.UI;

public static partial class SystemParameters
{
    private static readonly UIntParameterCache s_clientAreaAnimation =
        new(static () => GetSpiUInt(SPI_GETCLIENTAREAANIMATION, 1));
    private static readonly UIntParameterCache s_uiEffects =
        new(static () => GetSpiUInt(SPI_GETUIEFFECTS, 1));

    // Settings read during input and animation use the same invalidation path
    // as the platform's settings notifications.
    internal sealed class UIntParameterCache(Func<uint> read)
    {
        private readonly object _gate = new();
        private long _value = -1;

        internal uint Value
        {
            get
            {
                long value = Volatile.Read(ref _value);
                if (value >= 0) return (uint)value;
                lock (_gate)
                {
                    if (_value < 0) Volatile.Write(ref _value, read());
                    return (uint)_value;
                }
            }
        }

        internal void Invalidate()
        {
            lock (_gate) Volatile.Write(ref _value, -1);
        }
    }
}
