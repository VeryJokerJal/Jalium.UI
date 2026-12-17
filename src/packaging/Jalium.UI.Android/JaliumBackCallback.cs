using System.Runtime.Versioning;
using Jalium.UI.Controls.Platform;

namespace Jalium.UI;

// Keep the API 33 Java interface off the Activity class on older devices.
[SupportedOSPlatform("android33.0")]
internal sealed class JaliumBackCallback(long generation) : Java.Lang.Object, Android.Window.IOnBackInvokedCallback
{
    public void OnBackInvoked() => AndroidActivityBridge.OnBackInvoked(generation);
}
