using System.Collections.Specialized;
using Jalium.UI.Automation;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Controls.Navigation;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Navigation;
using IExpandCollapseProvider = Jalium.UI.Automation.Provider.IExpandCollapseProvider;
using IInvokeProvider = Jalium.UI.Automation.Provider.IInvokeProvider;
using IRangeValueProvider = Jalium.UI.Automation.Provider.IRangeValueProvider;
using ISelectionItemProvider = Jalium.UI.Automation.Provider.ISelectionItemProvider;
using ISelectionProvider = Jalium.UI.Automation.Provider.ISelectionProvider;
using IToggleProvider = Jalium.UI.Automation.Provider.IToggleProvider;
using IValueProvider = Jalium.UI.Automation.Provider.IValueProvider;

namespace Jalium.UI.Automation.Peers;

#region Expander / GroupBox

/// <summary>
/// Exposes Expander types to UI Automation.
/// </summary>
public sealed class ExpanderAutomationPeer : FrameworkElementAutomationPeer, IExpandCollapseProvider
{
    public ExpanderAutomationPeer(Expander owner) : base(owner) { }

    private Expander ExpanderOwner => (Expander)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Group;

    protected override string GetClassNameCore() => nameof(Expander);

    protected override string GetNameCore()
    {
        var header = ExpanderOwner.Header;
        if (header is string text) return text;
        return header?.ToString() ?? base.GetNameCore();
    }

    protected override object? GetPatternCore(PatternInterface patternInterface)
    {
        if (patternInterface == PatternInterface.ExpandCollapse)
            return this;
        return base.GetPatternCore(patternInterface);
    }

    public ExpandCollapseState ExpandCollapseState =>
        ExpanderOwner.IsExpanded ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

    public void Expand()
    {
        if (!IsEnabled()) throw new InvalidOperationException("Cannot expand a disabled Expander.");
        ExpanderOwner.IsExpanded = true;
    }

    public void Collapse()
    {
        if (!IsEnabled()) throw new InvalidOperationException("Cannot collapse a disabled Expander.");
        ExpanderOwner.IsExpanded = false;
    }
}

/// <summary>
/// Exposes GroupBox types to UI Automation.
/// </summary>
public sealed class GroupBoxAutomationPeer : FrameworkElementAutomationPeer
{
    public GroupBoxAutomationPeer(GroupBox owner) : base(owner) { }

    private GroupBox GroupBoxOwner => (GroupBox)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Group;

    protected override string GetClassNameCore() => nameof(GroupBox);

    protected override string GetNameCore()
    {
        var header = GroupBoxOwner.Header;
        if (header is string text) return text;
        return header?.ToString() ?? base.GetNameCore();
    }
}

#endregion

#region Image / TextBlock / ToolTip

/// <summary>
/// Exposes Image types to UI Automation.
/// </summary>
public sealed class ImageAutomationPeer : FrameworkElementAutomationPeer
{
    public ImageAutomationPeer(Image owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Image;

    protected override string GetClassNameCore() => nameof(Image);
}

/// <summary>
/// Exposes TextBlock types to UI Automation.
/// </summary>
public sealed class TextBlockAutomationPeer : FrameworkElementAutomationPeer
{
    public TextBlockAutomationPeer(TextBlock owner) : base(owner) { }

    private TextBlock TextBlockOwner => (TextBlock)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Text;

    protected override string GetClassNameCore() => nameof(TextBlock);

    protected override string GetNameCore()
        => TextBlockOwner.DisplayExposedText;
}

/// <summary>
/// Exposes ToolTip types to UI Automation.
/// </summary>
public sealed class ToolTipAutomationPeer : FrameworkElementAutomationPeer
{
    public ToolTipAutomationPeer(ToolTip owner) : base(owner) { }

    private ToolTip ToolTipOwner => (ToolTip)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.ToolTip;

    protected override string GetClassNameCore() => nameof(ToolTip);

    protected override string GetNameCore()
    {
        var content = ToolTipOwner.Content;
        if (content is string text) return text;
        return content?.ToString() ?? base.GetNameCore();
    }
}

#endregion

#region HyperlinkButton / RepeatButton / Thumb / GridSplitter

/// <summary>
/// Exposes HyperlinkButton types to UI Automation.
/// </summary>
public sealed class HyperlinkButtonAutomationPeer : ButtonBaseAutomationPeer
{
    public HyperlinkButtonAutomationPeer(HyperlinkButton owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Hyperlink;

    protected override string GetClassNameCore() => nameof(HyperlinkButton);
}

/// <summary>
/// Exposes RepeatButton types to UI Automation.
/// </summary>
public sealed class RepeatButtonAutomationPeer : ButtonBaseAutomationPeer, Jalium.UI.Automation.Provider.IInvokeProvider
{
    public RepeatButtonAutomationPeer(RepeatButton owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Button;

    protected override string GetClassNameCore() => nameof(RepeatButton);
}

/// <summary>
/// Exposes Thumb types to UI Automation.
/// </summary>
public class ThumbAutomationPeer : FrameworkElementAutomationPeer
{
    public ThumbAutomationPeer(Thumb owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Thumb;

    protected override string GetClassNameCore() => nameof(Thumb);
}

/// <summary>
/// Exposes GridSplitter types to UI Automation.
/// </summary>
public class GridSplitterAutomationPeer : ThumbAutomationPeer, Jalium.UI.Automation.Provider.ITransformProvider
{
    public GridSplitterAutomationPeer(GridSplitter owner) : base(owner) { }

    public override object? GetPattern(PatternInterface patternInterface) => GetPatternCore(patternInterface);

    protected override string GetClassNameCore() => nameof(GridSplitter);

    protected override object? GetPatternCore(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.Transform ? this : base.GetPatternCore(patternInterface);

    bool Jalium.UI.Automation.Provider.ITransformProvider.CanMove => true;

    bool Jalium.UI.Automation.Provider.ITransformProvider.CanResize => false;

    bool Jalium.UI.Automation.Provider.ITransformProvider.CanRotate => false;

    void Jalium.UI.Automation.Provider.ITransformProvider.Move(double x, double y)
    {
        if (!IsEnabled())
            throw new InvalidOperationException("Cannot move a disabled grid splitter.");
        if (!double.IsFinite(x))
            throw new ArgumentOutOfRangeException(nameof(x));
        if (!double.IsFinite(y))
            throw new ArgumentOutOfRangeException(nameof(y));

        ((GridSplitter)Owner).KeyboardMoveSplitter(x, y);
    }

    void Jalium.UI.Automation.Provider.ITransformProvider.Resize(double width, double height) =>
        throw new InvalidOperationException("Grid splitters cannot be resized through automation.");

    void Jalium.UI.Automation.Provider.ITransformProvider.Rotate(double degrees) =>
        throw new InvalidOperationException("Grid splitters cannot be rotated through automation.");
}

#endregion

#region RichTextBox

/// <summary>
/// Exposes RichTextBox types to UI Automation.
/// </summary>
public class RichTextBoxAutomationPeer : TextAutomationPeer, IAutomationTextProviderSource, IAutomationTextViewSource, IAutomationTextStyleSource, IAutomationTextValueSource
{
    private readonly Jalium.UI.Automation.Provider.ITextProvider _textProvider;

    public RichTextBoxAutomationPeer(RichTextBox owner) : base(owner)
        => _textProvider = new Jalium.UI.Automation.Provider.AutomationTextProvider(this, this);

    private RichTextBox RichTextBoxOwner => (RichTextBox)Owner;

    IReadOnlyList<AutomationTextStyleSpan> IAutomationTextStyleSource.GetTextStyles() => RichTextBoxOwner.GetAutomationTextStyles();

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Document;

    protected override string GetClassNameCore() => nameof(RichTextBox);

    protected override object? GetPatternCore(PatternInterface patternInterface)
        => patternInterface == PatternInterface.Text ? _textProvider : base.GetPatternCore(patternInterface);

    string IAutomationTextProviderSource.Text => RichTextBoxOwner.AutomationDocumentText;
    int IAutomationTextProviderSource.SelectionStart => RichTextBoxOwner.AutomationDocumentOffset(RichTextBoxOwner.Selection.Start.DocumentOffset);
    int IAutomationTextProviderSource.SelectionLength =>
        RichTextBoxOwner.AutomationDocumentOffset(RichTextBoxOwner.Selection.End.DocumentOffset) - RichTextBoxOwner.AutomationDocumentOffset(RichTextBoxOwner.Selection.Start.DocumentOffset);
    bool IAutomationTextProviderSource.IsReadOnly => RichTextBoxOwner.IsReadOnly;
    SupportedTextSelection IAutomationTextProviderSource.SupportedTextSelection => SupportedTextSelection.Single;
    void IAutomationTextProviderSource.Select(int start, int length)
        => RichTextBoxOwner.SelectAutomationDocumentText(start, length);
    void IAutomationTextProviderSource.ScrollIntoView(int start, int length)
        => RichTextBoxOwner.ScrollToAutomationOffset(start);

    int IAutomationTextViewSource.CaretIndex => RichTextBoxOwner.AutomationDocumentOffset(RichTextBoxOwner.CaretPosition?.DocumentOffset ?? 0);
    bool IAutomationTextViewSource.CaretHasBackwardAffinity => RichTextBoxOwner.CaretPosition?.LogicalDirection == Documents.LogicalDirection.Backward;
    Rect IAutomationTextViewSource.TextViewport => RichTextBoxOwner.AutomationTextViewport;
    IReadOnlyList<AutomationTextLine> IAutomationTextViewSource.GetTextLines() => RichTextBoxOwner.GetAutomationTextLines();
    bool IAutomationTextViewSource.TryGetInsertionIndex(Point localPoint, out int index)
        => RichTextBoxOwner.TryGetAutomationInsertionIndex(localPoint, out index);
    bool IAutomationTextViewSource.ReplaceSelection(string text) => IsEnabled() && !RichTextBoxOwner.IsReadOnly
        && RichTextBoxOwner.ReplaceAutomationSelection(text);

    bool IAutomationTextValueSource.TrySetValue(string text) => IsEnabled() && !RichTextBoxOwner.IsReadOnly
        && RichTextBoxOwner.ReplaceAutomationText(text);

    IReadOnlyList<Rect> IAutomationTextProviderSource.GetBoundingRectangles(int start, int length)
        => AutomationVisibility.ClipRectangles(RichTextBoxOwner, GetTextBounds(start, length));

    private IReadOnlyList<Rect> GetTextBounds(int start, int length)
    {
        var support = (IImeSupport)RichTextBoxOwner;
        string text = RichTextBoxOwner.AutomationDocumentText;
        if (!ImeTextEncoding.TryNormalizeUtf16Range(text, start, length, out start, out length))
            return Array.Empty<Rect>();
        if (RichTextBoxOwner.CssAutomationBounds(start, length) is { } css)
            return css.Select(rect => Rect.Intersect(rect, RichTextBoxOwner.AutomationTextViewport))
                .Where(rect => !rect.IsEmpty && rect.Width > 0 && rect.Height > 0).ToArray();
        var rectangles = new List<Rect>();
        if (text.Length == 0)
        {
            var emptyCaret = Rect.Intersect(RichTextBoxOwner.GetImeCaretRectangle(), RichTextBoxOwner.AutomationTextViewport);
            return !emptyCaret.IsEmpty && emptyCaret.Width > 0 && emptyCaret.Height > 0 ? [emptyCaret] : [];
        }
        int end = start + length;
        do
        {
            if (!support.TryGetImeTextRangeGeometry(start, end - start, false, out var geometry)) break;
            Rect rectangle = geometry.Rectangle;
            if (rectangle.Width <= 0) rectangle = new(rectangle.X, rectangle.Y, 1, rectangle.Height);
            var clipped = Rect.Intersect(rectangle, RichTextBoxOwner.AutomationTextViewport);
            if (!clipped.IsEmpty && clipped.Width > 0 && clipped.Height > 0) rectangles.Add(clipped);
            int next = geometry.Start + geometry.Length;
            if (next <= start) break;
            start = next;
        }
        while (start < end);
        return rectangles;
    }
}

#endregion

#region ListView

/// <summary>
/// Exposes ListView types to UI Automation.
/// </summary>
public class ListViewAutomationPeer : ListBoxAutomationPeer
{
    private IViewAutomationPeer? _viewAutomationPeer;
    private ViewBase? _automationView;

    public ListViewAutomationPeer(ListView owner) : base(owner)
    {
        _automationView = owner.View;
        _viewAutomationPeer = owner.View?.GetAutomationPeer(owner);
    }

    private ListView ListViewOwner => (ListView)Owner;

    protected internal IViewAutomationPeer? ViewAutomationPeer
    {
        get => _viewAutomationPeer;
        set => _viewAutomationPeer = value;
    }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => EnsureViewAutomationPeer()?.GetAutomationControlType() ?? AutomationControlType.List;

    protected override string GetClassNameCore() => nameof(ListView);

    protected override ItemAutomationPeer CreateItemAutomationPeer(object item) =>
        EnsureViewAutomationPeer()?.CreateItemAutomationPeer(item) as ItemAutomationPeer ?? new ListBoxItemAutomationPeer(item, this);

    protected override object? GetPatternCore(PatternInterface patternInterface)
    {
        object? viewPattern = EnsureViewAutomationPeer()?.GetPattern(patternInterface);
        if (viewPattern != null)
            return viewPattern;

        if (patternInterface == PatternInterface.Selection)
            return this;
        return base.GetPatternCore(patternInterface);
    }

    protected override List<AutomationPeer> GetChildrenCore()
    {
        List<AutomationPeer> children = base.GetChildrenCore();
        return EnsureViewAutomationPeer()?.GetChildren(children) ?? children;
    }

    internal void NotifyItemsChanged(NotifyCollectionChangedEventArgs e) =>
        EnsureViewAutomationPeer()?.ItemsChanged(e);

    private IViewAutomationPeer? EnsureViewAutomationPeer()
    {
        ViewBase? currentView = ListViewOwner.View;
        if (!ReferenceEquals(_automationView, currentView))
        {
            _viewAutomationPeer?.ViewDetached();
            _automationView = currentView;
            _viewAutomationPeer = currentView?.GetAutomationPeer(ListViewOwner);
        }

        return _viewAutomationPeer;
    }

    public override AutomationPeer[] GetSelection() => base.GetSelection();
    public override bool IsSelectionRequired => false;
    public override bool CanSelectMultiple => ListViewOwner.SelectionMode != SelectionMode.Single;
}

#endregion

#region DatePicker / Calendar / TimePicker

/// <summary>
/// Exposes DatePicker types to UI Automation.
/// </summary>
public sealed partial class DatePickerAutomationPeer : FrameworkElementAutomationPeer,
    Jalium.UI.Automation.Provider.IExpandCollapseProvider,
    Jalium.UI.Automation.Provider.IValueProvider
{
    public DatePickerAutomationPeer(DatePicker owner) : base(owner) { }

    private DatePicker DatePickerOwner => (DatePicker)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Custom;

    protected override string GetClassNameCore() => nameof(DatePicker);

    protected override string GetNameCore()
    {
        var header = DatePickerOwner.Header;
        if (header is string text) return text;
        return header?.ToString() ?? base.GetNameCore();
    }

    protected override object? GetPatternCore(PatternInterface patternInterface)
    {
        if (patternInterface is PatternInterface.Value or PatternInterface.ExpandCollapse)
            return this;
        return base.GetPatternCore(patternInterface);
    }

    ExpandCollapseState Jalium.UI.Automation.Provider.IExpandCollapseProvider.ExpandCollapseState =>
        DatePickerOwner.IsDropDownOpen ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

    void Jalium.UI.Automation.Provider.IExpandCollapseProvider.Expand()
    {
        if (!IsEnabled())
            throw new InvalidOperationException("Cannot expand a disabled DatePicker.");
        DatePickerOwner.IsDropDownOpen = true;
    }

    void Jalium.UI.Automation.Provider.IExpandCollapseProvider.Collapse()
    {
        if (!IsEnabled())
            throw new InvalidOperationException("Cannot collapse a disabled DatePicker.");
        DatePickerOwner.IsDropDownOpen = false;
    }

    public string Value => DatePickerOwner.SelectedDate?.ToString("d") ?? string.Empty;
    public bool IsReadOnly => !IsEnabled();

    public void SetValue(string value)
    {
        if (!IsEnabled())
            throw new InvalidOperationException("Cannot set value on a disabled DatePicker.");
        if (DateTime.TryParse(value, out var date))
            DatePickerOwner.SelectedDate = date;
    }
}

/// <summary>
/// Exposes Calendar types to UI Automation.
/// </summary>
public sealed partial class CalendarAutomationPeer : FrameworkElementAutomationPeer,
    Jalium.UI.Automation.Provider.IGridProvider,
    Jalium.UI.Automation.Provider.IItemContainerProvider,
    Jalium.UI.Automation.Provider.IMultipleViewProvider,
    Jalium.UI.Automation.Provider.ISelectionProvider,
    Jalium.UI.Automation.Provider.ITableProvider
{
    private readonly Dictionary<DateTime, DateTimeAutomationPeer> _datePeers = [];
    private readonly Dictionary<DayOfWeek, CalendarHeaderAutomationPeer> _headerPeers = [];

    public CalendarAutomationPeer(Calendar owner) : base(owner) { }

    private Calendar CalendarOwner => (Calendar)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Calendar;

    protected override string GetClassNameCore() => nameof(Calendar);

    protected override object? GetPatternCore(PatternInterface patternInterface) => patternInterface switch
    {
        PatternInterface.Grid or PatternInterface.ItemContainer or PatternInterface.MultipleView or
        PatternInterface.Selection or PatternInterface.Table => this,
        _ => base.GetPatternCore(patternInterface),
    };

    protected override List<AutomationPeer> GetChildrenCore()
    {
        var children = new List<AutomationPeer>();
        if (CalendarOwner.DisplayMode == CalendarMode.Month)
        {
            for (int column = 0; column < 7; column++)
                children.Add(GetHeaderPeer(GetHeaderDay(column)));
        }

        children.AddRange(GetVisibleDates().Select(GetDatePeer));
        return children;
    }

    int Jalium.UI.Automation.Provider.IGridProvider.RowCount =>
        CalendarOwner.DisplayMode == CalendarMode.Month ? 6 : 3;

    int Jalium.UI.Automation.Provider.IGridProvider.ColumnCount =>
        CalendarOwner.DisplayMode == CalendarMode.Month ? 7 : 4;

    Jalium.UI.Automation.Provider.IRawElementProviderSimple? Jalium.UI.Automation.Provider.IGridProvider.GetItem(int row, int column)
    {
        int columns = CalendarOwner.DisplayMode == CalendarMode.Month ? 7 : 4;
        int rows = CalendarOwner.DisplayMode == CalendarMode.Month ? 6 : 3;
        if ((uint)row >= (uint)rows || (uint)column >= (uint)columns)
            throw new ArgumentOutOfRangeException(row < 0 || row >= rows ? nameof(row) : nameof(column));

        DateTime value = GetVisibleDates()[row * columns + column];
        return ProviderFromPeer(GetDatePeer(value));
    }

    Jalium.UI.Automation.Provider.IRawElementProviderSimple? Jalium.UI.Automation.Provider.IItemContainerProvider.FindItemByProperty(
        Jalium.UI.Automation.Provider.IRawElementProviderSimple? startAfterProvider, int propertyId, object? value)
    {
        IReadOnlyList<DateTime> visibleDates = GetVisibleDates();
        int startIndex = -1;
        if (startAfterProvider is not null)
        {
            AutomationPeer startPeer = PeerFromProvider(startAfterProvider);
            if (startPeer is not DateTimeAutomationPeer datePeer || !ReferenceEquals(datePeer.GetParent(), this))
                return null;
            startIndex = IndexOfDate(visibleDates, datePeer.Value);
            if (startIndex < 0)
                return null;
        }

        for (int index = startIndex + 1; index < visibleDates.Count; index++)
        {
            DateTimeAutomationPeer peer = GetDatePeer(visibleDates[index]);
            if (MatchesCalendarProperty(peer, propertyId, value))
                return ProviderFromPeer(peer);
        }

        return null;
    }

    int Jalium.UI.Automation.Provider.IMultipleViewProvider.CurrentView => (int)CalendarOwner.DisplayMode;
    int[] Jalium.UI.Automation.Provider.IMultipleViewProvider.GetSupportedViews() => [0, 1, 2];
    string Jalium.UI.Automation.Provider.IMultipleViewProvider.GetViewName(int viewId)
    {
        if (!Enum.IsDefined(typeof(CalendarMode), viewId))
            throw new ArgumentOutOfRangeException(nameof(viewId));
        return ((CalendarMode)viewId).ToString();
    }

    void Jalium.UI.Automation.Provider.IMultipleViewProvider.SetCurrentView(int viewId)
    {
        if (!Enum.IsDefined(typeof(CalendarMode), viewId))
            throw new ArgumentOutOfRangeException(nameof(viewId));
        CalendarOwner.DisplayMode = (CalendarMode)viewId;
        ResetChildrenCache();
    }

    bool Jalium.UI.Automation.Provider.ISelectionProvider.CanSelectMultiple =>
        CalendarOwner.SelectionMode is CalendarSelectionMode.SingleRange or CalendarSelectionMode.MultipleRange;
    bool Jalium.UI.Automation.Provider.ISelectionProvider.IsSelectionRequired => false;
    Jalium.UI.Automation.Provider.IRawElementProviderSimple[] Jalium.UI.Automation.Provider.ISelectionProvider.GetSelection() =>
        CalendarOwner.SelectedDates.Select(date => ProviderFromPeer(GetDatePeer(date))).ToArray();

    RowOrColumnMajor Jalium.UI.Automation.Provider.ITableProvider.RowOrColumnMajor => RowOrColumnMajor.RowMajor;
    Jalium.UI.Automation.Provider.IRawElementProviderSimple[] Jalium.UI.Automation.Provider.ITableProvider.GetColumnHeaders()
    {
        if (CalendarOwner.DisplayMode != CalendarMode.Month)
            return [];
        return Enumerable.Range(0, 7)
            .Select(column => ProviderFromPeer(GetHeaderPeer(GetHeaderDay(column))))
            .ToArray();
    }

    Jalium.UI.Automation.Provider.IRawElementProviderSimple[] Jalium.UI.Automation.Provider.ITableProvider.GetRowHeaders() => [];

    private DateTimeAutomationPeer GetDatePeer(DateTime value)
    {
        value = value.Date;
        if (!_datePeers.TryGetValue(value, out DateTimeAutomationPeer? peer))
        {
            peer = new DateTimeAutomationPeer(value, this);
            _datePeers.Add(value, peer);
        }

        return peer;
    }

    private CalendarHeaderAutomationPeer GetHeaderPeer(DayOfWeek day)
    {
        if (!_headerPeers.TryGetValue(day, out CalendarHeaderAutomationPeer? peer))
        {
            peer = new CalendarHeaderAutomationPeer(
                System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(day),
                this);
            _headerPeers.Add(day, peer);
        }

        return peer;
    }

    private DayOfWeek GetHeaderDay(int column) =>
        (DayOfWeek)(((int)CalendarOwner.FirstDayOfWeek + column) % 7);

    private IReadOnlyList<DateTime> GetVisibleDates()
    {
        var result = new DateTime[CalendarOwner.DisplayMode == CalendarMode.Month ? 42 : 12];
        if (CalendarOwner.DisplayMode == CalendarMode.Month)
        {
            DateTime firstOfMonth = new(CalendarOwner.DisplayDate.Year, CalendarOwner.DisplayDate.Month, 1);
            int offset = ((int)firstOfMonth.DayOfWeek - (int)CalendarOwner.FirstDayOfWeek + 7) % 7;
            DateTime firstCell = SafeAddDays(firstOfMonth, -offset);
            for (int index = 0; index < result.Length; index++)
                result[index] = SafeAddDays(firstCell, index);
        }
        else if (CalendarOwner.DisplayMode == CalendarMode.Year)
        {
            for (int index = 0; index < result.Length; index++)
                result[index] = new DateTime(CalendarOwner.DisplayDate.Year, index + 1, 1);
        }
        else
        {
            int decadeStart = CalendarOwner.DisplayDate.Year - CalendarOwner.DisplayDate.Year % 10;
            int firstYear = Math.Clamp(decadeStart - 1, DateTime.MinValue.Year, DateTime.MaxValue.Year - 11);
            for (int index = 0; index < result.Length; index++)
                result[index] = new DateTime(firstYear + index, 1, 1);
        }

        return result;
    }

    private static DateTime SafeAddDays(DateTime value, int days)
    {
        try
        {
            return value.AddDays(days);
        }
        catch (ArgumentOutOfRangeException)
        {
            return days < 0 ? DateTime.MinValue : DateTime.MaxValue;
        }
    }

    private static int IndexOfDate(IReadOnlyList<DateTime> dates, DateTime value)
    {
        for (int index = 0; index < dates.Count; index++)
        {
            if (dates[index].Date == value.Date)
                return index;
        }

        return -1;
    }

    private static bool MatchesCalendarProperty(DateTimeAutomationPeer peer, int propertyId, object? value)
    {
        if (propertyId == 0)
            return value is null || Equals(peer.Value.Date, value is DateTime date ? date.Date : value);
        if (propertyId == AutomationProperty.NameProperty.Id)
            return string.Equals(peer.GetName(), value as string, StringComparison.CurrentCulture);
        if (propertyId == AutomationProperty.AutomationIdProperty.Id)
            return string.Equals(peer.GetAutomationId(), value as string, StringComparison.Ordinal);
        return value is DateTime expected && peer.Value.Date == expected.Date;
    }

    private sealed class CalendarHeaderAutomationPeer : AutomationPeer
    {
        private readonly string _name;
        private readonly CalendarAutomationPeer _parent;

        internal CalendarHeaderAutomationPeer(string name, CalendarAutomationPeer parent)
        {
            _name = name;
            _parent = parent;
        }

        public override object? GetPattern(PatternInterface patternInterface) => null;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.HeaderItem;
        protected override string GetClassNameCore() => "CalendarDayTitle";
        protected override string GetNameCore() => _name;
        protected override string GetAutomationIdCore() => _name;
        protected override string GetHelpTextCore() => string.Empty;
        protected override string GetAcceleratorKeyCore() => string.Empty;
        protected override string GetAccessKeyCore() => string.Empty;
        protected override string GetItemStatusCore() => string.Empty;
        protected override string GetItemTypeCore() => "DayOfWeek";
        protected override string GetLocalizedControlTypeCore() => "column header";
        protected override Rect GetBoundingRectangleCore() => Rect.Empty;
        protected override Point GetClickablePointCore() => new(double.NaN, double.NaN);
        protected override AutomationOrientation GetOrientationCore() => AutomationOrientation.None;
        protected override bool IsEnabledCore() => _parent.IsEnabled();
        protected override bool IsKeyboardFocusableCore() => false;
        protected override bool HasKeyboardFocusCore() => false;
        protected override bool IsOffscreenCore() => _parent.IsOffscreen();
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;
        protected override bool IsPasswordCore() => false;
        protected override bool IsRequiredForFormCore() => false;
        protected override AutomationPeer? GetLabeledByCore() => null;
        protected override AutomationPeer GetParentCore() => _parent;
        protected override List<AutomationPeer> GetChildrenCore() => [];
        protected override void SetFocusCore() { }
    }
}

/// <summary>
/// Exposes TimePicker types to UI Automation.
/// </summary>
public sealed class TimePickerAutomationPeer : FrameworkElementAutomationPeer, IValueProvider
{
    public TimePickerAutomationPeer(TimePicker owner) : base(owner) { }

    private TimePicker TimePickerOwner => (TimePicker)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Custom;

    protected override string GetClassNameCore() => nameof(TimePicker);

    protected override string GetNameCore()
    {
        var header = TimePickerOwner.Header;
        if (header is string text) return text;
        return header?.ToString() ?? base.GetNameCore();
    }

    protected override object? GetPatternCore(PatternInterface patternInterface)
    {
        if (patternInterface == PatternInterface.Value)
            return this;
        return base.GetPatternCore(patternInterface);
    }

    public string Value => TimePickerOwner.SelectedTime?.ToString(@"hh\:mm") ?? string.Empty;
    public bool IsReadOnly => !IsEnabled();

    public void SetValue(string value)
    {
        if (!IsEnabled())
            throw new InvalidOperationException("Cannot set value on a disabled TimePicker.");
        if (TimeSpan.TryParse(value, out var time))
            TimePickerOwner.SetCurrentValue(TimePicker.SelectedTimeProperty, time);
    }
}

#endregion

#region NavigationView

/// <summary>
/// Exposes NavigationView types to UI Automation.
/// </summary>
public sealed class NavigationViewAutomationPeer : FrameworkElementAutomationPeer, IExpandCollapseProvider, ISelectionProvider
{
    public NavigationViewAutomationPeer(NavigationView owner) : base(owner) { }

    private NavigationView NavViewOwner => (NavigationView)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Pane;

    protected override string GetClassNameCore() => nameof(NavigationView);

    protected override string GetNameCore()
    {
        var header = NavViewOwner.Header;
        if (header is string text) return text;
        return header?.ToString() ?? base.GetNameCore();
    }

    protected override object? GetPatternCore(PatternInterface patternInterface)
    {
        if (patternInterface == PatternInterface.ExpandCollapse)
            return this;
        if (patternInterface == PatternInterface.Selection)
            return this;
        return base.GetPatternCore(patternInterface);
    }

    public ExpandCollapseState ExpandCollapseState =>
        NavViewOwner.IsPaneOpen ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

    public void Expand()
    {
        if (!IsEnabled()) throw new InvalidOperationException("Cannot expand a disabled NavigationView.");
        NavViewOwner.SetCurrentValue(NavigationView.IsPaneOpenProperty, true);
    }

    public void Collapse()
    {
        if (!IsEnabled()) throw new InvalidOperationException("Cannot collapse a disabled NavigationView.");
        NavViewOwner.SetCurrentValue(NavigationView.IsPaneOpenProperty, false);
    }

    public AutomationPeer[] GetSelection() => NavViewOwner.SelectedItem is FrameworkElement selected &&
        FrameworkElementAutomationPeer.CreatePeerForElement(selected) is { } peer ? [peer] : [];
    public bool IsSelectionRequired => false;
    public bool CanSelectMultiple => false;

    Jalium.UI.Automation.Provider.IRawElementProviderSimple[] ISelectionProvider.GetSelection() =>
        GetSelection().Select(ProviderFromPeer).OfType<Jalium.UI.Automation.Provider.IRawElementProviderSimple>().ToArray();
}

/// <summary>
/// Exposes NavigationViewItem types to UI Automation.
/// </summary>
public sealed class NavigationViewItemAutomationPeer : FrameworkElementAutomationPeer, ISelectionItemProvider, IInvokeProvider
{
    public NavigationViewItemAutomationPeer(NavigationViewItem owner) : base(owner) { }

    private NavigationViewItem ItemOwner => (NavigationViewItem)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.ListItem;

    protected override string GetClassNameCore() => nameof(NavigationViewItem);

    protected override string GetNameCore()
    {
        var content = ItemOwner.Content;
        if (content is string text) return text;
        return content?.ToString() ?? base.GetNameCore();
    }

    protected override object? GetPatternCore(PatternInterface patternInterface)
    {
        if (patternInterface == PatternInterface.SelectionItem)
            return this;
        if (patternInterface == PatternInterface.Invoke)
            return this;
        return base.GetPatternCore(patternInterface);
    }

    public bool IsSelected => ItemOwner.IsSelected;

    private NavigationView? NavigationOwner
    {
        get
        {
            var parent = ItemOwner.VisualParent;
            while (parent != null)
            {
                if (parent is NavigationView navigation) return navigation;
                parent = (parent as FrameworkElement)?.VisualParent;
            }
            return null;
        }
    }

    public AutomationPeer SelectionContainer => NavigationOwner is { } navigation
        ? navigation.GetAutomationPeer() ?? new NavigationViewAutomationPeer(navigation)
        : null!;

    Jalium.UI.Automation.Provider.IRawElementProviderSimple? ISelectionItemProvider.SelectionContainer =>
        SelectionContainer is AutomationPeer peer ? ProviderFromPeer(peer) : null;

    public void Select()
    {
        EnsureEnabled();
        if (NavigationOwner is { } navigation) navigation.SelectedItem = ItemOwner;
        else ItemOwner.IsSelected = true;
    }
    public void AddToSelection() => Select();
    public void RemoveFromSelection() => ItemOwner.IsSelected = false;

    public void Invoke()
    {
        EnsureEnabled();
        ItemOwner.Focus();
        if (NavigationOwner is { } navigation) navigation.HandleItemClicked(ItemOwner);
        else ItemOwner.Invoke();
        RaiseAutomationEvent(AutomationEvents.InvokePatternOnInvoked);
    }

    private void EnsureEnabled()
    {
        if (!IsEnabled()) throw new InvalidOperationException("Cannot activate a disabled NavigationViewItem.");
    }
}

#endregion

#region NumberBox

/// <summary>
/// Exposes NumberBox types to UI Automation.
/// </summary>
public sealed class NumberBoxAutomationPeer : FrameworkElementAutomationPeer, IRangeValueProvider
{
    public NumberBoxAutomationPeer(NumberBox owner) : base(owner) { }

    private NumberBox NumberBoxOwner => (NumberBox)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Spinner;

    protected override string GetClassNameCore() => nameof(NumberBox);

    protected override string GetNameCore()
    {
        var owner = NumberBoxOwner;
        if (owner.FindName("PART_HeaderPresenter") is ContentPresenter)
        {
            var names = ItemContentAutomation.Children(owner, owner.Header, includeDefaultText: true)
                .Select(peer => peer.GetName()).Where(name => !string.IsNullOrEmpty(name));
            var presented = string.Join(" ", names);
            if (!string.IsNullOrEmpty(presented)) return presented;
        }
        if (owner.Header is UIElement element && element.GetAutomationPeer() is { } headerPeer)
            return headerPeer.GetName();
        return owner.Header?.ToString() ?? base.GetNameCore();
    }

    protected override object? GetPatternCore(PatternInterface patternInterface)
    {
        if (patternInterface == PatternInterface.RangeValue)
            return this;
        return base.GetPatternCore(patternInterface);
    }

    public double Value => NumberBoxOwner.Value;
    public double Minimum => NumberBoxOwner.Minimum;
    public double Maximum => NumberBoxOwner.Maximum;
    public double SmallChange => NumberBoxOwner.SmallChange;
    public double LargeChange => NumberBoxOwner.LargeChange;
    public bool IsReadOnly => NumberBoxOwner.IsReadOnly || !IsEnabled();

    public void SetValue(double value)
    {
        if (IsReadOnly)
            throw new InvalidOperationException("Cannot set value on a read-only or disabled NumberBox.");
        if (value < Minimum || value > Maximum)
            throw new ArgumentOutOfRangeException(nameof(value));
        NumberBoxOwner.Value = value;
    }
}

#endregion

#region ToggleSwitch

/// <summary>
/// Exposes ToggleSwitch types to UI Automation.
/// </summary>
public sealed class ToggleSwitchAutomationPeer : FrameworkElementAutomationPeer, IToggleProvider
{
    public ToggleSwitchAutomationPeer(ToggleSwitch owner) : base(owner) { }

    private ToggleSwitch SwitchOwner => (ToggleSwitch)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Custom;

    protected override string GetClassNameCore() => nameof(ToggleSwitch);

    protected override string GetNameCore()
    {
        var header = SwitchOwner.Header;
        if (header is string text) return text;
        return header?.ToString() ?? base.GetNameCore();
    }

    protected override object? GetPatternCore(PatternInterface patternInterface)
    {
        if (patternInterface == PatternInterface.Toggle)
            return this;
        return base.GetPatternCore(patternInterface);
    }

    public ToggleState ToggleState =>
        SwitchOwner.IsOn ? ToggleState.On : ToggleState.Off;

    public void Toggle()
    {
        if (!IsEnabled())
            throw new InvalidOperationException("Cannot toggle a disabled ToggleSwitch.");
        SwitchOwner.IsOn = !SwitchOwner.IsOn;
    }
}

#endregion

#region ColorPicker / InfoBar

/// <summary>
/// Exposes ColorSpectrum types to UI Automation.
/// </summary>
public sealed class ColorSpectrumAutomationPeer : FrameworkElementAutomationPeer, IValueProvider
{
    public ColorSpectrumAutomationPeer(ColorSpectrum owner) : base(owner) { }

    private ColorSpectrum SpectrumOwner => (ColorSpectrum)Owner;
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Custom;
    protected override string GetClassNameCore() => nameof(ColorSpectrum);
    protected override object? GetPatternCore(PatternInterface patternInterface)
        => patternInterface == PatternInterface.Value ? this : base.GetPatternCore(patternInterface);

    public string Value => SpectrumOwner.SelectedColor.ToString();
    public bool IsReadOnly => !IsEnabled();

    public void SetValue(string value)
    {
        if (!IsEnabled())
            throw new InvalidOperationException("Cannot set value on a disabled ColorSpectrum.");
        if (!ColorPickerColorMath.TryParseHex(value, 255, out var color))
            throw new ArgumentException("Expected #RRGGBB or #AARRGGBB.", nameof(value));
        var hsv = ColorPickerColorMath.ToHsv(color, SpectrumOwner.Hue);
        SpectrumOwner.SetCurrentValue(ColorSpectrum.HueProperty, hsv.Hue);
        SpectrumOwner.SetCurrentValue(ColorSpectrum.SaturationProperty, hsv.Saturation);
        SpectrumOwner.SetCurrentValue(ColorSpectrum.ValueProperty, hsv.Value);
    }
}

/// <summary>Exposes ColorPicker types to UI Automation.</summary>
public sealed class ColorPickerAutomationPeer : FrameworkElementAutomationPeer, IValueProvider
{
    public ColorPickerAutomationPeer(ColorPicker owner) : base(owner) { }

    private ColorPicker PickerOwner => (ColorPicker)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Custom;

    protected override string GetClassNameCore() => nameof(ColorPicker);

    protected override object? GetPatternCore(PatternInterface patternInterface)
    {
        if (patternInterface == PatternInterface.Value)
            return this;
        return base.GetPatternCore(patternInterface);
    }

    public string Value => PickerOwner.Color.ToString();
    public bool IsReadOnly => !IsEnabled();

    public void SetValue(string value)
    {
        if (!IsEnabled())
            throw new InvalidOperationException("Cannot set value on a disabled ColorPicker.");
        if (!PickerOwner.TrySetColor(value))
            throw new ArgumentException("Expected #RRGGBB or #AARRGGBB.", nameof(value));
    }
}

/// <summary>
/// Exposes InfoBar types to UI Automation.
/// </summary>
public sealed class InfoBarAutomationPeer : FrameworkElementAutomationPeer
{
    public InfoBarAutomationPeer(InfoBar owner) : base(owner) { }

    private InfoBar InfoBarOwner => (InfoBar)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Group;

    protected override string GetClassNameCore() => nameof(InfoBar);

    protected override string GetNameCore()
        => InfoBarOwner.Title ?? InfoBarOwner.Message ?? base.GetNameCore();
}

/// <summary>
/// Exposes ToastNotificationItem types to UI Automation.
/// </summary>
public sealed class ToastNotificationItemAutomationPeer : FrameworkElementAutomationPeer
{
    public ToastNotificationItemAutomationPeer(ToastNotificationItem owner) : base(owner) { }

    private ToastNotificationItem ToastOwner => (ToastNotificationItem)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Group;

    protected override string GetClassNameCore() => nameof(ToastNotificationItem);

    protected override string GetNameCore()
        => ToastOwner.Title ?? ToastOwner.Message ?? base.GetNameCore();
}

/// <summary>
/// Exposes ToastNotificationHost types to UI Automation.
/// </summary>
public sealed class ToastNotificationHostAutomationPeer : FrameworkElementAutomationPeer
{
    public ToastNotificationHostAutomationPeer(ToastNotificationHost owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Group;

    protected override string GetClassNameCore() => nameof(ToastNotificationHost);
}

#endregion

#region AutoCompleteBox

/// <summary>
/// Exposes AutoCompleteBox types to UI Automation.
/// </summary>
public sealed class AutoCompleteBoxAutomationPeer : TextBoxAutomationPeer, IExpandCollapseProvider
{
    public AutoCompleteBoxAutomationPeer(AutoCompleteBox owner) : base(owner) { }
    private AutoCompleteBox AutoCompleteOwner => (AutoCompleteBox)Owner;
    protected override string GetClassNameCore() => nameof(AutoCompleteBox);
    protected override string GetNameCore()
    {
        var name = Jalium.UI.Automation.AutomationProperties.GetName(Owner);
        return !string.IsNullOrEmpty(name) ? name : base.GetNameCore();
    }
    protected override object? GetPatternCore(PatternInterface patternInterface)
        => patternInterface == PatternInterface.ExpandCollapse ? this : base.GetPatternCore(patternInterface);
    public ExpandCollapseState ExpandCollapseState => AutoCompleteOwner.IsDropDownOpen && AutoCompleteOwner.HasSuggestions
        ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
    public void Expand()
    {
        if (!IsEnabled()) throw new InvalidOperationException("Cannot expand a disabled AutoCompleteBox.");
        AutoCompleteOwner.SetCurrentValue(AutoCompleteBox.IsDropDownOpenProperty, true);
    }
    public void Collapse()
    {
        if (!IsEnabled()) throw new InvalidOperationException("Cannot collapse a disabled AutoCompleteBox.");
        AutoCompleteOwner.SetCurrentValue(AutoCompleteBox.IsDropDownOpenProperty, false);
    }
}

#endregion

#region WebView / Popup / Viewbox

/// <summary>
/// Exposes WebView types to UI Automation.
/// </summary>
public sealed class WebViewAutomationPeer : FrameworkElementAutomationPeer
{
    public WebViewAutomationPeer(WebView owner) : base(owner) { }

    private WebView WebViewOwner => (WebView)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Pane;

    protected override string GetClassNameCore() => nameof(WebView);

    protected override string GetNameCore()
        => WebViewOwner.DocumentTitle ?? base.GetNameCore();
}

/// <summary>
/// Exposes Popup types to UI Automation.
/// </summary>
public sealed class PopupAutomationPeer : FrameworkElementAutomationPeer
{
    public PopupAutomationPeer(Popup owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Window;

    protected override string GetClassNameCore() => nameof(Popup);

    protected override bool IsControlElementCore() => false;
}

/// <summary>
/// Exposes Viewbox types to UI Automation.
/// </summary>
public sealed class ViewboxAutomationPeer : FrameworkElementAutomationPeer
{
    public ViewboxAutomationPeer(Viewbox owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Group;

    protected override string GetClassNameCore() => nameof(Viewbox);

    protected override bool IsControlElementCore() => false;
}

#endregion

#region ItemsControl / ContentControl

/// <summary>
/// Exposes ContentControl types to UI Automation.
/// </summary>
public sealed class ContentControlAutomationPeer : FrameworkElementAutomationPeer
{
    public ContentControlAutomationPeer(ContentControl owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Group;

    protected override string GetClassNameCore() => nameof(ContentControl);

    protected override string GetNameCore()
    {
        var content = ((ContentControl)Owner).Content;
        if (content is string text) return text;
        return content?.ToString() ?? base.GetNameCore();
    }
}

#endregion

#region TitleBarButton

/// <summary>
/// Exposes TitleBarButton types to UI Automation.
/// </summary>
public sealed class TitleBarButtonAutomationPeer : ButtonBaseAutomationPeer, IInvokeProvider
{
    public TitleBarButtonAutomationPeer(TitleBarButton owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Button;

    protected override string GetClassNameCore() => nameof(TitleBarButton);

    protected override string GetNameCore() => CaptionName(((TitleBarButton)Owner).Kind);

    private string CaptionName(TitleBarButtonKind kind)
    {
        // Explicit AutomationProperties.Name is handled by AutomationPeer.
        // Preserve labeled custom content, but never announce PART_* IDs for
        // the built-in icon-only caption buttons.
        if (ButtonBaseOwner.Content is string { Length: > 0 } text) return text;
        if (ButtonBaseOwner.Content is FrameworkElement { Name.Length: > 0 } content) return content.Name;
        var (key, fallback) = kind switch
        {
            TitleBarButtonKind.Close => ("TitleBarCloseButtonName", "Close"),
            TitleBarButtonKind.Minimize => ("TitleBarMinimizeButtonName", "Minimize"),
            TitleBarButtonKind.Maximize => ("TitleBarMaximizeButtonName", "Maximize"),
            TitleBarButtonKind.Restore => ("TitleBarRestoreButtonName", "Restore"),
            _ => ("TitleBarButtonName", "Window button")
        };
        return ButtonBaseOwner.TryFindResource(key) is string { Length: > 0 } localized ? localized : fallback;
    }

    internal void OnKindChanged(TitleBarButtonKind oldKind)
    {
        if (!string.IsNullOrEmpty(AutomationProperties.GetName(Owner))) return;
        string oldName = CaptionName(oldKind), newName = GetName();
        if (oldName != newName) RaisePropertyChangedEvent(AutomationProperty.NameProperty, oldName, newName);
    }
}

#endregion

#region InkCanvas

/// <summary>
/// Exposes InkCanvas types to UI Automation.
/// </summary>
public sealed class InkCanvasAutomationPeer : FrameworkElementAutomationPeer
{
    public InkCanvasAutomationPeer(InkCanvas owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Custom;

    protected override string GetClassNameCore() => nameof(InkCanvas);

    protected override string GetLocalizedControlTypeCore() => "ink canvas";
}

#endregion

#region Label / Separator / UserControl

/// <summary>
/// Exposes Label types to UI Automation.
/// </summary>
public sealed class LabelAutomationPeer : FrameworkElementAutomationPeer
{
    public LabelAutomationPeer(Label owner) : base(owner) { }

    private Label LabelOwner => (Label)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Text;

    protected override string GetClassNameCore() => nameof(Label);

    protected override string GetNameCore()
    {
        var content = LabelOwner.Content;
        if (content is string text) return text;
        return content?.ToString() ?? base.GetNameCore();
    }
}

/// <summary>
/// Exposes Separator types to UI Automation.
/// </summary>
public sealed class SeparatorAutomationPeer : FrameworkElementAutomationPeer
{
    public SeparatorAutomationPeer(Separator owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Separator;

    protected override string GetClassNameCore() => nameof(Separator);

    protected override bool IsControlElementCore() => false;
}

/// <summary>
/// Exposes UserControl types to UI Automation.
/// </summary>
public sealed class UserControlAutomationPeer : FrameworkElementAutomationPeer
{
    public UserControlAutomationPeer(UserControl owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Custom;

    protected override string GetClassNameCore() => nameof(UserControl);
}

#endregion

#region StatusBar / ToolBar

/// <summary>
/// Exposes StatusBar types to UI Automation.
/// </summary>
public sealed class StatusBarAutomationPeer : FrameworkElementAutomationPeer
{
    public StatusBarAutomationPeer(Jalium.UI.Controls.Primitives.StatusBar owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.StatusBar;

    protected override string GetClassNameCore() => nameof(StatusBar);
}

/// <summary>
/// Exposes StatusBarItem types to UI Automation.
/// </summary>
public sealed class StatusBarItemAutomationPeer : FrameworkElementAutomationPeer
{
    public StatusBarItemAutomationPeer(Jalium.UI.Controls.Primitives.StatusBarItem owner) : base(owner) { }

    private Jalium.UI.Controls.Primitives.StatusBarItem ItemOwner =>
        (Jalium.UI.Controls.Primitives.StatusBarItem)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Custom;

    protected override string GetClassNameCore() => nameof(Jalium.UI.Controls.Primitives.StatusBarItem);

    protected override string GetNameCore()
    {
        var content = ItemOwner.Content;
        if (content is string text) return text;
        return content?.ToString() ?? base.GetNameCore();
    }
}

/// <summary>
/// Exposes ToolBar types to UI Automation.
/// </summary>
public sealed class ToolBarAutomationPeer : FrameworkElementAutomationPeer
{
    public ToolBarAutomationPeer(ToolBar owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.ToolBar;

    protected override string GetClassNameCore() => nameof(ToolBar);
}

#endregion

#region Frame / NavigationWindow

/// <summary>
/// Exposes Frame types to UI Automation.
/// </summary>
public sealed class FrameAutomationPeer : FrameworkElementAutomationPeer
{
    public FrameAutomationPeer(Frame owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Pane;

    protected override string GetClassNameCore() => nameof(Frame);
}

/// <summary>
/// Exposes NavigationWindow types to UI Automation.
/// </summary>
public class NavigationWindowAutomationPeer : WindowAutomationPeer
{
    public NavigationWindowAutomationPeer(NavigationWindow owner) : base(owner) { }

    private NavigationWindow NavWindowOwner => (NavigationWindow)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Window;

    protected override string GetClassNameCore() => nameof(NavigationWindow);

    protected override string GetNameCore()
        => NavWindowOwner.Title ?? base.GetNameCore();
}

#endregion

#region Viewport3D / DocumentViewer

/// <summary>
/// Exposes Viewport3D types to UI Automation.
/// </summary>
public sealed class Viewport3DAutomationPeer : FrameworkElementAutomationPeer
{
    public Viewport3DAutomationPeer(Viewport3D owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Custom;

    protected override string GetClassNameCore() => nameof(Viewport3D);

    protected override string GetLocalizedControlTypeCore() => "viewport 3D";
}

/// <summary>
/// Exposes DocumentViewer types to UI Automation.
/// </summary>
public class DocumentViewerAutomationPeer : DocumentViewerBaseAutomationPeer
{
    public DocumentViewerAutomationPeer(DocumentViewer owner) : base(owner) { }

    public override object? GetPattern(PatternInterface patternInterface) => base.GetPattern(patternInterface);

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Document;

    protected override string GetClassNameCore() => nameof(DocumentViewer);
}

#endregion

#region DataGrid Sub-elements

/// <summary>
/// Exposes DataGridRow types to UI Automation.
/// </summary>
public sealed class DataGridRowAutomationPeer : FrameworkElementAutomationPeer
{
    public DataGridRowAutomationPeer(DataGridRow owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.DataItem;

    protected override string GetClassNameCore() => nameof(DataGridRow);
}

/// <summary>
/// Exposes DataGridCell types to UI Automation.
/// </summary>
public sealed class DataGridCellAutomationPeer : FrameworkElementAutomationPeer
{
    public DataGridCellAutomationPeer(DataGridCell owner) : base(owner) { }

    private DataGridCell CellOwner => (DataGridCell)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Custom;

    protected override string GetClassNameCore() => nameof(DataGridCell);

    protected override string GetNameCore()
    {
        var content = CellOwner.Content;
        if (content is string text) return text;
        return content?.ToString() ?? base.GetNameCore();
    }
}

/// <summary>
/// Exposes DataGridColumnHeader types to UI Automation.
/// </summary>
public sealed partial class DataGridColumnHeaderAutomationPeer : ButtonBaseAutomationPeer
{
    public DataGridColumnHeaderAutomationPeer(Jalium.UI.Controls.Primitives.DataGridColumnHeader owner) : base(owner) { }

    private Jalium.UI.Controls.Primitives.DataGridColumnHeader HeaderOwner =>
        (Jalium.UI.Controls.Primitives.DataGridColumnHeader)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.HeaderItem;

    protected override string GetClassNameCore() => nameof(Jalium.UI.Controls.Primitives.DataGridColumnHeader);

    protected override string GetNameCore()
    {
        var content = HeaderOwner.Content;
        if (content is string text) return text;
        return content?.ToString() ?? base.GetNameCore();
    }
}

#endregion

#region GroupItem

/// <summary>
/// Exposes GroupItem types to UI Automation.
/// </summary>
public sealed class GroupItemAutomationPeer : FrameworkElementAutomationPeer
{
    public GroupItemAutomationPeer(GroupItem owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.Group;

    protected override string GetClassNameCore() => nameof(GroupItem);

    protected override int GetPositionInSetCore()
    {
        if (Owner.VisualParent is Panel panel)
            return panel.Children.IndexOf((UIElement)Owner) + 1;
        return base.GetPositionInSetCore();
    }

    protected override int GetSizeOfSetCore() => Owner.VisualParent is Panel panel
        ? panel.Children.Count
        : base.GetSizeOfSetCore();
}

#endregion

#region Generic Automation Peer

/// <summary>
/// Generic automation peer for controls that need a specific control type
/// but no special pattern support. Avoids creating one-off peer classes.
/// </summary>
internal sealed class GenericAutomationPeer : FrameworkElementAutomationPeer
{
    private readonly AutomationControlType _controlType;

    public GenericAutomationPeer(FrameworkElement owner, AutomationControlType controlType)
        : base(owner) => _controlType = controlType;

    protected override AutomationControlType GetAutomationControlTypeCore() => _controlType;

    protected override string GetClassNameCore() => Owner.GetType().Name;

    protected override string GetNameCore()
    {
        if (Owner is ContentControl cc && cc.Content is string text)
            return text;
        return base.GetNameCore();
    }
}

#endregion

#region ScrollBar

/// <summary>
/// Exposes ScrollBar types to UI Automation.
/// </summary>
public class ScrollBarAutomationPeer : RangeBaseAutomationPeer
{
    public ScrollBarAutomationPeer(ScrollBar owner) : base(owner) { }

    private ScrollBar ScrollBarOwner => (ScrollBar)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.ScrollBar;

    protected override string GetClassNameCore() => nameof(ScrollBar);

    protected override AutomationOrientation GetOrientationCore() => ScrollBarOwner.Orientation == Orientation.Horizontal
        ? AutomationOrientation.Horizontal
        : AutomationOrientation.Vertical;

    protected override Point GetClickablePointCore() => new(double.NaN, double.NaN);

    protected override object? GetPatternCore(PatternInterface patternInterface)
        => patternInterface == PatternInterface.RangeValue ? this : base.GetPatternCore(patternInterface);

    public override void SetValue(double value)
    {
        if (!ScrollBarOwner.IsEnabled)
            throw new InvalidOperationException("The scroll bar is disabled.");

        // A viewer owns the content offset. Changing only the bar's Value
        // moves its thumb without scrolling (and must not turn metric updates
        // from the viewer into a feedback loop).
        var viewer = ScrollBarOwner.TemplatedParent as ScrollViewer;
        if (viewer == null && ScrollBarOwner.IsHostOwnedLayout)
            viewer = ScrollBarOwner.VisualParent as ScrollViewer;
        if (viewer != null)
        {
            value = Math.Clamp(value, Minimum, Maximum);
            if (ScrollBarOwner.Orientation == Orientation.Horizontal)
                viewer.ScrollToHorizontalOffset(value);
            else
                viewer.ScrollToVerticalOffset(value);
        }
        else
        {
            ScrollBarOwner.Value = value;
        }
    }
    public override double Value => ScrollBarOwner.Value;
    public override bool IsReadOnly => false;
    public override double Maximum => ScrollBarOwner.Maximum;
    public override double Minimum => ScrollBarOwner.Minimum;
    public override double LargeChange => ScrollBarOwner.LargeChange;
    public override double SmallChange => ScrollBarOwner.SmallChange;
}

#endregion

#region MenuBar / MenuBarItem / MenuFlyoutItem

/// <summary>
/// Exposes MenuBar types to UI Automation.
/// </summary>
public sealed class MenuBarAutomationPeer : FrameworkElementAutomationPeer
{
    public MenuBarAutomationPeer(MenuBar owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.MenuBar;

    protected override string GetClassNameCore() => nameof(MenuBar);
}

/// <summary>
/// Exposes MenuBarItem types to UI Automation.
/// </summary>
public sealed class MenuBarItemAutomationPeer : FrameworkElementAutomationPeer, IExpandCollapseProvider, IInvokeProvider
{
    public MenuBarItemAutomationPeer(MenuBarItem owner) : base(owner) { }

    private MenuBarItem MenuBarItemOwner => (MenuBarItem)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.MenuItem;

    protected override string GetClassNameCore() => nameof(MenuBarItem);

    protected override string GetNameCore()
        => MenuBarItemOwner.Title ?? base.GetNameCore();

    protected override object? GetPatternCore(PatternInterface patternInterface) => patternInterface switch
    {
        PatternInterface.ExpandCollapse => this,
        PatternInterface.Invoke => this,
        _ => base.GetPatternCore(patternInterface),
    };

    public void Expand()
    {
        VerifyEnabled();
        MenuBarItemOwner.OpenMenu();
    }

    public void Collapse()
    {
        VerifyEnabled();
        MenuBarItemOwner.CloseMenu();
    }

    public ExpandCollapseState ExpandCollapseState
        => MenuBarItemOwner.IsMenuOpen ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

    public void Invoke()
    {
        VerifyEnabled();
        // Follow the header's pointer action. Opening through the owner also
        // closes sibling menus and preserves its existing flyout/items.
        if (MenuBarItemOwner.IsMenuOpen)
            MenuBarItemOwner.CloseMenu();
        else
            MenuBarItemOwner.OpenMenu();
    }

    private void VerifyEnabled()
    {
        if (!IsEnabled())
            throw new InvalidOperationException("Cannot operate a disabled MenuBarItem.");
    }
}

/// <summary>
/// Exposes MenuFlyoutItem types to UI Automation.
/// </summary>
public sealed class MenuFlyoutItemAutomationPeer : FrameworkElementAutomationPeer, IInvokeProvider
{
    public MenuFlyoutItemAutomationPeer(MenuFlyoutItem owner) : base(owner) { }

    private MenuFlyoutItem MenuFlyoutItemOwner => (MenuFlyoutItem)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.MenuItem;

    protected override string GetClassNameCore() => nameof(MenuFlyoutItem);

    protected override string GetNameCore()
    {
        var text = MenuFlyoutItemOwner.Text;
        if (!string.IsNullOrEmpty(text)) return text;
        return base.GetNameCore();
    }

    protected override object? GetPatternCore(PatternInterface patternInterface)
        => patternInterface == PatternInterface.Invoke ? this : base.GetPatternCore(patternInterface);

    public void Invoke() => MenuFlyoutItemOwner.InvokeFromAutomation();
}

#endregion

#region TitleBar

/// <summary>
/// Exposes TitleBar types to UI Automation.
/// </summary>
public sealed class TitleBarAutomationPeer : FrameworkElementAutomationPeer
{
    public TitleBarAutomationPeer(TitleBar owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.TitleBar;

    protected override string GetClassNameCore() => nameof(TitleBar);

    protected override string GetNameCore()
    {
        var title = ((TitleBar)Owner).Title;
        return !string.IsNullOrEmpty(title) ? title : base.GetNameCore();
    }
}

#endregion

#region CommandBar

/// <summary>
/// Exposes CommandBar types to UI Automation.
/// </summary>
public sealed class CommandBarAutomationPeer : FrameworkElementAutomationPeer
{
    public CommandBarAutomationPeer(CommandBar owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore()
        => AutomationControlType.ToolBar;

    protected override string GetClassNameCore() => nameof(CommandBar);
}

#endregion
