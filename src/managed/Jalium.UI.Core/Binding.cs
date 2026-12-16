using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Xml;
using System.Xml.XPath;
using Jalium.UI.Controls;
using Jalium.UI.Diagnostics;
using Jalium.UI.Markup;
using Jalium.UI.Media;

namespace Jalium.UI.Data;

/// <summary>
/// Specifies the direction of data flow in a binding.
/// </summary>
public enum BindingMode
{
    /// <summary>
    /// Binding mode is automatically chosen based on the target property.
    /// </summary>
    Default = 4,

    /// <summary>
    /// Updates the target when the source changes.
    /// </summary>
    OneWay = 1,

    /// <summary>
    /// Updates both target and source when either changes.
    /// </summary>
    TwoWay = 0,

    /// <summary>
    /// Updates the target only once when the binding is created.
    /// </summary>
    OneTime = 2,

    /// <summary>
    /// Updates the source when the target changes.
    /// </summary>
    OneWayToSource = 3
}

/// <summary>
/// Specifies when the binding source is updated.
/// </summary>
public enum UpdateSourceTrigger
{
    /// <summary>
    /// Default update trigger for the property.
    /// </summary>
    Default,

    /// <summary>
    /// Updates the source whenever the target property value changes.
    /// </summary>
    PropertyChanged,

    /// <summary>
    /// Updates the source when the target element loses focus.
    /// </summary>
    LostFocus,

    /// <summary>
    /// Updates the source only when you call UpdateSource explicitly.
    /// </summary>
    Explicit
}

/// <summary>
/// Provides an abstract base class for value conversion.
/// </summary>
public interface IValueConverter
{
    /// <summary>
    /// Converts a value from the source to the target type.
    /// </summary>
    /// <param name="value">The value produced by the binding source.</param>
    /// <param name="targetType">The type of the binding target property.</param>
    /// <param name="parameter">The converter parameter to use.</param>
    /// <param name="culture">The culture to use in the converter.</param>
    /// <returns>A converted value.</returns>
    object? Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture);

    /// <summary>
    /// Converts a value from the target back to the source type.
    /// </summary>
    /// <param name="value">The value that is produced by the binding target.</param>
    /// <param name="targetType">The type to convert to.</param>
    /// <param name="parameter">The converter parameter to use.</param>
    /// <param name="culture">The culture to use in the converter.</param>
    /// <returns>A converted value.</returns>
    object? ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture);
}

/// <summary>
/// Provides a way to apply custom logic to a multi-binding.
/// </summary>
public interface IMultiValueConverter
{
    /// <summary>
    /// Converts source values to a value for the binding target.
    /// </summary>
    /// <param name="values">The array of values that the source bindings in the MultiBinding produces.</param>
    /// <param name="targetType">The type of the binding target property.</param>
    /// <param name="parameter">The converter parameter to use.</param>
    /// <param name="culture">The culture to use in the converter.</param>
    /// <returns>A converted value.</returns>
    object? Convert(object?[] values, Type targetType, object? parameter, System.Globalization.CultureInfo culture);

    /// <summary>
    /// Converts a binding target value to the source binding values.
    /// </summary>
    /// <param name="value">The value that the binding target produces.</param>
    /// <param name="targetTypes">The array of types to convert to.</param>
    /// <param name="parameter">The converter parameter to use.</param>
    /// <param name="culture">The culture to use in the converter.</param>
    /// <returns>An array of values that have been converted from the target value back to the source values.</returns>
    object?[] ConvertBack(object? value, Type[] targetTypes, object? parameter, System.Globalization.CultureInfo culture);
}

/// <summary>
/// Abstract base class for binding classes.
/// </summary>
public abstract class BindingBase : MarkupExtension
{
    private object? _fallbackValue;
    private object? _targetNullValue;
    private bool _hasFallbackValue;
    private bool _hasTargetNullValue;

    /// <summary>
    /// Gets or sets the value to use when the binding cannot return a value.
    /// </summary>
    public object? FallbackValue
    {
        get => _fallbackValue;
        set
        {
            _fallbackValue = value;
            _hasFallbackValue = true;
        }
    }

    /// <summary>
    /// Gets or sets the value to use when the source value is null.
    /// </summary>
    public object? TargetNullValue
    {
        get => _targetNullValue;
        set
        {
            _targetNullValue = value;
            _hasTargetNullValue = true;
        }
    }

    /// <summary>
    /// Gets or sets the name of the binding group to which this binding belongs.
    /// </summary>
    [DefaultValue("")]
    public string BindingGroupName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a string that specifies how to format the binding if it displays the bound value as a string.
    /// </summary>
    public string? StringFormat { get; set; }

    /// <summary>
    /// Gets or sets the delay (in milliseconds) before updating the source.
    /// </summary>
    public int Delay { get; set; }

    /// <summary>Returns whether an explicitly assigned fallback value should be serialized.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool ShouldSerializeFallbackValue() => _hasFallbackValue;

    /// <summary>Returns whether an explicitly assigned target-null value should be serialized.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool ShouldSerializeTargetNullValue() => _hasTargetNullValue;

    /// <summary>
    /// Creates a new binding expression for this binding.
    /// </summary>
    internal abstract BindingExpressionBase CreateBindingExpression(DependencyObject target, DependencyProperty targetProperty);

    /// <summary>
    /// Supplies either the binding expression for a dependency-property target or this
    /// binding declaration when the XAML writer has not reached a bindable target yet.
    /// </summary>
    [RequiresUnreferencedCode("Override of a base member that is annotated with RequiresUnreferencedCode.")]
    public sealed override object ProvideValue(IServiceProvider serviceProvider)
    {
        var target = serviceProvider?.GetService(typeof(IProvideValueTarget)) as IProvideValueTarget;
        if (target?.TargetObject is DependencyObject targetObject &&
            target.TargetProperty is DependencyProperty targetProperty)
        {
            return targetObject.SetBinding(targetProperty, this);
        }

        return this;
    }
}

/// <summary>
/// Describes the binding between a binding target and a binding source.
/// </summary>
public class Binding : BindingBase
{
    /// <summary>
    /// The property-change name convention used for indexer notifications.
    /// </summary>
    public const string IndexerName = "Item[]";

    /// <summary>
    /// Used as a returned value to indicate that the binding engine should not perform any action.
    /// </summary>
    public static readonly object DoNothing = new DoNothingMarker();

    /// <summary>
    /// Used as a returned value to indicate that the binding engine should use the FallbackValue or default value.
    /// </summary>
    public static readonly object UnsetValue = DependencyProperty.UnsetValue;

    private sealed class DoNothingMarker
    {
        public override string ToString() => "{Binding.DoNothing}";
    }

    /// <summary>
    /// Occurs when a value is transferred from the binding source to the binding target.
    /// </summary>
    public static readonly RoutedEvent TargetUpdatedEvent =
        EventManager.RegisterRoutedEvent(
            "TargetUpdated",
            RoutingStrategy.Bubble,
            typeof(EventHandler<DataTransferEventArgs>),
            typeof(Binding));

    /// <summary>
    /// Occurs when a value is transferred from the binding target to the binding source.
    /// </summary>
    public static readonly RoutedEvent SourceUpdatedEvent =
        EventManager.RegisterRoutedEvent(
            "SourceUpdated",
            RoutingStrategy.Bubble,
            typeof(EventHandler<DataTransferEventArgs>),
            typeof(Binding));

    /// <summary>
    /// Identifies the attached XML namespace manager property used by XPath bindings.
    /// </summary>
    public static readonly DependencyProperty XmlNamespaceManagerProperty =
        DependencyProperty.RegisterAttached(
            "XmlNamespaceManager",
            typeof(object),
            typeof(Binding),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits),
            static value => value == null || value is XmlNamespaceManager);

    /// <summary>
    /// Adds a routed source-updated handler to an input element.
    /// </summary>
    public static void AddSourceUpdatedHandler(
        DependencyObject element,
        EventHandler<DataTransferEventArgs> handler) =>
        AddDataTransferHandler(element, SourceUpdatedEvent, handler);

    /// <summary>
    /// Removes a routed source-updated handler from an input element.
    /// </summary>
    public static void RemoveSourceUpdatedHandler(
        DependencyObject element,
        EventHandler<DataTransferEventArgs> handler) =>
        RemoveDataTransferHandler(element, SourceUpdatedEvent, handler);

    /// <summary>
    /// Adds a routed target-updated handler to an input element.
    /// </summary>
    public static void AddTargetUpdatedHandler(
        DependencyObject element,
        EventHandler<DataTransferEventArgs> handler) =>
        AddDataTransferHandler(element, TargetUpdatedEvent, handler);

    /// <summary>
    /// Removes a routed target-updated handler from an input element.
    /// </summary>
    public static void RemoveTargetUpdatedHandler(
        DependencyObject element,
        EventHandler<DataTransferEventArgs> handler) =>
        RemoveDataTransferHandler(element, TargetUpdatedEvent, handler);

    /// <summary>
    /// Gets the XML namespace manager inherited by an XPath binding target.
    /// </summary>
    public static XmlNamespaceManager? GetXmlNamespaceManager(DependencyObject target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.GetValue(XmlNamespaceManagerProperty) as XmlNamespaceManager;
    }

    /// <summary>
    /// Sets the XML namespace manager used by XPath bindings on a target.
    /// </summary>
    public static void SetXmlNamespaceManager(DependencyObject target, XmlNamespaceManager? value)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.SetValue(XmlNamespaceManagerProperty, value);
    }

    /// <summary>
    /// Gets or sets the path to the binding source property.
    /// </summary>
    public PropertyPath? Path { get; set; }

    /// <summary>
    /// Gets or sets an XPath expression evaluated before the ordinary property path.
    /// </summary>
    [DefaultValue(null)]
    public string? XPath { get; set; }

    /// <summary>
    /// Gets or sets the source object to use for the binding.
    /// </summary>
    public object? Source { get; set; }

    /// <summary>
    /// Gets or sets whether a <see cref="DataSourceProvider"/> is treated as the binding item itself.
    /// </summary>
    [DefaultValue(false)]
    public bool BindsDirectlyToSource { get; set; }

    /// <summary>
    /// Gets or sets whether source access may be performed asynchronously.
    /// </summary>
    [DefaultValue(false)]
    public bool IsAsync { get; set; }

    /// <summary>
    /// Gets or sets opaque state associated with asynchronous source access.
    /// </summary>
    [DefaultValue(null)]
    public object? AsyncState { get; set; }

    /// <summary>
    /// Gets or sets the binding source by specifying its location relative to the position of the binding target.
    /// </summary>
    public RelativeSource? RelativeSource { get; set; }

    /// <summary>
    /// Gets or sets the name of the element to use as the binding source.
    /// </summary>
    public string? ElementName { get; set; }

    /// <summary>
    /// Gets or sets the binding mode.
    /// </summary>
    public BindingMode Mode { get; set; } = BindingMode.Default;

    /// <summary>
    /// Gets or sets the trigger that determines when the source is updated.
    /// </summary>
    public UpdateSourceTrigger UpdateSourceTrigger { get; set; } = UpdateSourceTrigger.Default;

    /// <summary>
    /// Gets or sets the converter to use.
    /// </summary>
    public IValueConverter? Converter { get; set; }

    /// <summary>
    /// Resource key for an <see cref="IValueConverter"/> that should be resolved lazily
    /// against the binding target's resource lookup chain. Used when the binding declares
    /// <c>Converter="{StaticResource X}"</c> inside a template (DataTemplate /
    /// ControlTemplate) where the resource cannot be resolved at parse time — the element
    /// hasn't been attached to its templated parent yet, so neither the ambient parser
    /// stack nor the visual tree contains the resource. <see cref="BindingExpression.Activate"/>
    /// resolves this through <c>ResourceLookup.FindResource</c> before the first evaluation,
    /// at which point the target FE is already in the live visual tree.
    /// </summary>
    internal string? PendingConverterKey { get; set; }
    // The public TemplateBindingExtension exposes a BindingExpression while
    // retaining template-value precedence and template-specific presentation.
    internal DependencyProperty? TemplateSourceProperty { get; set; }

    /// <summary>
    /// Gets or sets the parameter to pass to the converter.
    /// </summary>
    public object? ConverterParameter { get; set; }

    /// <summary>
    /// Gets or sets the culture to use in the converter.
    /// </summary>
    public System.Globalization.CultureInfo? ConverterCulture { get; set; }

    /// <summary>
    /// Gets or sets a value that indicates whether to raise PropertyChanged events.
    /// </summary>
    public bool NotifyOnSourceUpdated { get; set; }

    /// <summary>
    /// Gets or sets a value that indicates whether to raise PropertyChanged events.
    /// </summary>
    public bool NotifyOnTargetUpdated { get; set; }

    /// <summary>
    /// Gets the collection of validation rules to apply to the binding.
    /// </summary>
    private readonly ValidationRuleCollection _validationRules = new();
    public Collection<ValidationRule> ValidationRules => _validationRules;
    internal ValidationRuleCollection ValidationRulesInternal => _validationRules;

    /// <summary>
    /// Gets or sets a value that indicates whether to include exceptions as validation errors.
    /// </summary>
    public bool ValidatesOnExceptions { get; set; }

    /// <summary>
    /// Gets or sets a value that indicates whether to use IDataErrorInfo for validation.
    /// </summary>
    public bool ValidatesOnDataErrors { get; set; }

    /// <summary>
    /// Gets or sets a value that indicates whether to use INotifyDataErrorInfo for validation.
    /// </summary>
    public bool ValidatesOnNotifyDataErrors { get; set; } = true;

    /// <summary>
    /// Gets or sets a value that indicates whether to raise validation error events.
    /// </summary>
    public bool NotifyOnValidationError { get; set; }

    /// <summary>
    /// Gets or sets a callback that transforms exceptions encountered while updating the source.
    /// </summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public UpdateSourceExceptionFilterCallback? UpdateSourceExceptionFilter { get; set; }

    /// <summary>
    /// Returns whether the path was explicitly assigned and should be serialized.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool ShouldSerializePath() => Path != null;

    /// <summary>
    /// Explicit sources are intentionally not serialized by the WPF designer contract.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool ShouldSerializeSource() => false;

    /// <summary>
    /// Returns whether validation rules should be serialized.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool ShouldSerializeValidationRules() => ValidationRules.Count > 0;

    /// <summary>
    /// Initializes a new instance of the <see cref="Binding"/> class.
    /// </summary>
    public Binding()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Binding"/> class with the specified path.
    /// </summary>
    /// <param name="path">The property path string.</param>
    public Binding(string path)
    {
        Path = new PropertyPath(path);
    }

    // Copy the declaration, including explicit fallback/null flags and converter settings.
    // Binding expressions keep their live state separately; the rules remain shared declarations.
    internal Binding CloneWithMode(BindingMode mode)
    {
        var copy = (Binding)MemberwiseClone();
        copy.Mode = mode;
        return copy;
    }

    /// <inheritdoc />
    internal override BindingExpressionBase CreateBindingExpression(DependencyObject target, DependencyProperty targetProperty)
    {
        return new BindingExpression(this, target, targetProperty);
    }

    private static void AddDataTransferHandler(
        DependencyObject element,
        RoutedEvent routedEvent,
        EventHandler<DataTransferEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(handler);
        if (element is not IInputElement inputElement)
        {
            throw new ArgumentException("The element must implement IInputElement.", nameof(element));
        }

        inputElement.AddHandler(routedEvent, handler);
    }

    private static void RemoveDataTransferHandler(
        DependencyObject element,
        RoutedEvent routedEvent,
        EventHandler<DataTransferEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(handler);
        if (element is not IInputElement inputElement)
        {
            throw new ArgumentException("The element must implement IInputElement.", nameof(element));
        }

        inputElement.RemoveHandler(routedEvent, handler);
    }
}

/// <summary>
/// Describes the location of a binding source relative to the position of the binding target.
/// </summary>
public class RelativeSource : MarkupExtension, ISupportInitialize
{
    private RelativeSourceMode _mode;
    private bool _isInitializing;

    /// <summary>
    /// Gets the relative source mode.
    /// </summary>
    [ConstructorArgument("mode")]
    public RelativeSourceMode Mode
    {
        get => _mode;
        set
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            _mode = value;
            if (!_isInitializing)
            {
                ValidateState();
            }
        }
    }

    /// <summary>
    /// Gets the type of ancestor to look for.
    /// </summary>
    public Type? AncestorType { get; set; }

    /// <summary>
    /// Gets the level of ancestor to look for.
    /// </summary>
    public int AncestorLevel { get; set; } = 1;

    /// <summary>Initializes a relative source whose mode can be supplied by a XAML object writer.</summary>
    public RelativeSource()
        : this(RelativeSourceMode.PreviousData)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RelativeSource"/> class.
    /// </summary>
    public RelativeSource(RelativeSourceMode mode)
    {
        _mode = mode;
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }
    }

    /// <summary>Initializes a relative source that searches for an ancestor.</summary>
    public RelativeSource(RelativeSourceMode mode, Type ancestorType, int ancestorLevel)
        : this(mode)
    {
        AncestorType = ancestorType ?? throw new ArgumentNullException(nameof(ancestorType));
        AncestorLevel = ancestorLevel;
        ValidateState();
    }

    /// <summary>
    /// Gets a static RelativeSource for Self mode.
    /// </summary>
    public static RelativeSource Self { get; } = new(RelativeSourceMode.Self);

    /// <summary>
    /// Gets a static RelativeSource for TemplatedParent mode.
    /// </summary>
    public static RelativeSource TemplatedParent { get; } = new(RelativeSourceMode.TemplatedParent);

    /// <summary>
    /// Gets a static RelativeSource for PreviousData mode.
    /// </summary>
    public static RelativeSource PreviousData { get; } = new(RelativeSourceMode.PreviousData);

    /// <inheritdoc />
    [RequiresUnreferencedCode("Override of a base member that is annotated with RequiresUnreferencedCode.")]
    public override object ProvideValue(IServiceProvider serviceProvider) => Mode switch
    {
        RelativeSourceMode.Self => Self,
        RelativeSourceMode.TemplatedParent => TemplatedParent,
        RelativeSourceMode.PreviousData => PreviousData,
        _ => this,
    };

    /// <inheritdoc />
    public void BeginInit() => _isInitializing = true;

    /// <inheritdoc />
    public void EndInit()
    {
        _isInitializing = false;
        ValidateState();
    }

    /// <summary>Returns whether the ancestor level participates in serialization.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool ShouldSerializeAncestorLevel() => Mode == RelativeSourceMode.FindAncestor && AncestorLevel != 1;

    /// <summary>Returns whether the ancestor type participates in serialization.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool ShouldSerializeAncestorType() => Mode == RelativeSourceMode.FindAncestor && AncestorType != null;

    private void ValidateState()
    {
        if (AncestorLevel < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(AncestorLevel));
        }

        if (Mode != RelativeSourceMode.FindAncestor && (AncestorType != null || AncestorLevel != 1))
        {
            throw new InvalidOperationException("AncestorType and AncestorLevel can only be used with FindAncestor mode.");
        }
    }
}

/// <summary>
/// Specifies the relative source mode.
/// </summary>
public enum RelativeSourceMode
{
    /// <summary>
    /// Refers to the previous data item in the data-bound collection.
    /// </summary>
    PreviousData,

    /// <summary>
    /// Refers to the parent element in the control template.
    /// </summary>
    TemplatedParent,

    /// <summary>
    /// Refers to the element on which you set the binding.
    /// </summary>
    Self,

    /// <summary>
    /// Refers to an ancestor in the parent chain.
    /// </summary>
    FindAncestor
}

/// <summary>
/// Base class for binding expressions.
/// </summary>
public abstract class BindingExpressionBase : Expression, IWeakEventListener
{
    private bool _hasValidationError;
    private readonly List<ValidationError> _validationErrors = new();
    private BindingGroup? _attachedBindingGroup;

    /// <summary>
    /// Gets the target element.
    /// </summary>
    public DependencyObject Target { get; }

    /// <summary>
    /// Gets the target property.
    /// </summary>
    public DependencyProperty TargetProperty { get; }

    // Template-authored expressions keep writing the template layer after
    // promotion; later source/context updates must not become local overrides.
    internal DependencyObject.LayerValueSource? TargetValueLayer { get; set; }
    internal virtual bool AcceptsTargetEdits => false;

    /// <summary>
    /// Gets a value indicating whether the binding is active.
    /// </summary>
    public bool IsActive { get; protected set; }

    /// <summary>
    /// Gets the binding status.
    /// </summary>
    public BindingStatus Status { get; protected set; }

    /// <summary>Gets the binding declaration that created this expression.</summary>
    public BindingBase ParentBindingBase { get; }

    /// <summary>Gets the binding group selected for this expression's target.</summary>
    public BindingGroup? BindingGroup
    {
        get
        {
            if (Target is not FrameworkElement element || element.BindingGroup is not { } group)
            {
                return null;
            }

            return string.IsNullOrEmpty(ParentBindingBase.BindingGroupName) ||
                   string.Equals(group.Name, ParentBindingBase.BindingGroupName, StringComparison.Ordinal)
                ? group
                : null;
        }
    }

    /// <summary>Gets whether the expression currently has any binding or validation error.</summary>
    public virtual bool HasError => HasValidationError ||
        Status is BindingStatus.PathError or BindingStatus.UpdateTargetError or BindingStatus.UpdateSourceError;

    /// <summary>Gets whether the expression has an uncommitted proposed value.</summary>
    public bool IsDirty => BindingGroup?.IsDirty ?? false;

    /// <summary>
    /// Gets a value that indicates whether this expression currently has a validation error.
    /// </summary>
    public virtual bool HasValidationError => _hasValidationError;

    /// <summary>Gets the first validation error associated with this expression.</summary>
    public virtual ValidationError? ValidationError => _validationErrors.Count == 0 ? null : _validationErrors[0];

    /// <summary>Gets all validation errors associated with this expression.</summary>
    public virtual ReadOnlyCollection<ValidationError> ValidationErrors => _validationErrors.AsReadOnly();

    /// <summary>
    /// Initializes a new instance of the <see cref="BindingExpressionBase"/> class.
    /// </summary>
    protected BindingExpressionBase(
        BindingBase parentBindingBase,
        DependencyObject target,
        DependencyProperty targetProperty)
    {
        ParentBindingBase = parentBindingBase ?? throw new ArgumentNullException(nameof(parentBindingBase));
        Target = target;
        TargetProperty = targetProperty;
        switch (parentBindingBase)
        {
            case Binding binding:
                binding.ValidationRulesInternal.TrackTarget(target);
                break;
            case MultiBinding multiBinding:
                multiBinding.ValidationRulesInternal.TrackTarget(target);
                break;
        }
    }

    /// <summary>
    /// Activates the binding.
    /// </summary>
    internal abstract void Activate();

    /// <summary>
    /// Deactivates the binding.
    /// </summary>
    internal abstract void Deactivate();

    /// <summary>
    /// Updates the source value.
    /// </summary>
    public abstract void UpdateSource();

    // Controls report target edits separately from an explicit source update.
    internal virtual void OnTargetValueChanged() => UpdateSource();

    /// <summary>
    /// Updates the target value.
    /// </summary>
    public abstract void UpdateTarget();

    internal virtual void OnTemplateParentChanged() { }
    internal virtual void OnTreeContextChanged() { }

    /// <summary>Runs this expression's validation rules without writing to the source.</summary>
    public bool ValidateWithoutUpdate()
    {
        ClearValidationErrorState();
        IEnumerable<ValidationRule> rules = ParentBindingBase switch
        {
            Binding binding => binding.ValidationRules,
            MultiBinding multiBinding => multiBinding.ValidationRules,
            _ => Array.Empty<ValidationRule>(),
        };

        object? value = Target.GetValue(TargetProperty);
        foreach (ValidationRule rule in rules)
        {
            ValidationResult result = rule.Validate(value, CultureInfo.CurrentCulture, this);
            if (!result.IsValid)
            {
                ValidationError error = new(rule, this, result.ErrorContent, null);
                AddValidationErrorState(error);
                Validation.MarkInvalid(this, error);
            }
        }

        return !HasError;
    }

    bool IWeakEventListener.ReceiveWeakEvent(Type managerType, object sender, EventArgs e) =>
        ReceiveWeakEvent(managerType, sender, e);

    /// <summary>
    /// Handles weak-event notifications used by binding expression implementations.
    /// </summary>
    protected virtual bool ReceiveWeakEvent(Type managerType, object sender, EventArgs e) => false;

    /// <summary>
    /// Updates the validation state maintained by this expression.
    /// </summary>
    internal void SetValidationErrorState(bool value)
    {
        _hasValidationError = value;
        if (!value)
        {
            _validationErrors.Clear();
        }
    }

    internal void AddValidationErrorState(ValidationError error)
    {
        _hasValidationError = true;
        _validationErrors.Add(error);
    }

    internal void ClearValidationErrorState()
    {
        _hasValidationError = false;
        _validationErrors.Clear();
    }

    /// <summary>Registers this expression with its current binding group.</summary>
    protected void AttachToBindingGroup()
    {
        BindingGroup? group = BindingGroup;
        if (ReferenceEquals(group, _attachedBindingGroup))
        {
            return;
        }

        _attachedBindingGroup?.RemoveBindingExpression(this);
        _attachedBindingGroup = group;
        _attachedBindingGroup?.AddBindingExpression(this);
    }

    /// <summary>Removes this expression from its current binding group.</summary>
    protected void DetachFromBindingGroup()
    {
        _attachedBindingGroup?.RemoveBindingExpression(this);
        _attachedBindingGroup = null;
    }

    /// <summary>
    /// Writes a binding result only when it can be represented by the target dependency property.
    /// A failed conversion is a binding error, not permission to corrupt the property store.
    /// </summary>
    protected bool TrySetTargetValue(object? value)
    {
        // Preserve the framework's compatibility behavior for null flowing into a non-nullable
        // value-type DP: DependencyObject.SetValue drops that local contribution and exposes the
        // metadata/default value. All non-null mismatches must fail closed.
        var isLegacyNullValueTypeWrite =
            value is null &&
            TargetProperty.PropertyType.IsValueType &&
            Nullable.GetUnderlyingType(TargetProperty.PropertyType) is null;

        if ((!isLegacyNullValueTypeWrite && !TargetProperty.IsValidType(value)) ||
            !TargetProperty.IsValidValue(value))
        {
            Status = BindingStatus.UpdateTargetError;
            BindingDiagnostics.NotifyStatus(
                this,
                $"Converted value type is incompatible with {TargetProperty.OwnerType.Name}.{TargetProperty.Name}.");
            return false;
        }

        if (TargetValueLayer is { } layer)
            Target.SetLayerValue(TargetProperty, value, layer);
        else if (ParentBindingBase is Binding { TemplateSourceProperty: not null })
            Target.SetLayerValue(TargetProperty, value, DependencyObject.LayerValueSource.ParentTemplate);
        else Target.SetValue(TargetProperty, value);
        Status = BindingStatus.Active;
        return true;
    }
}

/// <summary>
/// Represents the runtime instance of a binding.
/// </summary>
public sealed class BindingExpression : BindingExpressionBase
{
    internal override bool AcceptsTargetEdits => GetEffectiveMode() is BindingMode.TwoWay or BindingMode.OneWayToSource;
    internal override void OnTreeContextChanged()
    {
        if (!IsActive) return;
        if (_binding.RelativeSource?.Mode == RelativeSourceMode.FindAncestor)
        {
            if (!ReferenceEquals(ResolvedSource, ResolveRelativeSource())) Deactivate();
            return;
        }

        if (_binding.Source != null || !string.IsNullOrEmpty(_binding.ElementName) || _binding.RelativeSource != null)
            return;

        // A cached template/popup can keep its visual tree while its logical
        // owner's DataContext changes. Reactivation must release the previous
        // source subscriptions before activating against the current context.
        var context = GetDataContext();
        var provider = context as DataSourceProvider;
        var source = provider != null && !_binding.BindsDirectlyToSource ? provider.Data : context;
        if (!ReferenceEquals(ResolvedSource, source) || !ReferenceEquals(_dataSourceProvider, provider))
            Deactivate();
    }

    internal override void OnTemplateParentChanged()
    {
        if (_binding.RelativeSource?.Mode == RelativeSourceMode.TemplatedParent) Deactivate();
    }

    private readonly Binding _binding;
    private INotifyPropertyChanged? _sourceNotify;
    private INotifyDataErrorInfo? _notifyDataErrorInfo;
    private DataSourceProvider? _dataSourceProvider;
    private WeakDependencySourceSubscription? _dependencySourceSubscription;
    private PropertyInfo? _sourceProperty;
    private DependencyProperty? _sourceDependencyProperty;
    private Action<object, object?>? _sourceSetter;
    private Type? _sourceSetterType;
    private string? _sourceAccessorName;
    private object? _effectiveSource;
    private WeakReference<FrameworkElement>? _dataContextElement;
    private bool _isUpdating;
    private bool _isAsyncUpdatePending;
    private bool _listensForLostFocus;
    private List<(INotifyPropertyChanged Notify, string PropertyName, bool IsFinalProperty)>? _intermediateSubscriptions;
    private List<INotifyCollectionChanged>? _indexedCollectionSubscriptions;
    private List<(DependencyObject Source, DependencyProperty Property,
        Action<DependencyProperty, object?, object?> Handler)>? _intermediateDependencySubscriptions;

    // Converter / ConverterParameter 自身的可变状态订阅。
    // 若 Converter 实现 INotifyPropertyChanged 或继承自 DependencyObject，其属性变化时
    // 必须重新执行 Convert()，否则会出现 “通知属性变了但目标没刷新” 的脏数据。
    // ConverterParameter 同理 —— 例如以 ViewModel/DependencyObject 作为参数对象。
    // 同一对象优先按 DependencyObject 订阅（避免极少数同时实现 INPC + DO 时双触发）。
    private INotifyPropertyChanged? _converterNotify;
    private DependencyObject? _converterDepObj;
    private INotifyPropertyChanged? _converterParamNotify;
    private DependencyObject? _converterParamDepObj;

    /// <summary>
    /// True once we've subscribed to <see cref="FrameworkElement.Loaded"/> for the
    /// deferred-Converter retry path; prevents duplicate handler registration when
    /// <see cref="Activate"/> runs multiple times before the element finally loads.
    /// </summary>
    private bool _deferredConverterLoadedHooked;

    // ── INotifyPropertyChanged 订阅句柄 ───────────────────────────────────────
    // 缓存为字段（构造函数初始化指向实例方法），让 WeakEventManager 注册时 delegate
    // 实例稳定，RemoveHandler 能精确找到对应订阅；同时字段强引用让 lambda 跟着
    // BindingExpression 一起活，target 被 GC 时 BindingExpression GC，handler 也 GC，
    // PropertyChangedEventManager 内部的 WeakReference 失效，source 不再钉住 target。
    // 这是 WPF 风格：source 用 weak event 持 target，避免长寿 VM 钉死短寿 UI。
    private readonly EventHandler<PropertyChangedEventArgs> _sourcePcHandler;
    private readonly EventHandler<PropertyChangedEventArgs> _converterPcHandler;
    private readonly EventHandler<PropertyChangedEventArgs> _converterParamPcHandler;
    private readonly EventHandler<PropertyChangedEventArgs> _intermediatePcHandler;
    private readonly EventHandler<NotifyCollectionChangedEventArgs> _indexedCollectionChangedHandler;

    /// <summary>
    /// Gets the parent binding.
    /// </summary>
    public Binding ParentBinding => _binding;

    /// <summary>
    /// Gets the root data item used to evaluate this binding.
    /// </summary>
    public object? DataItem => ResolvedSource;

    /// <summary>
    /// Gets the resolved data source.
    /// </summary>
    public object? ResolvedSource { get; private set; }

    /// <summary>
    /// Gets the name of the source property that is updated by this binding.
    /// </summary>
    public string? ResolvedSourcePropertyName => _sourceDependencyProperty?.Name ?? _sourceProperty?.Name ?? _sourceAccessorName;

    /// <summary>
    /// Initializes a new instance of the <see cref="BindingExpression"/> class.
    /// </summary>
    internal BindingExpression(Binding binding, DependencyObject target, DependencyProperty targetProperty)
        : base(binding, target, targetProperty)
    {
        _binding = binding;
        if (binding.TemplateSourceProperty is not null)
            TargetValueLayer = DependencyObject.LayerValueSource.ParentTemplate;
        // 方法组转换为 EventHandler<PropertyChangedEventArgs> —— 缓存稳定 delegate 实例
        // 给 WeakEventManager 用，否则每次 += 创建新 delegate，-= 无法精准移除。
        _sourcePcHandler = OnSourcePropertyChanged;
        _converterPcHandler = OnConverterPropertyChanged;
        _converterParamPcHandler = OnConverterParameterPropertyChanged;
        _intermediatePcHandler = OnIntermediatePropertyChanged;
        _indexedCollectionChangedHandler = OnIndexedCollectionChanged;
    }

    /// <inheritdoc />
    protected override bool ReceiveWeakEvent(Type managerType, object sender, EventArgs e)
    {
        if (managerType == typeof(LostFocusEventManager))
        {
            UpdateSource();
            return true;
        }

        if (managerType == typeof(DataChangedEventManager) && ReferenceEquals(sender, _dataSourceProvider))
        {
            UnsubscribeFromSource();
            ResolveDataSource();
            SubscribeToSource();
            UpdateTarget();
            return true;
        }

        return base.ReceiveWeakEvent(managerType, sender, e);
    }

    /// <inheritdoc />
    internal override void Activate()
    {
        if (IsActive)
            return;

        // Lazy-resolve a deferred Converter resource reference. SG-emitted template
        // SetVisualTree lambdas execute SetProperty(string) before the target element
        // has been parented (lambda runs first, parent assignment happens after the
        // lambda returns). At that moment ResourceLookup.FindResource walks zero
        // ancestors and never reaches the UserControl that owns the Converter resource.
        // We resolve through three windows of opportunity, in order:
        //   1. Right now — works when the binding is set on an already-attached element
        //      (e.g. a non-template usage).
        //   2. Target.Loaded — fires once the visual tree wires up; FindResource then
        //      walks the live ancestor chain and finds the resource.
        //   3. Subsequent Activate calls — keep the key set on failure so reactivations
        //      (DataContextChanged, ItemsControl re-virtualisation) get another shot.
        TryResolveDeferredConverter();

        // Resolve the data source
        ResolveDataSource();

        // If the source couldn't be resolved (visual tree not ready for DataContext inheritance,
        // or FindAncestor can't find ancestor), subscribe to DataContextChanged so we can
        // activate when the visual tree is built and DataContext becomes available.
        if (ResolvedSource == null && _binding.Source == null)
        {
            Status = BindingStatus.Unattached;
            var pendingDataContextElement = GetDataContextElement();
            if (pendingDataContextElement != null)
            {
                // 防重 subscribe — 多次 Activate 失败时（XAML 解析时 + ReactivateBindings 时
                // visual tree 仍未就绪等场景）不应叠加多份 handler，否则 DataContext 后续
                // 就绪时 OnDataContextChanged 会被调用多次，徒增 SubscribeToSource 累积。
                UpdateDataContextSubscription(pendingDataContextElement);
            }
            BindingDiagnostics.NotifyStatus(this, "Unattached — source not resolved");
            if (_binding.ShouldSerializeFallbackValue())
            {
                var fallback = BindingValueCoercion.Coerce(_binding.FallbackValue, TargetProperty.PropertyType,
                    _binding.ConverterCulture ?? CultureInfo.CurrentCulture);
                TrySetTargetValue(fallback);
            }
            return;
        }

        IsActive = true;
        Status = BindingStatus.Active;
        AttachToBindingGroup();
        BindingDiagnostics.NotifyActivated(this);

        // Subscribe to source changes
        SubscribeToSource();

        // Initial update — but skip when we have a deferred Converter that hasn't
        // resolved yet. Running UpdateTarget without the Converter pushes the raw
        // source value through BindingValueCoercion, and a Boolean → Brush coerce
        // (typical for IsSelected → Background bindings on selection cards) throws
        // InvalidCastException as a first-chance exception even though the catch
        // swallows it. The Loaded handler re-runs UpdateTarget once the Converter
        // is bound, which yields the correct typed value on first visible paint.
        if (string.IsNullOrEmpty(_binding.PendingConverterKey))
        {
            UpdateTarget();
        }
    }

    /// <summary>
    /// Try to bind the deferred Converter through the target's resource lookup chain.
    /// Called from <see cref="Activate"/> and again from the target FE's Loaded handler.
    /// On success the Converter is set and the pending key cleared; on failure the key
    /// stays set and we hook into <see cref="FrameworkElement.Loaded"/> for one more
    /// attempt once the element joins the live visual tree.
    /// </summary>
    private void TryResolveDeferredConverter()
    {
        if (_binding.Converter != null || string.IsNullOrEmpty(_binding.PendingConverterKey))
            return;

        var targetFe = GetDataContextElement();
        if (targetFe == null)
        {
            // A non-visual target without a mentor cannot resolve resources through
            // framework ancestors. Leave the key set so a later mentor attachment can retry.
            return;
        }

        var key = _binding.PendingConverterKey!;
        var resolved = ResourceLookup.FindResource(targetFe, key);
        if (resolved is IValueConverter converter)
        {
            _binding.Converter = converter;
            _binding.PendingConverterKey = null;
            return;
        }

        // Resource not reachable yet — typically because the target was constructed
        // inside a SG SetVisualTree lambda and hasn't been parented yet. Hook Loaded
        // exactly once so the next round-trip through the visual tree wires it up.
        if (!_deferredConverterLoadedHooked)
        {
            targetFe.Loaded += OnTargetLoadedForDeferredConverter;
            _deferredConverterLoadedHooked = true;
        }
    }

    private void OnTargetLoadedForDeferredConverter(object? sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe)
        {
            // One-shot — Loaded can fire multiple times for templated elements when
            // the visual tree is recreated, but we only need the converter resolved
            // once. Detach immediately to keep the handler list clean.
            fe.Loaded -= OnTargetLoadedForDeferredConverter;
        }
        _deferredConverterLoadedHooked = false;

        if (_binding.Converter != null || string.IsNullOrEmpty(_binding.PendingConverterKey))
            return;

        if (Target is FrameworkElement targetFe)
        {
            var resolved = ResourceLookup.FindResource(targetFe, _binding.PendingConverterKey!);
            if (resolved is IValueConverter converter)
            {
                _binding.Converter = converter;
                _binding.PendingConverterKey = null;

                // Re-evaluate the binding so the freshly-installed Converter is
                // applied to the current source value — without this the Border's
                // Background stays at whatever the missing-Converter coercion path
                // produced (typically the unconverted Boolean → Brush exception).
                if (IsActive)
                {
                    UpdateTarget();
                }
            }
        }
    }

    /// <inheritdoc />
    internal override void Deactivate()
    {
        var wasActive = IsActive;
        IsActive = false;
        Status = BindingStatus.Inactive;
        if (wasActive)
        {
            DetachFromBindingGroup();
        }

        // Unsubscribe even for an unattached expression: the unresolved-source path
        // subscribes to DataContextChanged while IsActive is false.
        UnsubscribeFromSource();
        if (_binding.TemplateSourceProperty is not null)
        {
            Target.ClearLayerValue(TargetProperty, DependencyObject.LayerValueSource.ParentTemplate);
            if (Styling.CssBorderRadiusProperties.IsTemplateRadiusBinding(_binding.TemplateSourceProperty, TargetProperty))
                Styling.CssBorderRadiusProperties.ClearTemplate(Target);
        }
    }

    /// <inheritdoc />
    public override void UpdateSource()
    {
        if (!IsActive || _isUpdating)
            return;

        var mode = GetEffectiveMode();
        if (mode != BindingMode.TwoWay && mode != BindingMode.OneWayToSource)
            return;

        if (ResolvedSource == null || (_sourceProperty == null && _sourceDependencyProperty == null && _sourceSetter == null))
            return;

        BindingDiagnostics.NotifyUpdateSource(this);

        var transferSucceeded = false;
        try
        {
            _isUpdating = true;

            var targetValue = Target.GetValue(TargetProperty);

            // Step 1: RawProposedValue validation
            if (!ValidateValue(targetValue, ValidationStep.RawProposedValue))
                return;

            // Step 2: Convert value
            object? sourceValue;
            try
            {
                sourceValue = ConvertBack(targetValue);
                sourceValue = BindingValueCoercion.Coerce(
                    sourceValue,
                    _sourceSetterType ?? _sourceDependencyProperty?.PropertyType ?? _sourceProperty?.PropertyType ?? typeof(object),
                    _binding.ConverterCulture ?? CultureInfo.CurrentCulture);
            }
            catch (Exception ex)
            {
                HandleUpdateSourceException(ex);
                return;
            }

            // Step 3: ConvertedProposedValue validation
            if (!ValidateValue(sourceValue, ValidationStep.ConvertedProposedValue))
                return;

            // Step 4: Update source
            try
            {
                if (_sourceSetter is { } setter)
                    setter(_effectiveSource ?? ResolvedSource, sourceValue);
                else if (_sourceDependencyProperty is { } property && _effectiveSource is DependencyObject source)
                    source.SetValue(property, sourceValue);
                else
                    _sourceProperty!.SetValue(_effectiveSource ?? ResolvedSource, sourceValue);
            }
            catch (Exception ex)
            {
                HandleUpdateSourceException(ex);
                return;
            }

            // Step 5: UpdatedValue validation
            if (!ValidateValue(sourceValue, ValidationStep.UpdatedValue))
                return;

            // Step 6: Validate IDataErrorInfo if enabled
            if (_binding.ValidatesOnDataErrors)
            {
                if (!ValidateDataErrorInfo())
                    return;
            }

            // Success - clear validation errors
            ClearValidationErrors();
            transferSucceeded = true;
        }
        finally
        {
            _isUpdating = false;
        }

        if (transferSucceeded && _binding.NotifyOnSourceUpdated)
        {
            RaiseDataTransferEvent(Binding.SourceUpdatedEvent);
        }
    }

    /// <summary>
    /// Validates a value against all validation rules for the specified step.
    /// </summary>
    private bool ValidateValue(object? value, ValidationStep step)
    {
        var culture = _binding.ConverterCulture ?? CultureInfo.CurrentCulture;

        foreach (var rule in _binding.ValidationRules)
        {
            if (rule.ValidationStep != step)
                continue;

            var result = rule.Validate(value, culture);
            if (!result.IsValid)
            {
                AddValidationError(new ValidationError(rule, ResolvedSource, result.ErrorContent, null));
                return false;
            }
        }

        return true;
    }

    private void HandleUpdateSourceException(Exception exception)
    {
        object? filtered = _binding.UpdateSourceExceptionFilter == null
            ? exception
            : _binding.UpdateSourceExceptionFilter(this, exception);

        if (filtered is ValidationError validationError)
        {
            AddValidationError(validationError);
        }
        else if (filtered is Exception filteredException && _binding.ValidatesOnExceptions)
        {
            AddValidationError(new ValidationError(
                null,
                ResolvedSource,
                filteredException.Message,
                filteredException));
        }
    }

    /// <summary>
    /// Validates using IDataErrorInfo if the source implements it.
    /// </summary>
    private bool ValidateDataErrorInfo()
    {
        if (ResolvedSource is not IDataErrorInfo dataErrorInfo || _binding.Path == null)
            return true;

        var propertyName = _sourceDependencyProperty?.Name ?? _binding.Path.CachedParsedSegments.LastOrDefault() ?? _binding.Path.Path;
        var error = dataErrorInfo[propertyName];

        if (!string.IsNullOrEmpty(error))
        {
            AddValidationError(new ValidationError(error));
            return false;
        }

        return true;
    }

    /// <summary>
    /// Validates using INotifyDataErrorInfo if the source implements it.
    /// </summary>
    private void ValidateNotifyDataErrorInfo()
    {
        if (_notifyDataErrorInfo == null || _binding.Path == null)
            return;

        var propertyName = _sourceDependencyProperty?.Name ?? _binding.Path.CachedParsedSegments.LastOrDefault() ?? _binding.Path.Path;
        var errors = _notifyDataErrorInfo.GetErrors(propertyName);

        if (errors != null)
        {
            foreach (var error in errors)
            {
                if (error != null)
                {
                    AddValidationError(new ValidationError(error.ToString() ?? "Validation error"));
                }
            }
        }
    }

    /// <summary>
    /// Adds a validation error to the target element.
    /// </summary>
    private void AddValidationError(ValidationError error)
    {
        AddValidationErrorState(error);
        Validation.MarkInvalid(Target, error);
        Status = BindingStatus.UpdateSourceError;

        BindingDiagnostics.NotifyError(this, error?.ErrorContent?.ToString() ?? "<null>");

        if (_binding.NotifyOnValidationError && error != null)
        {
            RaiseValidationErrorEvent(error, ValidationErrorEventAction.Added);
        }
    }

    /// <summary>
    /// Clears all validation errors from the target element.
    /// </summary>
    private void ClearValidationErrors()
    {
        ClearValidationErrorState();

        if (Validation.GetHasError(Target))
        {
            var errors = Validation.GetErrors(Target);
            if (errors != null && _binding.NotifyOnValidationError)
            {
                foreach (var error in errors.ToList())
                {
                    RaiseValidationErrorEvent(error, ValidationErrorEventAction.Removed);
                }
            }

            Validation.ClearInvalid(Target);
        }
        Status = BindingStatus.Active;
    }

    /// <summary>
    /// Raises the validation error event.
    /// </summary>
    private void RaiseValidationErrorEvent(ValidationError error, ValidationErrorEventAction action)
    {
        if (Target is UIElement uiElement)
        {
            var args = new ValidationErrorEventArgs(Validation.ErrorEvent, error, action);
            uiElement.RaiseEvent(args);
        }
    }

    /// <inheritdoc />
    public override void UpdateTarget()
    {
        if (!IsActive || _isUpdating)
            return;

        if (_binding.IsAsync && !_isAsyncUpdatePending)
        {
            _isAsyncUpdatePending = true;
            Status = BindingStatus.AsyncRequestPending;
            Target.Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    UpdateTarget();
                }
                finally
                {
                    _isAsyncUpdatePending = false;
                    if (Status == BindingStatus.AsyncRequestPending)
                    {
                        Status = BindingStatus.Active;
                    }
                }
            });
            return;
        }

        BindingDiagnostics.NotifyUpdateTarget(this);

        // Late-bind a deferred Converter resource if it's still pending. Activate's
        // initial attempt happens before the SG-emitted SetVisualTree lambda parents
        // the element, so FindResource reaches no ancestors. By the time UpdateTarget
        // fires (typically driven by DataContextChanged once the ItemsControl pushes
        // DataContext into the container), the element has been added to the visual
        // tree and FindResource walks the live ancestor chain — exactly when the
        // resource becomes resolvable. Doing this on every UpdateTarget call is cheap
        // (TryResolveDeferredConverter exits in two field reads when nothing's pending)
        // and removes the dependency on FrameworkElement.Loaded firing reliably for
        // every templated element.
        TryResolveDeferredConverter();

        // If the Converter is still unresolved, bail without touching the target. A
        // bare Boolean source value can't sensibly coerce into a Brush DP, and pushing
        // the unconverted value through SetValue would either land in the DP at the
        // wrong type or no-op silently. Leaving the target on its metadata default
        // until the deferred resolution succeeds matches WPF's behaviour for a
        // binding whose Converter resource is genuinely missing.
        if (!string.IsNullOrEmpty(_binding.PendingConverterKey))
        {
            return;
        }

        var transferSucceeded = false;
        try
        {
            _isUpdating = true;

            var sourceValue = GetSourceValue();
            var convertedValue = Convert(sourceValue, applyStringFormat: false);

            // Apply StringFormat if specified
            if (convertedValue != null && !string.IsNullOrEmpty(_binding.StringFormat))
            {
                try
                {
                    convertedValue = string.Format(
                        _binding.ConverterCulture ?? CultureInfo.CurrentCulture,
                        _binding.StringFormat,
                        convertedValue);
                }
                catch (FormatException)
                {
                    // Invalid StringFormat — use unconverted value rather than crashing
                }
            }

            var targetValue = BindingValueCoercion.Coerce(
                convertedValue,
                TargetProperty.PropertyType,
                _binding.ConverterCulture ?? CultureInfo.CurrentCulture);

            if (!TrySetTargetValue(targetValue))
                return;
            TransferTemplateCssRadius();

            // Validate data errors for the target update
            if (_binding.ValidatesOnNotifyDataErrors && _notifyDataErrorInfo != null)
            {
                ValidateNotifyDataErrorInfo();
            }

            if (_binding.ValidatesOnDataErrors)
            {
                ValidateDataErrorInfo();
            }

            transferSucceeded = true;
        }
        finally
        {
            _isUpdating = false;
        }

        if (transferSucceeded && _binding.NotifyOnTargetUpdated)
        {
            RaiseDataTransferEvent(Binding.TargetUpdatedEvent);
        }
    }

    private void RaiseDataTransferEvent(RoutedEvent routedEvent)
    {
        if (Target is not UIElement targetElement)
        {
            return;
        }

        targetElement.RaiseEvent(new DataTransferEventArgs(Target, TargetProperty)
        {
            RoutedEvent = routedEvent,
            Source = Target,
            Item = ResolvedSource,
        });
    }

    private void ResolveDataSource()
    {
        var previousProperty = _sourceProperty;
        var previousType = previousProperty == null ? null : _effectiveSource?.GetType();
        _effectiveSource = null;
        _sourceProperty = null;
        _sourceDependencyProperty = null;
        _sourceSetter = null;
        _sourceSetterType = null;
        _sourceAccessorName = null;

        // Priority: explicit Source > ElementName > RelativeSource > DataContext
        if (_binding.Source != null)
        {
            ResolvedSource = _binding.Source;
        }
        else if (!string.IsNullOrEmpty(_binding.ElementName))
        {
            // Resolve element by name - walk up the visual tree looking for named element
            ResolvedSource = FindElementByName(Target, _binding.ElementName);
        }
        else if (_binding.RelativeSource != null)
        {
            ResolvedSource = ResolveRelativeSource();
        }
        else
        {
            // Use DataContext
            ResolvedSource = GetDataContext();
        }

        _dataSourceProvider = ResolvedSource as DataSourceProvider;
        if (_dataSourceProvider != null && !_binding.BindsDirectlyToSource)
        {
            ResolvedSource = _dataSourceProvider.Data;
        }

        // Resolve property from path
        if (ResolvedSource != null && _binding.Path != null)
        {
            ResolveSourceProperty(previousType, previousProperty);
        }
    }

    private static object? FindElementByName(DependencyObject target, string elementName)
    {
        // First, try to find the element in the current scope
        if (target is FrameworkElement fe)
        {
            // Use FindName which walks up the tree looking in each element's named scope
            var found = fe.FindName(elementName);
            if (found != null)
            {
                return found;
            }

            // If not found in named scopes, try walking up the visual tree
            // looking for an element with matching Name property
            return FindElementInVisualTree(fe, elementName);
        }
        return null;
    }

    private static object? FindElementInVisualTree(FrameworkElement start, string elementName)
    {
        // Walk up to find the root or template root
        FrameworkElement? root = start;
        while (root.VisualParent is FrameworkElement parent)
        {
            root = parent;
        }

        // Search down the tree for the named element
        return SearchVisualTreeForName(root, elementName);
    }

    private static FrameworkElement? SearchVisualTreeForName(Visual? visual, string elementName)
    {
        if (visual == null) return null;

        // Check if this element has the name we're looking for
        if (visual is FrameworkElement fe && fe.Name == elementName)
        {
            return fe;
        }

        // Search children
        var childCount = visual.VisualChildrenCount;
        for (int i = 0; i < childCount; i++)
        {
            var child = visual.GetVisualChild(i);
            var found = SearchVisualTreeForName(child, elementName);
            if (found != null)
            {
                return found;
            }
        }

        return null;
    }

    private object? ResolveRelativeSource()
    {
        var relativeSource = _binding.RelativeSource;
        if (relativeSource == null)
            return null;

        switch (relativeSource.Mode)
        {
            case RelativeSourceMode.Self:
                return Target;

            case RelativeSourceMode.TemplatedParent:
                // Return the control that owns the template containing this element
                if (Target is FrameworkElement fe)
                {
                    return fe.TemplatedParent;
                }
                return null;

            case RelativeSourceMode.FindAncestor:
                return FindAncestor(relativeSource.AncestorType, relativeSource.AncestorLevel);

            default:
                return null;
        }
    }

    private object? FindAncestor(Type? ancestorType, int level)
    {
        if (ancestorType == null || Target is not Visual visual)
            return null;

        var current = visual.VisualParent;
        var count = 0;

        while (current != null)
        {
            if (ancestorType.IsAssignableFrom(current.GetType()))
            {
                count++;
                if (count >= level)
                    return current;
            }
            current = current.VisualParent;
        }

        return null;
    }

    private object? GetDataContext()
    {
        // Walk the target's framework tree, or the mentor supplied by an owning
        // control for a non-visual dependency object, to find the nearest DataContext.
        FrameworkElement? current = GetDataContextElement();
        while (current != null)
        {
            var context = current.DataContext;
            if (context != null)
                return context;
            current = current.VisualParent as FrameworkElement;
        }
        return null;
    }

    private FrameworkElement? GetDataContextElement()
        => Target as FrameworkElement ?? Target.BindingMentor;

    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "The JALXAML source generator registers application-local binding types through AotTypeRegistry.Register(Type), whose DAM contract preserves their public properties. PropertyAccessorRegistry keeps reflection only as the lookup mechanism for that preserved metadata or for explicitly registered external accessors.")]
    private void ResolveSourceProperty(Type? previousType = null, PropertyInfo? previousProperty = null)
    {
        _effectiveSource = null;
        _sourceProperty = null;
        _sourceDependencyProperty = null;
        _sourceSetter = null;
        _sourceSetterType = null;
        _sourceAccessorName = null;

        if (ResolvedSource == null || _binding.Path == null)
            return;

        var segments = _binding.Path.CachedParsedSegments;
        if (segments.Length == 0)
            return;

        // Navigate to the object containing the final property using the
        // AOT-safe PropertyAccessorRegistry (with reflection fallback).
        object? current = EvaluateXPath(ResolvedSource);
        for (int i = 0; i < segments.Length - 1; i++)
        {
            if (current == null) return;
            if (!_binding.Path.TryReadBindingSegment(current, segments[i], out var next))
                return;
            current = next;
        }

        if (current == null) return;

        _effectiveSource = current;
        var lastSegment = segments[segments.Length - 1];
        var dependencySource = current as DependencyObject;
        if (dependencySource != null)
            _sourceDependencyProperty = _binding.Path.TryGetAttachedDependencyProperty(lastSegment);
        if (_sourceDependencyProperty != null)
            return;

        var sourceType = current.GetType();
        if (PropertyAccessorRegistry.TryGetSetter(sourceType, lastSegment, out _sourceSetter, out _sourceSetterType)
            || PropertyAccessorRegistry.TryGet(sourceType, lastSegment, out _))
            _sourceAccessorName = lastSegment;
        if (_sourceSetterType is not null)
            return;

        // Recycled rows often replace the item while keeping the same CLR
        // member. Resolve the new path owner before reusing its metadata.
        _sourceProperty = previousProperty != null && current.GetType() == previousType && previousProperty.Name == lastSegment
            ? previousProperty
            : PropertyAccessorRegistry.TryGetPropertyInfo(current, lastSegment);
        if (_sourceProperty == null && dependencySource != null)
            _sourceDependencyProperty = DependencyProperty.FromName(dependencySource.GetType(), lastSegment);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "The JALXAML source generator registers application-local binding types through AotTypeRegistry.Register(Type), whose DAM contract preserves their public properties. PropertyAccessorRegistry keeps reflection only as the lookup mechanism for that preserved metadata or for explicitly registered external accessors.")]
    private object? GetSourceValue()
    {
        if (ResolvedSource == null)
            return _binding.FallbackValue;

        object? root = EvaluateXPath(ResolvedSource);
        if (root == null)
            return _binding.FallbackValue;

        var path = _binding.Path;
        if (path == null || path.CachedParsedSegments.Length == 0)
            return root;

        // Navigate the path
        object? current = root;
        foreach (var segment in path.CachedParsedSegments)
        {
            if (current == null)
                return _binding.FallbackValue;

            // Reuse the final member's metadata while its owner and path
            // match. Other nodes and reparented or replaced sources resolve normally.
            var resolvedProperty = ReferenceEquals(current, _effectiveSource) && _sourceProperty?.Name == segment
                ? _sourceProperty
                : null;
            if (!path.TryReadBindingSegment(current, segment, out var next, resolvedProperty))
                return _binding.FallbackValue;

            current = next;
        }

        return current ?? _binding.TargetNullValue;
    }

    private object? EvaluateXPath(object source)
    {
        var xpath = _binding.XPath;
        if (string.IsNullOrEmpty(xpath))
        {
            return source;
        }

        var namespaceManager = Binding.GetXmlNamespaceManager(Target);
        return source switch
        {
            XmlNode node => namespaceManager == null
                ? node.SelectSingleNode(xpath)
                : node.SelectSingleNode(xpath, namespaceManager),
            XPathNavigator navigator => namespaceManager == null
                ? navigator.SelectSingleNode(xpath)
                : navigator.SelectSingleNode(xpath, namespaceManager),
            IXPathNavigable navigable => SelectXPathNode(navigable.CreateNavigator(), xpath, namespaceManager),
            _ => _binding.FallbackValue,
        };
    }

    private static XPathNavigator? SelectXPathNode(
        XPathNavigator? navigator,
        string xpath,
        XmlNamespaceManager? namespaceManager)
    {
        if (navigator == null)
        {
            return null;
        }

        return namespaceManager == null
            ? navigator.SelectSingleNode(xpath)
            : navigator.SelectSingleNode(xpath, namespaceManager);
    }

    private object? Convert(object? value, bool applyStringFormat)
    {
        if (_binding.Converter != null)
        {
            value = _binding.Converter.Convert(
                value,
                TargetProperty.PropertyType,
                _binding.ConverterParameter,
                _binding.ConverterCulture ?? System.Globalization.CultureInfo.CurrentCulture);
        }

        if (applyStringFormat && value != null && !string.IsNullOrEmpty(_binding.StringFormat))
        {
            try
            {
                value = string.Format(_binding.StringFormat, value);
            }
            catch (FormatException)
            {
                // Invalid StringFormat — return unconverted value rather than crashing
            }
        }

        return value;
    }

    private object? ConvertBack(object? value)
    {
        if (_binding.Converter != null)
        {
            value = _binding.Converter.ConvertBack(
                value,
                _sourceSetterType ?? _sourceDependencyProperty?.PropertyType ?? _sourceProperty?.PropertyType ?? typeof(object),
                _binding.ConverterParameter,
                _binding.ConverterCulture ?? System.Globalization.CultureInfo.CurrentCulture);
        }

        return value;
    }

    private void SubscribeToSource()
    {
        // OneTime transfers once for each data context. Keep the context watcher so
        // late/replaced row items resolve, without observing the source or its path.
        if (GetEffectiveMode() == BindingMode.OneTime)
        {
            UpdateDataContextSubscription(GetDataContextElement());
            return;
        }

        if (_dataSourceProvider != null && !_binding.BindsDirectlyToSource)
        {
            DataChangedEventManager.RemoveListener(_dataSourceProvider, this);
            DataChangedEventManager.AddListener(_dataSourceProvider, this);
        }

        // 全部 subscribe 都先 unsubscribe 防重 — 调用方（OnDataContextChanged、Activate 二次激活等）
        // 可能在没 UnsubscribeFromSource 的情况下调本方法，避免 handler 累积
        // 让 PropertyChanged 触发数倍数 UpdateTarget。
        if (ResolvedSource is INotifyPropertyChanged notify)
        {
            _sourceNotify = notify;
            // WeakEventManager：source 用弱引用持 handler，target 被 GC 时 BindingExpression
            // 跟着 GC，handler 引用自动失效；先 Remove 防重复订阅累积。
            PropertyChangedEventManager.RemoveHandler(_sourceNotify, _sourcePcHandler, "");
            PropertyChangedEventManager.AddHandler(_sourceNotify, _sourcePcHandler, "");
        }

        _dependencySourceSubscription?.Detach();
        if (ResolvedSource is DependencyObject depObj)
        {
            // A whole-object binding follows source replacement through the
            // context/provider subscription. Its dependency-property callback
            // has no path member to observe.
            bool watchTemplateRadius = Styling.CssBorderRadiusProperties.IsTemplateRadiusBinding(
                _binding.TemplateSourceProperty, TargetProperty);
            if (watchTemplateRadius || _binding.Path is { CachedParsedSegments.Length: > 0 })
            {
                (_dependencySourceSubscription ??= new WeakDependencySourceSubscription(this)).Attach(depObj, watchTemplateRadius,
                    followsDataContext: _binding.Source is null && string.IsNullOrEmpty(_binding.ElementName) && _binding.RelativeSource is null);
            }
        }

        // Also subscribe to DataContext changes. Non-visual dependency objects can
        // receive a framework mentor from their owning control.
        UpdateDataContextSubscription(GetDataContextElement());

        // Subscribe to LostFocus for UpdateSourceTrigger.LostFocus
        if (!_listensForLostFocus && _binding.UpdateSourceTrigger == UpdateSourceTrigger.LostFocus && Target is UIElement targetElement)
        {
            LostFocusEventManager.AddListener(targetElement, this);
            _listensForLostFocus = true;
        }

        // Subscribe to INotifyDataErrorInfo if enabled
        if (_binding.ValidatesOnNotifyDataErrors && ResolvedSource is INotifyDataErrorInfo ndei)
        {
            _notifyDataErrorInfo = ndei;
            _notifyDataErrorInfo.ErrorsChanged += OnErrorsChanged;

            // Check for initial errors
            ValidateNotifyDataErrorInfo();
        }

        // Subscribe to intermediate objects for nested property paths (e.g., Address.City)
        SubscribeToIntermediates();

        // Subscribe to mutations on the converter and its parameter so that target
        // re-conversion happens automatically when their notification properties change.
        SubscribeToConverter();
    }

    private void UnsubscribeFromSource(bool keepDataContextSubscription = false)
    {
        if (_dataSourceProvider != null)
        {
            DataChangedEventManager.RemoveListener(_dataSourceProvider, this);
            _dataSourceProvider = null;
        }

        if (_sourceNotify != null)
        {
            PropertyChangedEventManager.RemoveHandler(_sourceNotify, _sourcePcHandler, "");
            _sourceNotify = null;
        }

        _dependencySourceSubscription?.Detach();

        if (!keepDataContextSubscription)
            UpdateDataContextSubscription(null);

        if (_listensForLostFocus)
        {
            _listensForLostFocus = false;
            LostFocusEventManager.RemoveListener(Target, this);
        }

        if (_notifyDataErrorInfo != null)
        {
            _notifyDataErrorInfo.ErrorsChanged -= OnErrorsChanged;
            _notifyDataErrorInfo = null;
        }

        UnsubscribeFromIntermediates();
        UnsubscribeFromConverter();
    }

    private void UpdateDataContextSubscription(FrameworkElement? element)
    {
        if (_dataContextElement?.TryGetTarget(out var previousElement) == true)
        {
            if (ReferenceEquals(previousElement, element))
                return;

            previousElement.DataContextChanged -= OnDataContextChanged;
        }

        _dataContextElement = element == null ? null : new WeakReference<FrameworkElement>(element);
        if (element != null)
            element.DataContextChanged += OnDataContextChanged;
    }

    private void SubscribeToConverter()
    {
        // 先解除任何遗留订阅（与 source/intermediate 同样的 “防重” 风格），允许多次 Activate
        // 或 DataContext 切换路径都安全调用本方法。
        UnsubscribeFromConverter();

        var converter = _binding.Converter;
        if (converter != null)
        {
            // 同一实例若同时实现 DependencyObject 与 INotifyPropertyChanged，
            // 优先走 DP 通道避免双触发；纯 INPC 实现则走 PropertyChanged。
            if (converter is DependencyObject convDo)
            {
                _converterDepObj = convDo;
                convDo.PropertyChangedInternal += OnConverterDependencyPropertyChanged;
            }
            else if (converter is INotifyPropertyChanged convNpc)
            {
                _converterNotify = convNpc;
                PropertyChangedEventManager.AddHandler(convNpc, _converterPcHandler, "");
            }
        }

        var parameter = _binding.ConverterParameter;
        if (parameter != null)
        {
            if (parameter is DependencyObject paramDo)
            {
                _converterParamDepObj = paramDo;
                paramDo.PropertyChangedInternal += OnConverterParameterDependencyPropertyChanged;
            }
            else if (parameter is INotifyPropertyChanged paramNpc)
            {
                _converterParamNotify = paramNpc;
                PropertyChangedEventManager.AddHandler(paramNpc, _converterParamPcHandler, "");
            }
        }
    }

    private void UnsubscribeFromConverter()
    {
        if (_converterNotify != null)
        {
            PropertyChangedEventManager.RemoveHandler(_converterNotify, _converterPcHandler, "");
            _converterNotify = null;
        }

        if (_converterDepObj != null)
        {
            _converterDepObj.PropertyChangedInternal -= OnConverterDependencyPropertyChanged;
            _converterDepObj = null;
        }

        if (_converterParamNotify != null)
        {
            PropertyChangedEventManager.RemoveHandler(_converterParamNotify, _converterParamPcHandler, "");
            _converterParamNotify = null;
        }

        if (_converterParamDepObj != null)
        {
            _converterParamDepObj.PropertyChangedInternal -= OnConverterParameterDependencyPropertyChanged;
            _converterParamDepObj = null;
        }
    }

    private void OnConverterPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Converter 任意属性变化都应触发整套 binding 重算 —— Converter 没有 “路径” 概念，
        // 任何状态字段都可能影响 Convert/ConvertBack 的输出。_isUpdating 防止 Convert
        // 内部对自身属性 setter 的副作用产生递归。
        if (_isUpdating || !IsActive) return;
        UpdateTarget();
    }

    private void OnConverterDependencyPropertyChanged(DependencyProperty dp, object? oldValue, object? newValue)
    {
        if (_isUpdating || !IsActive) return;
        UpdateTarget();
    }

    private void OnConverterParameterPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isUpdating || !IsActive) return;
        UpdateTarget();
    }

    private void OnConverterParameterDependencyPropertyChanged(DependencyProperty dp, object? oldValue, object? newValue)
    {
        if (_isUpdating || !IsActive) return;
        UpdateTarget();
    }

    // The same expression follows many data items as its container is recycled.
    // Reuse its callbacks while keeping the source's reference to the binding weak.
    private sealed class WeakDependencySourceSubscription
    {
        private readonly WeakReference<BindingExpression> _expression;
        private readonly Action<DependencyProperty, object?, object?> _propertyChanged;
        private Action? _radiusChanged;
        private DependencyObject? _source;

        public DependencyObject? Source => _source;

        public WeakDependencySourceSubscription(BindingExpression expression)
        {
            _expression = new(expression);
            _propertyChanged = OnPropertyChanged;
        }

        public void Attach(DependencyObject source, bool watchRadius, bool followsDataContext)
        {
            _source = source;
            if (followsDataContext)
                source.AddBindingPropertyChangedHandler(_propertyChanged);
            else
                source.PropertyChangedInternal += _propertyChanged;
            if (watchRadius)
                source.CssCornerRadiusPresentationChanged += _radiusChanged ??= OnRadiusChanged;
        }

        public void Detach()
        {
            if (_source is not { } source) return;
            _source = null;
            source.PropertyChangedInternal -= _propertyChanged;
            if (_radiusChanged != null)
                source.CssCornerRadiusPresentationChanged -= _radiusChanged;
        }

        private void OnPropertyChanged(DependencyProperty property, object? oldValue, object? newValue)
        {
            if (_source == null) return;
            if (_expression.TryGetTarget(out var expression))
                expression.OnSourceDependencyPropertyChanged(property);
            else
                Detach();
        }

        private void OnRadiusChanged()
        {
            if (_source == null) return;
            if (_expression.TryGetTarget(out var expression))
                expression.TransferTemplateCssRadius();
            else
                Detach();
        }
    }

    private void UnsubscribeFromIntermediates()
    {
        if (_intermediateDependencySubscriptions != null)
        {
            foreach (var (source, _, handler) in _intermediateDependencySubscriptions)
                source.PropertyChangedInternal -= handler;
            _intermediateDependencySubscriptions = null;
        }
        if (_intermediateSubscriptions != null)
        {
            foreach (var (notify, _, _) in _intermediateSubscriptions)
            {
                PropertyChangedEventManager.RemoveHandler(notify, _intermediatePcHandler, "");
            }
            _intermediateSubscriptions = null;
        }
        if (_indexedCollectionSubscriptions != null)
        {
            foreach (var collection in _indexedCollectionSubscriptions)
                CollectionChangedEventManager.RemoveHandler(collection, _indexedCollectionChangedHandler);
            _indexedCollectionSubscriptions = null;
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "Intermediate path segments use the same application-local types registered by the JALXAML source generator through AotTypeRegistry.Register(Type); that DAM contract preserves public property metadata for this subscription walk.")]
    private void SubscribeToIntermediates()
    {
        UnsubscribeFromIntermediates();

        if (_binding.Path == null) return;
        var segments = _binding.Path.CachedParsedSegments;
        if (segments.Length == 0) return;

        // The root subscription already observes a direct property. XPath and
        // indexers can introduce additional objects even with one segment.
        if (segments.Length == 1 && string.IsNullOrEmpty(_binding.XPath) &&
            (ResolvedSource is not DependencyObject || ReferenceEquals(ResolvedSource, _dependencySourceSubscription?.Source)) &&
            !PropertyPath.TryGetIndexedSegment(segments[0], out _, out _))
            return;

        object? current = ResolvedSource == null ? null : EvaluateXPath(ResolvedSource);
        // Subscribe to intermediate objects (segments[0] through segments[Length-2]).
        // Segment 0's property changing on ResolvedSource is already handled by _sourceNotify,
        // but we still need to subscribe to the *value* of segment 0 (the intermediate object)
        // for changes to segment 1, and so on.
        for (int i = 0; i < segments.Length; i++)
        {
            if (current == null) break;
            if (current is DependencyObject dependencySource && !ReferenceEquals(current, _dependencySourceSubscription?.Source))
            {
                var property = _binding.Path.TryGetAttachedDependencyProperty(PropertyPath.BindingPropertyName(segments[i])) ??
                    DependencyProperty.FromName(current.GetType(), PropertyPath.BindingPropertyName(segments[i]));
                if (property != null && _intermediateDependencySubscriptions?.Any(entry =>
                    ReferenceEquals(entry.Source, dependencySource) && entry.Property == property) != true)
                {
                    var weakExpression = new WeakReference<BindingExpression>(this);
                    Action<DependencyProperty, object?, object?>? handler = null;
                    handler = (changed, _, _) =>
                    {
                        if (weakExpression.TryGetTarget(out var expression))
                        {
                            if (changed == property) expression.RefreshSourcePath();
                        }
                        else dependencySource.PropertyChangedInternal -= handler;
                    };
                    dependencySource.AddBindingPropertyChangedHandler(handler);
                    (_intermediateDependencySubscriptions ??= new()).Add((dependencySource, property, handler));
                }
            }
            if (PropertyPath.TryGetIndexedSegment(segments[i], out var propertyName, out _))
            {
                object? collection = current;
                if (propertyName.Length > 0 && !_binding.Path.TryReadBindingSegment(current, propertyName, out collection))
                    break;
                if (collection is INotifyCollectionChanged changed)
                {
                    CollectionChangedEventManager.AddHandler(changed, _indexedCollectionChangedHandler);
                    (_indexedCollectionSubscriptions ??= new()).Add(changed);
                }
                else if (collection is INotifyPropertyChanged indexedNotify && !ReferenceEquals(indexedNotify, _sourceNotify))
                {
                    PropertyChangedEventManager.AddHandler(indexedNotify, _intermediatePcHandler, "");
                    (_intermediateSubscriptions ??= new()).Add((indexedNotify, "Item[]", false));
                }
            }
            if (i == segments.Length - 1 || !_binding.Path.TryReadBindingSegment(current, segments[i], out var intermediateObj))
                break;

            if (intermediateObj is INotifyPropertyChanged inpc &&
                (intermediateObj is not DependencyObject ||
                 (_binding.Path.TryGetAttachedDependencyProperty(PropertyPath.BindingPropertyName(segments[i + 1])) ??
                    DependencyProperty.FromName(intermediateObj.GetType(), PropertyPath.BindingPropertyName(segments[i + 1]))) == null))
            {
                // Subscribe to this intermediate object for property changes
                // (e.g., for path A.B.C, subscribe to A's value for "B" changes)
                PropertyChangedEventManager.AddHandler(inpc, _intermediatePcHandler, "");
                var nextSegment = segments[i + 1];
                bool isFinalProperty = i + 1 == segments.Length - 1 &&
                    !PropertyPath.TryGetIndexedSegment(nextSegment, out _, out _);
                (_intermediateSubscriptions ??= new()).Add((inpc, PropertyPath.BindingPropertyName(nextSegment), isFinalProperty));
            }
            current = intermediateObj;
        }
    }

    private void OnIndexedCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshSourcePath();

    private void RefreshSourcePath()
    {
        if (_isUpdating || !IsActive) return;
        ResolveSourceProperty();
        SubscribeToIntermediates();
        UpdateTarget();
    }

    private void OnIntermediatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isUpdating) return;
        if (_binding.Path == null) return;

        // Find which intermediate this sender corresponds to
        if (_intermediateSubscriptions != null)
        {
            foreach (var (notify, propertyName, isFinalProperty) in _intermediateSubscriptions)
            {
                if (ReferenceEquals(notify, sender))
                {
                    // Only react if the changed property matches the segment we care about,
                    // or if PropertyName is null/empty (meaning all properties changed)
                    if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == propertyName)
                    {
                        ResolveSourceProperty();
                        // A named change to the final property keeps the path's owners in place.
                        // Indexers and broad notifications can change which objects to observe.
                        if (!isFinalProperty || string.IsNullOrEmpty(e.PropertyName) ||
                            !ReferenceEquals(_effectiveSource, notify))
                            SubscribeToIntermediates();
                        UpdateTarget();
                    }
                    return;
                }
            }
        }
    }

    private void OnErrorsChanged(object? sender, DataErrorsChangedEventArgs e)
    {
        if (_binding.Path == null)
            return;

        var propertyName = _sourceDependencyProperty?.Name ?? _binding.Path.CachedParsedSegments.LastOrDefault() ?? _binding.Path.Path;

        // Check if the changed property matches our binding path
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == propertyName)
        {
            // Clear existing errors and revalidate
            if (_notifyDataErrorInfo != null && _notifyDataErrorInfo.HasErrors)
            {
                ClearValidationErrors();
                ValidateNotifyDataErrorInfo();
            }
            else
            {
                ClearValidationErrors();
            }
        }
    }

    private void OnSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isUpdating) return;
        if (_binding.Path == null)
            return;

        // Check if the changed property is in our path
        if (string.IsNullOrEmpty(e.PropertyName) ||
            _binding.Path.CachedParsedSegments.Length > 0
                && PropertyPath.BindingPropertyName(_binding.Path.CachedParsedSegments[0]) == e.PropertyName)
        {
            // For nested paths (e.g., Address.City), when the top-level property changes
            // (e.g., Address), we need to re-resolve the entire property chain and
            // re-subscribe to the new intermediate objects
            if (_binding.Path.CachedParsedSegments.Length > 1
                || PropertyPath.TryGetIndexedSegment(_binding.Path.CachedParsedSegments[0], out _, out _))
            {
                ResolveSourceProperty();
                SubscribeToIntermediates();
            }
            UpdateTarget();
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "Owner-qualified paths use the same registered XAML type resolver as PropertyPath reads; explicit DependencyProperty parameters require no reflection.")]
    private void OnSourceDependencyPropertyChanged(DependencyProperty dp)
    {
        if (_isUpdating) return;
        if (_binding.Path == null)
            return;

        // Check if the changed property matches our path
        if (_binding.Path.CachedParsedSegments.Length > 0
            && (_binding.Path.TryGetAttachedDependencyProperty(PropertyPath.BindingPropertyName(_binding.Path.CachedParsedSegments[0])) is { } property
                ? property == dp
                : PropertyPath.BindingPropertyName(_binding.Path.CachedParsedSegments[0]) == dp.Name))
        {
            // For nested paths, re-resolve the property chain and re-subscribe intermediates
            if (_binding.Path.CachedParsedSegments.Length > 1
                || PropertyPath.TryGetIndexedSegment(_binding.Path.CachedParsedSegments[0], out _, out _))
            {
                ResolveSourceProperty();
                SubscribeToIntermediates();
            }
            UpdateTarget();
        }
        else if (Styling.CssBorderRadiusProperties.IsTemplatePresentationInput(dp)) TransferTemplateCssRadius();
    }

    private void TransferTemplateCssRadius()
    {
        if (!IsActive || !Styling.CssBorderRadiusProperties.IsTemplateRadiusBinding(_binding.TemplateSourceProperty, TargetProperty)) return;
        if (_binding.Converter is null && string.IsNullOrEmpty(_binding.PendingConverterKey) && ResolvedSource is FrameworkElement source)
            Styling.CssBorderRadiusProperties.TransferTemplate(source, Target);
        else Styling.CssBorderRadiusProperties.ClearTemplate(Target);
    }

    internal override void OnTargetValueChanged()
    {
        if (_binding.UpdateSourceTrigger is UpdateSourceTrigger.Default or UpdateSourceTrigger.PropertyChanged)
            UpdateSource();
    }

    private void OnDataContextChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        // An earlier handler can clear this binding during the same event.
        if (_dataContextElement?.TryGetTarget(out var element) != true || !ReferenceEquals(element, sender))
            return;

        // Descendant propagation reactivates bindings before raising this event.
        // A binding already attached to the new context has transferred its value.
        if (IsActive && Status == BindingStatus.Active && _dataSourceProvider is null &&
            e.NewValue is { } context &&
            ReferenceEquals(ResolvedSource, context) &&
            _binding.Source is null && _binding.RelativeSource is null &&
            string.IsNullOrEmpty(_binding.ElementName) && !_binding.IsAsync &&
            string.IsNullOrEmpty(_binding.PendingConverterKey) && ReferenceEquals(GetDataContext(), context))
        {
            return;
        }

        // The target or its mentor still owns the context listener as the source changes.
        UnsubscribeFromSource(keepDataContextSubscription: true);
        ResolveDataSource();

        // 关键：首次 Activate 时若 visual tree 还没建立，ResolvedSource = null →
        // Status 设为 Unattached、IsActive = false，仅 subscribe Target.DataContextChanged
        // 等 DataContext 后续就绪。
        // 当 DataContext 终于就绪触发本回调时，必须把 IsActive 升回 true，否则
        // 下方 UpdateTarget() 会因 if (!IsActive) 直接 return —— 表现为
        // "Source PropertyChanged 永远到不了 Converter / Target 永远停留在初值"。
        if (ResolvedSource != null || _binding.Source != null)
        {
            IsActive = true;
            Status = BindingStatus.Active;
            AttachToBindingGroup();
        }
        else
        {
            // DataContext 已切回 null：把 binding 标回 Unattached，等下一次再就绪。
            IsActive = false;
            Status = BindingStatus.Unattached;
        }

        SubscribeToSource();
        UpdateTarget();
    }

    private BindingMode GetEffectiveMode()
    {
        if (_binding.Mode != BindingMode.Default)
            return _binding.Mode;

        var metadata = TargetProperty.GetMetadata(Target.GetType());
        return metadata is FrameworkPropertyMetadata { BindsTwoWayByDefault: true }
            ? BindingMode.TwoWay
            : BindingMode.OneWay;
    }
}

/// <summary>
/// Specifies the status of a binding.
/// </summary>
public enum BindingStatus
{
    /// <summary>
    /// The binding has not been activated yet.
    /// </summary>
    Unattached,

    /// <summary>
    /// The binding is inactive.
    /// </summary>
    Inactive,

    /// <summary>
    /// The binding is active and working.
    /// </summary>
    Active,

    /// <summary>
    /// The binding is detached.
    /// </summary>
    Detached,

    /// <summary>
    /// The binding is waiting for an asynchronous request to complete.
    /// </summary>
    AsyncRequestPending,

    /// <summary>
    /// The binding encountered an error while resolving.
    /// </summary>
    PathError,

    /// <summary>
    /// The binding cannot update because of source validation errors.
    /// </summary>
    UpdateTargetError,

    /// <summary>
    /// The binding cannot update because of target validation errors.
    /// </summary>
    UpdateSourceError
}
