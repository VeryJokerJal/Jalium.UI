using System.Collections;
using System.Runtime.CompilerServices;
using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Media;
using Jalium.UI.Threading;

namespace Jalium.UI.Styling;

/// <summary>A shared styling view of visual elements and nonvisual XAML document nodes.</summary>
internal sealed class CssNode
{
    private static readonly ConditionalWeakTable<DependencyObject, CssNode> s_otherNodes = new();
    private static readonly ConditionalWeakTable<DependencyObject, FrameworkContentElement> s_documentContainerParents = new();
    private CssElementState? _contentState;
    // Pending CSS entries are written under the scheduler's dispatcher lock.
    private volatile bool _cssSubtreePending;
    private volatile bool _cssElementPending;

    internal bool IsCssEvaluationPending(bool subtree) =>
        subtree ? _cssSubtreePending : _cssElementPending;

    internal void SetCssEvaluationPending(bool subtree, bool pending)
    {
        if (subtree)
            _cssSubtreePending = pending;
        else
            _cssElementPending = pending;
    }

    private CssNode(DependencyObject target) => Target = target;
    public DependencyObject Target { get; }

    public static CssNode Get(DependencyObject target) => target switch
    {
        FrameworkElement element => GetOrCreate(target, ref element.CssStyleNode),
        FrameworkContentElement content => GetOrCreate(target, ref content.CssStyleNode),
        _ => s_otherNodes.GetValue(target, static value => new CssNode(value)),
    };

    internal static CssNode? Existing(DependencyObject target) => target switch
    {
        FrameworkElement element => Volatile.Read(ref element.CssStyleNode),
        FrameworkContentElement content => Volatile.Read(ref content.CssStyleNode),
        _ => s_otherNodes.TryGetValue(target, out var node) ? node : null,
    };

    private static CssNode GetOrCreate(DependencyObject target, ref CssNode? slot) =>
        Volatile.Read(ref slot) ?? Interlocked.CompareExchange(ref slot, new CssNode(target), null) ?? slot!;

    internal static void SetDocumentContainerParent(DependencyObject? child, FrameworkContentElement? container)
    {
        if (child is null) return;
        s_documentContainerParents.Remove(child);
        if (container is not null) s_documentContainerParents.Add(child, container);
    }
    internal static FrameworkContentElement? DocumentContainerParent(DependencyObject target)
        => s_documentContainerParents.TryGetValue(target, out var container) ? container : null;
    internal static FrameworkContentElement? ContentInheritanceParent(FrameworkElement element)
        => DocumentContainerParent(element) ?? (CssGeneratedContent.Origin(Get(element))?.Target as FrameworkContentElement);
    public static implicit operator CssNode(FrameworkElement target) => Get(target);
    public static implicit operator CssNode(FrameworkContentElement target) => Get(target);
    public new Type GetType() => Target.GetType();
    internal CssExpandedName ExpandedName => Target is CssXmlElement xml ? new(xml.Source.Name.NamespaceName, xml.Source.Name.LocalName) : CssXmlIdentity.Name(Target);
    public Dispatcher Dispatcher => Target.Dispatcher;
    public CssElementState? CssRuntimeState
    {
        get => Target is FrameworkElement element ? element.CssRuntimeState : _contentState;
        set { if (Target is FrameworkElement element) element.CssRuntimeState = value; else _contentState = value; }
    }
    public CssLayoutState? CssLayout
    {
        get => Target is FrameworkElement element ? element.CssLayout : CssRuntimeState?.AppliedLayout;
        set { if (Target is FrameworkElement element) element.CssLayout = value; }
    }
    public CssNode? FrameworkParent
    {
        get
        {
            if (CssSelection.StyleParent(Target) is { } selectionParent) return Get(selectionParent);
            if (CssFirstLetter.StyleParent(Target) is { } textParent) return Get(textParent);
            if (CssFirstLine.StyleParent(Target) is { } lineParent) return Get(lineParent);
            if (CssGeneratedContent.Origin(this) is { } origin) return origin;
            if (DocumentContainerParent(Target) is { } docContainer) return Get(docContainer);
            var parent = Target switch
            {
                FrameworkElement element => (DependencyObject?)element.FrameworkParent,
                FrameworkContentElement content => content.Parent,
                CssXmlElement xml => xml.Parent,
                _ => null,
            };
            return parent is FrameworkElement or FrameworkContentElement or CssXmlElement ? Get(parent) : null;
        }
    }
    public object? TemplatedParent => Target switch
    { FrameworkElement e => e.TemplatedParent, FrameworkContentElement e => e.TemplatedParent, _ => null };
    public string Name => Target switch { FrameworkElement e => e.Name, FrameworkContentElement e => e.Name, CssXmlElement xml => xml.Source.Attribute("id")?.Value ?? string.Empty, _ => string.Empty };
    public double Width => Target is FrameworkElement element ? element.Width : double.NaN;
    public double Height => Target is FrameworkElement element ? element.Height : double.NaN;
    public double ActualWidth => Target is FrameworkElement element ? element.ActualWidth : 0;
    public double ActualHeight => Target is FrameworkElement element ? element.ActualHeight : 0;
    internal Visual? VisualOwner
    {
        get
        {
            Visual? owner = null;
            for (var node = this; node is not null; node = node.FrameworkParent)
            {
                if (node.Target is Visual visual)
                    return CssDocumentConsumers.Sharper(CssDocumentConsumers.Preferred(node.Target, owner), visual);
                owner = CssDocumentConsumers.Preferred(node.Target, owner);
            }
            return owner;
        }
    }
    public bool IsMouseOver => Target switch { FrameworkElement e => e.IsMouseOver, ContentElement e => e.IsMouseOver, _ => false };
    public bool IsFocused => Target switch { FrameworkElement e => e.IsFocused, ContentElement e => e.IsFocused, _ => false };
    public bool IsKeyboardFocused => Target switch { FrameworkElement e => e.IsKeyboardFocused, ContentElement e => e.IsKeyboardFocused, _ => false };
    public bool IsKeyboardFocusWithin => Target switch { FrameworkElement e => e.IsKeyboardFocusWithin, ContentElement e => e.IsKeyboardFocusWithin, _ => false };
    public bool IsEnabled => Target switch { FrameworkElement e => e.IsEnabled, ContentElement e => e.IsEnabled, _ => true };
    public object? GetValue(DependencyProperty property) => Target.GetValue(property);
    public object? ReadLocalValue(DependencyProperty property) => Target.ReadLocalValue(property);
    public bool HasLocalValue(DependencyProperty property) => Target.HasLocalValue(property);
    public bool HasLocalOrAnimatedValue(DependencyProperty property) => Target.HasLocalOrAnimatedValue(property);
    public void ClearLayerValue(DependencyProperty property, DependencyObject.LayerValueSource layer, bool allowAutoTransition)
        => Target.ClearLayerValue(property, layer, allowAutoTransition);
    public void SetLayerValue(DependencyProperty property, object? value, DependencyObject.LayerValueSource layer, bool allowAutoTransition)
        => Target.SetLayerValue(property, value, layer, allowAutoTransition);
    public bool TryApplyCssPropertyCore(string name, string value, in CssDeclarationSetter setter)
        => Target is FrameworkElement element && element.TryApplyCssPropertyCore(name, value, in setter);
    public void InvalidateMeasure()
    {
        if (Target is Jalium.UI.Documents.TextElement text) text.NotifyTextContentChanged();
        else if (Target is Jalium.UI.Documents.FlowDocument document) document.NotifyPaginationStyleChanged();
        for (var current = this; current is not null; current = current.FrameworkParent)
            if (current.Target is FrameworkElement element)
            {
                element.InvalidateMeasure();
                for (var parent = element.VisualParent as FrameworkElement; parent is not null; parent = parent.VisualParent as FrameworkElement)
                {
                    parent.InvalidateMeasure();
                    if (!CssDisplayLayout.IsFlow(parent) && !parent.CanFragmentCssInlineContent) break;
                }
                return;
            }
    }
    public event Action<DependencyProperty, object?, object?> PropertyChangedInternal
    {
        add => Target.PropertyChangedInternal += value;
        remove => Target.PropertyChangedInternal -= value;
    }
    public event SizeChangedEventHandler SizeChanged
    {
        add { if (Target is FrameworkElement element) element.SizeChanged += value; }
        remove { if (Target is FrameworkElement element) element.SizeChanged -= value; }
    }
    public IEnumerator LogicalChildren => EnumerateChildren().GetEnumerator();

    public ChildEnumerable EnumerateChildren(HashSet<DependencyObject>? siblingScratch = null) => new(Target, siblingScratch);

    internal readonly struct ChildEnumerable(DependencyObject target, HashSet<DependencyObject>? siblingScratch) : IEnumerable<CssNode>
    {
        public ChildEnumerator GetEnumerator() => new(target, siblingScratch);
        IEnumerator<CssNode> IEnumerable<CssNode>.GetEnumerator() => GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // Keep foreach allocation-free for leaf controls while retaining lazy enumeration
    // for callers that inspect siblings or interrupt a document walk.
    internal struct ChildEnumerator(DependencyObject target, HashSet<DependencyObject>? siblingScratch) : IEnumerator<CssNode>
    {
        private enum Source { BeforeAuthored, Authored, Logical, Visual, Finished }

        private Source _source;
        private IEnumerator? _children;
        private int _visualIndex;
        private DependencyObject? _firstChild;
        private HashSet<DependencyObject>? _additionalChildren;

        public CssNode Current { get; private set; } = null!;
        object IEnumerator.Current => Current;

        public bool MoveNext()
        {
            while (_source < Source.Visual)
            {
                while (_children?.MoveNext() == true)
                {
                    var candidate = _children.Current;
                    if (candidate is CssXmlElement xml && target is CssXmlElement)
                    {
                        Current = Get(xml);
                        return true;
                    }
                    if (candidate is FrameworkElement or FrameworkContentElement &&
                        TrySetCurrent((DependencyObject)candidate))
                        return true;
                }

                ReleaseEnumerator();
                _source++;
                _children = _source switch
                {
                    Source.Authored => GetAuthoredChildren(target)?.GetEnumerator(),
                    Source.Logical => GetLogicalChildren(target),
                    _ => null,
                };
            }

            if (_source == Source.Visual && target is Visual visual)
            {
                while (_visualIndex < VisualTreeHelper.GetChildrenCount(visual))
                {
                    if (VisualTreeHelper.GetChild(visual, _visualIndex++) is FrameworkElement child &&
                        child is not ICssAnonymousBox and not ICssGeneratedContentBox and not ICssStyledBox and not CssGeneratedText &&
                        TrySetCurrent(child))
                        return true;
                }
            }

            _source = Source.Finished;
            return false;
        }

        private bool TrySetCurrent(DependencyObject child)
        {
            // Leaf and single-child controls only need one identity check.
            if (_firstChild is null)
                _firstChild = child;
            else if (ReferenceEquals(_firstChild, child) ||
                !(_additionalChildren ??= siblingScratch ?? new(ReferenceEqualityComparer.Instance)).Add(child))
                return false;

            Current = Get(child);
            return true;
        }

        private void ReleaseEnumerator()
        {
            (_children as IDisposable)?.Dispose();
            _children = null;
        }

        public void Dispose()
        {
            ReleaseEnumerator();
            if (siblingScratch is not null && _additionalChildren is not null)
                siblingScratch.Clear();
            _source = Source.Finished;
        }

        public void Reset() => throw new NotSupportedException();
    }

    // Logical registration appends even when an authored collection inserts
    // earlier. Structural selectors must follow the actual document order.
    private static IEnumerable? GetAuthoredChildren(DependencyObject target) => target switch
    {
        CssXmlElement xml => xml.Children,
        Panel panel => panel.Children,
        // A document proxy borrows nodes that are still owned by the original Paragraph.
        TextBlock { IsDocumentParagraph: false, CssOriginalInlines: { } inlines } => inlines,
        FlowDocument document => document.Blocks,
        Section section => section.Blocks,
        Jalium.UI.Documents.List list => list.ListItems,
        ListItem item => item.Blocks,
        Table table => table.Columns.Cast<DependencyObject>().Concat(table.RowGroups),
        TableRowGroup group => group.Rows,
        TableRow row => row.Cells,
        TableCell cell => cell.Blocks,
        BlockUIContainer { Child: { } blockChild } => new[] { blockChild },
        Paragraph paragraph => paragraph.Inlines,
        Span span => span.Inlines,
        InlineUIContainer { Child: { } inlineChild } => new[] { inlineChild },
        _ => null,
    };

    private static IEnumerator? GetLogicalChildren(DependencyObject target) => target switch
    {
        FrameworkElement element => element.LogicalChildren,
        FrameworkContentElement content => content.LogicalChildren,
        _ => null,
    };
}
