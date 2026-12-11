using Jalium.UI.Automation.Peers;
using Jalium.UI.Markup;
using Jalium.UI.Media;

namespace Jalium.UI.Controls;

/// <summary>
/// Presents one visual at a time and preserves the visual tree of views marked with
/// <see cref="KeepAliveProperty"/> between selections.
/// </summary>
[ContentProperty(nameof(Content))]
public sealed class RetainedContentPresenter : FrameworkElement
{
    public static readonly DependencyProperty ContentProperty =
        DependencyProperty.Register(nameof(Content), typeof(FrameworkElement), typeof(RetainedContentPresenter),
            new PropertyMetadata(null, static (d, _) => ((RetainedContentPresenter)d).UpdateContent()));

    public static readonly DependencyProperty KeepAliveProperty =
        DependencyProperty.RegisterAttached("KeepAlive", typeof(bool), typeof(RetainedContentPresenter),
            new PropertyMetadata(false, OnKeepAliveChanged));

    private readonly Dictionary<FrameworkElement, Decorator> _retained = new(ReferenceEqualityComparer.Instance);
    private Decorator? _active;
    private bool _updatingContent;

    public FrameworkElement? Content
    {
        get => (FrameworkElement?)GetValue(ContentProperty);
        set => SetValue(ContentProperty, value);
    }

    /// <summary>
    /// Gets whether a view stays loaded and hidden after leaving the active slot.
    /// </summary>
    public static bool GetKeepAlive(DependencyObject element) => (bool)element.GetValue(KeepAliveProperty)!;

    /// <summary>
    /// Sets whether a view stays loaded and hidden after leaving the active slot.
    /// Clear this property or release the retained view when its owner closes it.
    /// </summary>
    public static void SetKeepAlive(DependencyObject element, bool value) => element.SetValue(KeepAliveProperty, value);

    /// <summary>
    /// Detaches an inactive view so it can be discarded or presented by another host.
    /// </summary>
    public bool ReleaseRetainedContent(FrameworkElement content)
    {
        ArgumentNullException.ThrowIfNull(content);
        VerifyAccess();
        if (!_retained.Remove(content, out var slot)) return false;

        DetachSlot(slot);
        return true;
    }

    /// <summary>
    /// Detaches all inactive views.
    /// </summary>
    public void ClearRetainedContent()
    {
        VerifyAccess();
        foreach (var content in _retained.Keys.ToArray())
            ReleaseRetainedContent(content);
    }

    internal void ReleaseContentForTemplateTeardown()
    {
        var active = _active;
        _active = null;
        if (active is not null) DetachSlot(active);
        ClearRetainedContent();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _active?.Measure(availableSize);
        return _active?.DesiredSize ?? default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _active?.Arrange(new Rect(0, 0, finalSize.Width, finalSize.Height));
        return finalSize;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new PresenterAutomationPeer(this);

    private static void OnKeepAliveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false && d is FrameworkElement content &&
            content.VisualParent is Decorator { VisualParent: RetainedContentPresenter host })
        {
            host.ReleaseRetainedContent(content);
        }
    }

    private void UpdateContent()
    {
        // Visibility and lifetime notifications may select another view.
        if (_updatingContent) return;
        _updatingContent = true;
        try
        {
            while (!ReferenceEquals(_active?.Child, Content))
                SelectContent(Content);
        }
        finally
        {
            _updatingContent = false;
        }
    }

    private void SelectContent(FrameworkElement? content)
    {
        if (content is not null)
        {
            if (content.VisualParent is not null && !_retained.ContainsKey(content))
                throw new InvalidOperationException("Content already belongs to another visual parent.");

            for (Visual? ancestor = this; ancestor is not null; ancestor = ancestor.VisualParent)
                if (ReferenceEquals(ancestor, content))
                    throw new InvalidOperationException("Content cannot be an ancestor of its presenter.");
        }

        var previous = _active;
        _active = null;
        if (previous?.Child is FrameworkElement oldContent)
        {
            if (GetKeepAlive(oldContent))
            {
                _retained.Add(oldContent, previous);
                previous.Visibility = Visibility.Collapsed;
            }
            else
            {
                DetachSlot(previous);
            }
        }

        if (content is not null)
        {
            if (!_retained.Remove(content, out var slot))
            {
                slot = new ContentSlot();
                AddVisualChild(slot);
                try
                {
                    slot.Child = content;
                }
                catch
                {
                    RemoveVisualChild(slot);
                    throw;
                }
            }

            _active = slot;
            slot.Visibility = Visibility.Visible;
        }

        InvalidateMeasure();
        NotifyAutomationStructureChanged();
    }

    private void DetachSlot(Decorator slot)
    {
        slot.Child = null;
        RemoveVisualChild(slot);
    }

    private sealed class ContentSlot : Decorator
    {
        internal override bool RetainsDescendantDrawingsOnVisibilityChange => ClipToBounds;

        public ContentSlot() => ClipToBounds = true;
    }

    private sealed class PresenterAutomationPeer(RetainedContentPresenter owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override bool IsControlElementCore() => false;
        protected override bool IsContentElementCore() => false;

        protected override List<AutomationPeer> GetChildrenCore()
        {
            var peers = new List<AutomationPeer>();
            if (owner._active is { } active) CollectChildPeers(active, peers);
            return peers;
        }
    }
}
