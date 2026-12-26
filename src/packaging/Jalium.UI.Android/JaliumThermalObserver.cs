using System.Runtime.Versioning;
using Android.OS;

namespace Jalium.UI;

/// <summary>Keeps the API 29 listener interface off the receiver used on older Android versions.</summary>
[SupportedOSPlatform("android29.0")]
internal sealed class JaliumThermalObserver : Java.Lang.Object, PowerManager.IOnThermalStatusChangedListener
{
    private readonly Action<int?> _publish;
    private bool _attached;

    internal JaliumThermalObserver(Action<int?> publish) => _publish = publish;

    internal void Attach(PowerManager power)
    {
        try
        {
            power.AddThermalStatusListener(this);
            _attached = true;
            OnThermalStatusChanged(power.CurrentThermalStatus);
        }
        catch (Java.Lang.RuntimeException ex)
        {
            // Vendor services may be unavailable. Never fail an Activity resume.
            Android.Util.Log.Warn("JaliumUI", $"Thermal status unavailable: {ex.Message}");
        }
    }

    internal void Detach(PowerManager power)
    {
        if (!_attached) return;
        _attached = false;
        try
        {
            power.RemoveThermalStatusListener(this);
        }
        catch (Java.Lang.RuntimeException ex)
        {
            Android.Util.Log.Warn("JaliumUI", $"Thermal listener removal failed: {ex.Message}");
        }
    }

    public void OnThermalStatusChanged(ThermalStatus status)
    {
        if (!_attached) return;
        _publish(status switch
        {
            ThermalStatus.Light => 60,
            ThermalStatus.Moderate => 30,
            ThermalStatus.Severe => 20,
            >= ThermalStatus.Critical => 15,
            _ => null
        });
    }
}
