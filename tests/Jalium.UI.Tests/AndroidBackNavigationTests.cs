using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.UI.Navigation;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class AndroidBackNavigationTests
{
    [Fact]
    public void Back_DismissesOneOverlayPerPressBeforeNavigating()
    {
        Keyboard.Initialize();
        Keyboard.ClearFocus();
        var window = new NavigationWindow();
        try
        {
            var first = new Border();
            var second = new Border();
            Assert.True(window.Navigate(first));
            Assert.False(window.HasAndroidBackAction);
            Assert.True(window.Navigate(second));
            Assert.True(window.HasAndroidBackAction);

            var outer = AttachPopup(window.OverlayLayer, true);
            var inner = AttachPopup(window.OverlayLayer, true);
            var tooltip = AttachPopup(window.OverlayLayer, false);
            window.HandleAndroidBack();
            Assert.False(inner.OwnerPopup.IsOpen);
            Assert.True(outer.OwnerPopup.IsOpen);
            Assert.True(tooltip.OwnerPopup.IsOpen);
            Assert.Same(second, window.Content);
            window.HandleAndroidBack();
            Assert.False(outer.OwnerPopup.IsOpen);
            Assert.Same(second, window.Content);
            window.HandleAndroidBack();
            Assert.Same(first, window.Content);
            Assert.False(window.HasAndroidBackAction);
            window.HandleAndroidBack();
            Assert.Same(first, window.Content);
            window.OverlayLayer.RemovePopupRoot(tooltip);
        }
        finally
        {
            window.Close();
            Keyboard.ClearFocus();
        }
    }

    [Fact]
    public void Back_CanceledTouchLeavesThePopupForTheCommittedGesture()
    {
        Keyboard.Initialize();
        Keyboard.ClearFocus();
        var window = new NavigationWindow();
        try
        {
            var page = new Border();
            Assert.True(window.Navigate(new Border()));
            Assert.True(window.Navigate(page));
            var layer = window.OverlayLayer;
            var outer = AttachPopup(layer, true);
            var inner = AttachPopup(layer, true);

            Assert.True(layer.TryHandleLightDismiss(new Point(1, 300), deferForTouchPress: 5));
            Assert.True(inner.OwnerPopup.IsOpen);
            layer.FinishTouchLightDismiss(5, canceled: true);
            layer.FinishTouchLightDismiss(5, canceled: false);
            Assert.True(inner.OwnerPopup.IsOpen);

            window.HandleAndroidBack();
            Assert.False(inner.OwnerPopup.IsOpen);
            Assert.True(outer.OwnerPopup.IsOpen);
            Assert.Same(page, window.Content);
        }
        finally
        {
            window.Close();
            Keyboard.ClearFocus();
        }
    }

    [Fact]
    public void OutsideTap_OnlyTheMatchingReleaseClosesThePopups()
    {
        var layer = new OverlayLayer();
        var root = AttachPopup(layer, true);
        Canvas.SetLeft(root, 0);
        Canvas.SetTop(root, 0);
        root.Width = root.Height = 60;
        Assert.False(layer.TryHandleLightDismiss(new Point(30, 30), deferForTouchPress: 7));
        layer.FinishTouchLightDismiss(7, canceled: false);
        Assert.True(root.OwnerPopup.IsOpen);

        var outside = new Point(300, 300);
        Assert.True(layer.TryHandleLightDismiss(outside, deferForTouchPress: 8));
        Assert.True(layer.TryHandleLightDismiss(outside, deferForTouchPress: 9));
        layer.FinishTouchLightDismiss(8, canceled: false);
        Assert.True(root.OwnerPopup.IsOpen);
        layer.FinishTouchLightDismiss(9, canceled: false);
        Assert.False(root.OwnerPopup.IsOpen);

        var next = AttachPopup(layer, true);
        Assert.True(layer.TryHandleLightDismiss(outside));
        Assert.False(next.OwnerPopup.IsOpen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OutsideTap_PendingReleaseCannotDismissNewPopupState(bool replace)
    {
        var layer = new OverlayLayer();
        var root = AttachPopup(layer, true);
        Assert.True(layer.TryHandleLightDismiss(new Point(1, 300), deferForTouchPress: 21));
        if (replace)
        {
            root.OwnerPopup.IsOpen = false;
            root = AttachPopup(layer, true);
        }
        else
        {
            root.IsLightDismiss = false;
            layer.RefreshPopupRootLightDismiss(root);
            root.IsLightDismiss = true;
            layer.RefreshPopupRootLightDismiss(root);
        }

        layer.FinishTouchLightDismiss(21, canceled: false);
        Assert.True(root.OwnerPopup.IsOpen);
        root.OwnerPopup.IsOpen = false;
    }

    [Fact]
    public void Back_ModalAndLightDismissEligibilityTrackTheVisualTree()
    {
        var window = new Window();
        try
        {
            var layer = window.OverlayLayer;
            var root = AttachPopup(layer, false);
            Assert.False(window.HasAndroidBackAction);
            root.IsLightDismiss = true;
            layer.RefreshPopupRootLightDismiss(root);
            Assert.True(window.HasAndroidBackAction);

            var dialog = new ContentDialog();
            layer.AddModalRoot(dialog);
            window.ActiveContentDialog = dialog;
            Assert.False(layer.TryDismissTopPopup());
            layer.RemovePopupRoot(root);
            Assert.True(window.HasAndroidBackAction);
            window.ActiveContentDialog = null;
            layer.RemoveModalRoot(dialog);
            Assert.False(window.HasAndroidBackAction);
        }
        finally
        {
            window.Close();
        }
    }

    private static PopupRoot AttachPopup(OverlayLayer layer, bool lightDismiss)
    {
        // Simulate the host surface in a window without a native handle.
        var popup = new Popup { StaysOpen = !lightDismiss, IsOpen = true };
        var root = new PopupRoot(popup, new Border(), lightDismiss);
        layer.AddPopupRoot(root);
        popup.PropertyChangedInternal += (property, _, value) =>
        {
            if (property == Popup.IsOpenProperty && value is false)
                layer.RemovePopupRoot(root);
        };
        return root;
    }
}
