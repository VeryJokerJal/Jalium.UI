using Jalium.UI.Media;
using static Jalium.UI.Interop.Win32.Win32Methods;

namespace Jalium.UI;

public partial class Window
{
    // The native compiler posts this message with the token published on the HWND.
    // A window created after that HWND was destroyed receives a different token.
    private const string EffectPipelineReadyMessageName = "Jalium.UI.D3D12.EffectPipelineReady";
    private static readonly uint s_effectPipelineReadyMessage = OperatingSystem.IsWindows()
        ? RegisterWindowMessage(EffectPipelineReadyMessageName)
        : 0;
    private static int s_nextEffectPipelineToken;
    private nint _effectPipelineToken;

    private void EnableEffectPipelineNotifications()
    {
        if (s_effectPipelineReadyMessage == 0)
            return;

        nint token = Interlocked.Increment(ref s_nextEffectPipelineToken);
        if (token != 0 && SetWin32WindowProperty(Handle, EffectPipelineReadyMessageName, token))
            _effectPipelineToken = token;
    }

    private void DisableEffectPipelineNotifications(nint handle)
    {
        if (_effectPipelineToken == 0)
            return;

        _effectPipelineToken = 0;
        _ = RemoveWin32WindowProperty(handle, EffectPipelineReadyMessageName);
    }

    private bool HandleEffectPipelineReadyMessage(uint message, nint token)
    {
        if (s_effectPipelineReadyMessage == 0 || message != s_effectPipelineReadyMessage)
            return false;

        if (token != 0 && token == _effectPipelineToken && !_isClosing && !_managedTeardownStarted)
        {
            // A retained texture may contain pixels drawn while compilation
            // was pending. Repaint it with the ready pipeline on the next frame.
            Visual.InvalidateRetainedLayersRecursive(this);
            RequestFullInvalidation();
            InvalidateWindow();
        }
        return true;
    }
}
