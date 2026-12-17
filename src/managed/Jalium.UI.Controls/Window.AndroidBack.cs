using Jalium.UI.Controls.Platform;
using Jalium.UI.Input;

namespace Jalium.UI;

public partial class Window
{
    /// <summary>
    /// Enable while this window can handle <see cref="Key.BrowserBack"/>.
    /// Android keeps its default system navigation when there is no page,
    /// dialog or dismissible popup to go back from.
    /// </summary>
    protected bool IsSystemBackNavigationEnabled
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            AndroidActivityBridge.RefreshBackNavigation();
        }
    }

    internal bool HasAndroidBackAction => !_isClosing && !_managedTeardownStarted &&
        (IsSystemBackNavigationEnabled || ActiveContentDialog != null || OverlayLayer.HasLightDismissPopups);

    internal void HandleAndroidBack()
    {
        if (!HasAndroidBackAction || OverlayLayer.TryDismissTopPopup()) return;

        // Use the dialog's normal Cancel handling (including a disabled or
        // vetoed close). BrowserBack must never reach the page behind it.
        var key = ActiveContentDialog != null ? Key.Escape : Key.BrowserBack;
        var timestamp = Environment.TickCount;
        _inputDispatcher.HandleKeyDown(key, ModifierKeys.None, false, timestamp);
        _inputDispatcher.HandleKeyUp(key, ModifierKeys.None, timestamp);
    }
}
