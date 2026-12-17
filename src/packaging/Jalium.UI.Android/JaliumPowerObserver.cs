using System.Runtime.Versioning;
using Android.Content;
using Android.OS;
using Jalium.UI.Controls.Platform;
using Jalium.UI.Media;

namespace Jalium.UI;

/// <summary>Observes system power policy on the Android main thread while the host is resumed.</summary>
[SupportedOSPlatform("android24.0")]
internal sealed class JaliumPowerObserver : BroadcastReceiver
{
    private readonly Context? _context;
    private readonly long _generation;
    private PowerManager? _power;
    private JaliumThermalObserver? _thermal;
    private bool _registered;
    private bool _saving;
    private int? _thermalLimit;

    internal JaliumPowerObserver(Context context, long generation)
    {
        _context = context.ApplicationContext;
        _generation = generation;
    }

    internal void Attach()
    {
        if (_power != null || !AndroidActivityBridge.IsCurrentActivity(_generation)) return;
        _thermalLimit = null;
        _saving = false;
        CompositionTarget.SetPowerFrameRateLimit(null, false);
        if (_context == null) return;
        try
        {
            _power = _context.GetSystemService(Context.PowerService) as PowerManager;
            if (_power == null) return;
            using var filter = new IntentFilter(PowerManager.ActionPowerSaveModeChanged);
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                _context.RegisterReceiver(this, filter, ReceiverFlags.NotExported);
            else
                _context.RegisterReceiver(this, filter);
            _registered = true;
        }
        catch (Java.Lang.RuntimeException ex)
        {
            Android.Util.Log.Warn("JaliumUI", $"Power monitoring unavailable: {ex.Message}");
        }

        // Register before sampling. Either signal can change while the app is paused.
        if (_power == null) return;
        ReadPowerSaveMode();
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            _thermal ??= new JaliumThermalObserver(OnThermalLimitChanged);
            _thermal.Attach(_power);
        }
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (_registered && intent?.Action == PowerManager.ActionPowerSaveModeChanged)
            ReadPowerSaveMode();
    }

    private void ReadPowerSaveMode()
    {
        if (_power == null || !AndroidActivityBridge.IsCurrentActivity(_generation)) return;
        try
        {
            _saving = _power.IsPowerSaveMode;
            CompositionTarget.SetPowerFrameRateLimit(_thermalLimit, _saving);
        }
        catch (Java.Lang.RuntimeException ex)
        {
            Android.Util.Log.Warn("JaliumUI", $"Power save mode unavailable: {ex.Message}");
        }
    }

    private void OnThermalLimitChanged(int? limit)
    {
        if (_power == null || !AndroidActivityBridge.IsCurrentActivity(_generation)) return;
        _thermalLimit = limit;
        CompositionTarget.SetPowerFrameRateLimit(limit, _saving);
    }

    internal void Detach()
    {
        var power = _power;
        _power = null;
        if (power != null && OperatingSystem.IsAndroidVersionAtLeast(29))
            _thermal?.Detach(power);
        if (!_registered) return;
        _registered = false;
        try
        {
            _context?.UnregisterReceiver(this);
        }
        catch (Java.Lang.RuntimeException ex)
        {
            Android.Util.Log.Warn("JaliumUI", $"Power listener removal failed: {ex.Message}");
        }
    }
}
