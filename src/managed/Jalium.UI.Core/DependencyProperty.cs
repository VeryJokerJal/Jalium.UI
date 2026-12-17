using System.Collections.Concurrent;

namespace Jalium.UI;

/// <summary>
/// Represents a dependency property that can be registered on a <see cref="DependencyObject"/>.
/// </summary>
public sealed class DependencyProperty
{
    private static readonly ConcurrentDictionary<(Type, string), DependencyProperty> _registered = new();
    private static readonly ConcurrentDictionary<Type, byte> _cctorPrimed = new();
    private static int _globalIndex;
    private static readonly object _globalIndexSync = new();
    private static DependencyProperty?[] _propertiesByGlobalIndex = new DependencyProperty?[128];

    // Value stores retain the integer key rather than another property reference
    // in every entry. Only enumeration needs to resolve that key. Registration
    // publishes the lookup before exposing the property through _registered.
    internal static DependencyProperty FromGlobalIndex(int index)
        => Volatile.Read(ref _propertiesByGlobalIndex)[index]!;

    private static void PublishGlobalIndex(DependencyProperty property)
    {
        lock (_globalIndexSync)
        {
            var properties = _propertiesByGlobalIndex;
            if (property.GlobalIndex >= properties.Length)
            {
                var expanded = new DependencyProperty?[Math.Max(property.GlobalIndex + 1, properties.Length * 2)];
                Array.Copy(properties, expanded, properties.Length);
                expanded[property.GlobalIndex] = property;
                Volatile.Write(ref _propertiesByGlobalIndex, expanded);
            }
            else
            {
                Volatile.Write(ref properties[property.GlobalIndex], property);
            }
        }
    }

    private static void DiscardGlobalIndex(DependencyProperty property)
    {
        // Concurrent duplicate registrations create a temporary candidate. It
        // must not become a permanent root in the index when another one wins.
        lock (_globalIndexSync)
        {
            Volatile.Write(ref _propertiesByGlobalIndex[property.GlobalIndex], null);
        }
    }

    /// <summary>
    /// Represents an unset value for a dependency property.
    /// This is used to indicate that a property has no value set, or has mixed values in a selection.
    /// </summary>
    public static readonly object UnsetValue = new UnsetValueType();

    /// <summary>
    /// Internal type representing an unset value.
    /// </summary>
    private sealed class UnsetValueType
    {
        public override string ToString() => "{DependencyProperty.UnsetValue}";
    }

    /// <summary>
    /// Per-type metadata for types that called <see cref="AddOwner(Type, PropertyMetadata?)"/> or
    /// <see cref="OverrideMetadata(Type, PropertyMetadata)"/>.
    /// Enables different types sharing the same DependencyProperty to have different callbacks and defaults.
    /// </summary>
    // OwnerType/DefaultMetadata already represent the original owner's entry.
    // Allocate an override map only when another type supplies metadata.
    private Dictionary<Type, PropertyMetadata>? _typeMetadata;

    /// <summary>
    /// Cache for <see cref="GetMetadata(Type)"/> lookups to avoid repeated type-hierarchy walks.
    /// </summary>
    private MetadataLookupCache? _metadataCache;

    private sealed record MetadataCacheEntry(Type Type, PropertyMetadata Metadata);

    private sealed class MetadataLookupCache
    {
        // Writers already hold _metadataSync. One stripe retains lock-free
        // reads without allocating a CPU-count-sized lock array per property.
        internal readonly ConcurrentDictionary<Type, MetadataCacheEntry> Entries = new(1, 4);
        internal MetadataCacheEntry? Last;
    }

    /// <summary>
    /// Serializes metadata-map mutations with cache lookups. A per-property lock keeps unrelated
    /// dependency properties independent and is reentrant so metadata <c>OnApply</c> callbacks can
    /// query the metadata currently being applied.
    /// </summary>
    private readonly object _metadataSync = new();

    // Most dependency properties never override metadata after registration.
    // In that overwhelmingly common case every target type uses
    // DefaultMetadata, so consulting the per-property ConcurrentDictionary on
    // every GetValue is pure overhead. The flag is published before the first
    // override is applied; readers then fall back to the synchronized cache
    // path until that override either commits or rolls back.
    private int _hasTypeMetadata;
    internal bool HasTypeMetadata => Volatile.Read(ref _hasTypeMetadata) != 0;

    // Lazily-synthesized boxed default(T) for a non-nullable value-type property whose registered
    // metadata default is null (see GetEffectiveDefaultValue). A synthesized value-type default is never
    // null, so a non-null box is its own publication signal — no separate "computed" flag (which would
    // carry a store-ordering hole on weak memory models, ARM64), and a benign recompute is harmless.
    private object? _valueTypeDefaultBox;
    private readonly Type _valueValidationType;

    /// <summary>
    /// Gets the property name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the property type.
    /// </summary>
    public Type PropertyType { get; }

    internal bool AcceptsNull { get; }

    // A non-brush property can never participate in mutable render-brush
    // ownership, even if its owner also has Background/Foreground entries.
    internal bool IsBrushProperty { get; }
    // Object-valued item identity must notify even when user data overrides Equals.
    internal bool UsesReferenceIdentity { get; set; }
    internal bool AreValuesEqual(object? left, object? right) => UsesReferenceIdentity
        ? ReferenceEquals(left, right) : Equals(left, right);

    private bool _typeMetadataInherits;
    private bool _typeMetadataCoerces;
    private long _inheritanceVersion;
    private bool _isApplyingMetadata;
    private Predicate<DependencyObject>? _defaultCoercionCondition;
    internal bool MayInherit => DefaultMetadata.Inherits || Volatile.Read(ref _typeMetadataInherits) || Volatile.Read(ref _isApplyingMetadata);
    internal bool MayCoerce => DefaultMetadata.CoerceValueCallback != null || Volatile.Read(ref _typeMetadataCoerces) || Volatile.Read(ref _isApplyingMetadata);

    // Some registered coercion callbacks only change the value when an
    // optional feature is active. A metadata override has its own rules.
    internal bool MayCoerceOnRead(DependencyObject owner) =>
        MayCoerce && (Volatile.Read(ref _defaultCoercionCondition) is not { } condition ||
                      Volatile.Read(ref _hasTypeMetadata) != 0 || condition(owner));

    internal DependencyProperty SetDefaultCoercionCondition(Predicate<DependencyObject> condition)
    {
        Volatile.Write(ref _defaultCoercionCondition, condition);
        return this;
    }

    // Zero means no inheritable value has been stored or animated and no
    // type metadata has been overridden. Metadata defaults have no provider.
    internal long InheritanceVersion => Volatile.Read(ref _inheritanceVersion);

    internal void InvalidateInheritedSources()
    {
        if (MayInherit) Interlocked.Increment(ref _inheritanceVersion);
    }

    /// <summary>
    /// Gets the owner type that registered this property.
    /// </summary>
    public Type OwnerType { get; }
    internal bool IsAttached { get; }

    /// <summary>
    /// Gets the default metadata for this property.
    /// </summary>
    public PropertyMetadata DefaultMetadata { get; }

    /// <summary>
    /// Gets a value indicating whether this is a read-only property.
    /// </summary>
    public bool ReadOnly { get; }

    /// <summary>
    /// Gets the global index for this property (used for fast lookup).
    /// </summary>
    public int GlobalIndex { get; }

    /// <summary>
    /// Gets the value-validation callback supplied at registration. When set,
    /// <see cref="DependencyObject.SetValue(DependencyProperty, object?)"/> and
    /// <see cref="DependencyObject.SetCurrentValue(DependencyProperty, object?)"/>
    /// invoke it and reject the write with <see cref="ArgumentException"/>
    /// when the callback returns <see langword="false"/>. Mirrors the WPF
    /// <c>DependencyProperty.ValidateValueCallback</c> contract — used by enum
    /// attached properties (<c>TextOptions.TextRenderingMode</c>, …) to fence
    /// out-of-range values at the API boundary instead of letting them rot
    /// in the property store.
    /// </summary>
    public ValidateValueCallback? ValidateValueCallback { get; }

    private DependencyProperty(string name, Type propertyType, Type ownerType, PropertyMetadata? metadata, bool readOnly, ValidateValueCallback? validateValueCallback, bool isAttached)
    {
        Name = name;
        PropertyType = propertyType;
        Type? nullableUnderlyingType = Nullable.GetUnderlyingType(propertyType);
        AcceptsNull = nullableUnderlyingType is not null || !propertyType.IsValueType;
        _valueValidationType = nullableUnderlyingType ?? propertyType;
        IsBrushProperty = typeof(Jalium.UI.Media.Brush).IsAssignableFrom(propertyType);
        OwnerType = ownerType;
        IsAttached = isAttached;
        DefaultMetadata = metadata ?? new PropertyMetadata();
        ReadOnly = readOnly;
        ValidateValueCallback = validateValueCallback;
        GlobalIndex = Interlocked.Increment(ref _globalIndex);
        PublishGlobalIndex(this);
    }

    /// <summary>
    /// Runs the registered <see cref="ValidateValueCallback"/> against <paramref name="value"/>.
    /// Returns <see langword="true"/> when no callback is registered.
    /// </summary>
    /// <remarks>
    /// NOTE — divergence from WPF: WPF's <c>IsValidValue</c> is the conjunction
    /// <c>IsValidType(value) &amp;&amp; (ValidateValueCallback == null || ValidateValueCallback(value))</c>.
    /// This method retains Jalium's callback-only behavior for source compatibility. Property-store
    /// boundaries and metadata registration therefore combine this method with <see cref="IsValidType"/>
    /// explicitly; callers that need to determine whether a value can actually be stored must do the same.
    /// </remarks>
    public bool IsValidValue(object? value)
    {
        return ValidateValueCallback is null || ValidateValueCallback(value);
    }

    /// <summary>
    /// Determines whether <paramref name="value"/> is type-compatible with this dependency
    /// property — i.e. whether it could be stored as the property's value without later throwing
    /// when the generated CLR accessor casts it back to <see cref="PropertyType"/>.
    /// </summary>
    /// <remarks>
    /// Mirrors WPF's public <c>DependencyProperty.IsValidType</c>. A <see langword="null"/> is
    /// acceptable only for reference types and <see cref="Nullable{T}"/>; a non-nullable value type
    /// (<c>Thickness</c>, <c>double</c>, <c>bool</c>, an enum, <c>CornerRadius</c>, …) cannot hold
    /// <see langword="null"/> and would throw <see cref="NullReferenceException"/> on unbox. A
    /// non-null value must be assignable to <see cref="PropertyType"/>. This is the type-assignability
    /// gate that <see cref="IsValidValue"/> deliberately does not perform — the latter only runs the
    /// registered <see cref="ValidateValueCallback"/>.
    /// </remarks>
    public bool IsValidType(object? value)
    {
        // A non-null value must be an instance of the property type. For a Nullable<T> property a
        // boxed T surfaces with runtime type T (boxed nullables don't exist), so compare against the
        // underlying T rather than Nullable<T> — otherwise a legal value would be rejected.
        return value is null ? AcceptsNull : _valueValidationType.IsInstanceOfType(value);
    }

    // Object animations declare no specific output type. Validate each sampled value
    // when it is applied to the property.
    internal bool IsAnimationTypeCompatible(Type animationType) =>
        animationType == typeof(object) || _valueValidationType.IsAssignableFrom(animationType);

    /// <summary>
    /// Registers a new dependency property.
    /// </summary>
    /// <param name="name">The property name.</param>
    /// <param name="propertyType">The property type.</param>
    /// <param name="ownerType">The owner type.</param>
    /// <param name="metadata">Optional property metadata.</param>
    /// <returns>The registered dependency property.</returns>
    public static DependencyProperty Register(string name, Type propertyType, Type ownerType, PropertyMetadata? metadata = null)
    {
        return Register(name, propertyType, ownerType, metadata, validateValueCallback: null);
    }

    /// <summary>
    /// Registers a new dependency property with a value-validation callback.
    /// Mirrors the WPF <c>DependencyProperty.Register(name, propertyType, ownerType, typeMetadata, validateValueCallback)</c> overload.
    /// </summary>
    public static DependencyProperty Register(string name, Type propertyType, Type ownerType, PropertyMetadata? metadata, ValidateValueCallback? validateValueCallback)
        => RegisterCore(name, propertyType, ownerType, metadata, validateValueCallback, isAttached: false);

    private static DependencyProperty RegisterCore(string name, Type propertyType, Type ownerType, PropertyMetadata? metadata, ValidateValueCallback? validateValueCallback, bool isAttached)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(propertyType);
        ArgumentNullException.ThrowIfNull(ownerType);

        if (metadata?.Sealed == true)
            throw new ArgumentException("Property metadata is already in use.", nameof(metadata));

        ValidateDefaultValue(metadata, propertyType, ownerType, name, validateValueCallback);

        var key = (ownerType, name);
        if (_registered.TryGetValue(key, out var existing))
            return existing;
        var dp = new DependencyProperty(name, propertyType, ownerType, metadata, readOnly: false, validateValueCallback, isAttached);

        if (!_registered.TryAdd(key, dp))
        {
            DiscardGlobalIndex(dp);
            // Return the existing property if already registered (handles concurrent registration)
            return _registered[key];
        }

        dp.DefaultMetadata.Seal(dp, ownerType);

        return dp;
    }

    /// <summary>
    /// Registers a new read-only dependency property.
    /// </summary>
    /// <param name="name">The property name.</param>
    /// <param name="propertyType">The property type.</param>
    /// <param name="ownerType">The owner type.</param>
    /// <param name="metadata">Optional property metadata.</param>
    /// <returns>The dependency property key for the read-only property.</returns>
    public static DependencyPropertyKey RegisterReadOnly(string name, Type propertyType, Type ownerType, PropertyMetadata? metadata = null)
    {
        return RegisterReadOnly(name, propertyType, ownerType, metadata, validateValueCallback: null);
    }

    /// <summary>
    /// Registers a new read-only dependency property with a value-validation callback.
    /// </summary>
    public static DependencyPropertyKey RegisterReadOnly(string name, Type propertyType, Type ownerType, PropertyMetadata? metadata, ValidateValueCallback? validateValueCallback)
        => RegisterReadOnlyCore(name, propertyType, ownerType, metadata, validateValueCallback, isAttached: false);

    private static DependencyPropertyKey RegisterReadOnlyCore(string name, Type propertyType, Type ownerType, PropertyMetadata? metadata, ValidateValueCallback? validateValueCallback, bool isAttached)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(propertyType);
        ArgumentNullException.ThrowIfNull(ownerType);

        if (metadata?.Sealed == true)
            throw new ArgumentException("Property metadata is already in use.", nameof(metadata));

        ValidateDefaultValue(metadata, propertyType, ownerType, name, validateValueCallback);

        var key = (ownerType, name);
        if (_registered.TryGetValue(key, out var existing))
            return new DependencyPropertyKey(existing);
        var dp = new DependencyProperty(name, propertyType, ownerType, metadata, readOnly: true, validateValueCallback, isAttached);

        if (!_registered.TryAdd(key, dp))
        {
            DiscardGlobalIndex(dp);
            // Return the existing property key if already registered (handles concurrent registration)
            return new DependencyPropertyKey(_registered[key]);
        }

        dp.DefaultMetadata.Seal(dp, ownerType);

        return new DependencyPropertyKey(dp);
    }

    /// <summary>
    /// Registers a new attached dependency property.
    /// </summary>
    /// <param name="name">The property name.</param>
    /// <param name="propertyType">The property type.</param>
    /// <param name="ownerType">The owner type.</param>
    /// <param name="metadata">Optional property metadata.</param>
    /// <returns>The registered dependency property.</returns>
    public static DependencyProperty RegisterAttached(string name, Type propertyType, Type ownerType, PropertyMetadata? metadata = null)
        => RegisterCore(name, propertyType, ownerType, metadata, validateValueCallback: null, isAttached: true);

    /// <summary>
    /// Registers a new attached dependency property with a value-validation callback.
    /// Mirrors the WPF <c>DependencyProperty.RegisterAttached(name, propertyType, ownerType, defaultMetadata, validateValueCallback)</c> overload.
    /// </summary>
    public static DependencyProperty RegisterAttached(string name, Type propertyType, Type ownerType, PropertyMetadata? metadata, ValidateValueCallback? validateValueCallback)
        => RegisterCore(name, propertyType, ownerType, metadata, validateValueCallback, isAttached: true);

    /// <summary>
    /// Registers a new read-only attached dependency property.
    /// </summary>
    public static DependencyPropertyKey RegisterAttachedReadOnly(
        string name,
        Type propertyType,
        Type ownerType,
        PropertyMetadata? defaultMetadata)
    {
        return RegisterAttachedReadOnly(
            name,
            propertyType,
            ownerType,
            defaultMetadata,
            validateValueCallback: null);
    }

    /// <summary>
    /// Registers a new read-only attached dependency property with a value-validation callback.
    /// </summary>
    public static DependencyPropertyKey RegisterAttachedReadOnly(
        string name,
        Type propertyType,
        Type ownerType,
        PropertyMetadata? defaultMetadata,
        ValidateValueCallback? validateValueCallback)
    {
        return RegisterReadOnlyCore(name, propertyType, ownerType, defaultMetadata, validateValueCallback, isAttached: true);
    }

    private static void ValidateDefaultValue(PropertyMetadata? metadata, Type propertyType, Type ownerType, string name, ValidateValueCallback? validateValueCallback)
    {
        if (metadata is null)
            return;

        var defaultValue = metadata.DefaultValue;

        // Preserve Jalium's established null-default behavior for value types. GetEffectiveDefaultValue
        // synthesizes default(T) for non-nullable value types, while Nullable<T> legitimately remains null.
        if (defaultValue is null && propertyType.IsValueType)
            return;

        var targetType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        if (defaultValue is not null && !targetType.IsInstanceOfType(defaultValue))
        {
            throw new ArgumentException(
                $"Default value of dependency property '{ownerType.Name}.{name}' has type " +
                $"'{defaultValue.GetType().FullName}', but the property type is '{propertyType.FullName}'.");
        }

        // WPF rejects registrations whose default value already fails the validator —
        // catch the inconsistency at registration time rather than letting every read
        // of the unset value silently return an illegal default.
        if (validateValueCallback is not null && !validateValueCallback(defaultValue))
        {
            throw new ArgumentException(
                $"Default value of dependency property '{ownerType.Name}.{name}' is not valid according to its ValidateValueCallback.");
        }
    }

    /// <summary>
    /// AOT-safe lookup: walks the type hierarchy of <paramref name="ownerType"/> and returns the
    /// first registered <see cref="DependencyProperty"/> with the given <paramref name="name"/>.
    /// Avoids reflection over <c>NameProperty</c> static fields. Returns <c>null</c> if none is found.
    /// </summary>
    /// <param name="ownerType">Owner type to start the search from. Walks up the inheritance chain.</param>
    /// <param name="name">Property name (without the trailing "Property" suffix).</param>
    /// <remarks>
    /// In NativeAOT / PublishTrimmed builds a type's static field initializers — which are how
    /// every framework <c>FooProperty = DependencyProperty.Register(...)</c> populates the
    /// registry — only run on first static access of that type. Pure XAML-driven workloads
    /// (StartupUri Window, framework Themes loaded by name, &lt;Style TargetType="Button"&gt; in
    /// a ResourceDictionary) reach a type only as a string-resolved <c>System.Type</c> handle,
    /// which does NOT trigger the cctor. The registry is therefore empty for that type and
    /// every Setter / Trigger / Binding lookup returns null, leaving the visual tree unstyled.
    /// On a cache miss we walk the inheritance chain once per type and force the cctor via
    /// <see cref="System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor"/>, then
    /// retry. JIT builds are unaffected — RunClassConstructor is a no-op when the cctor has
    /// already run, and the priming flag short-circuits subsequent calls.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2059:RunClassConstructor",
        Justification = "This is the priming site for the AOT registry described in this method's doc comment: a string-resolved framework Type (e.g. a <Style TargetType=\"Button\"> resolved by name from a ResourceDictionary) reaches us as a runtime System.Type whose cctor has not run, so its FooProperty = DependencyProperty.Register(...) static fields never populated the registry. We force the cctor so the DependencyProperty fields self-register. We never construct instances of the type or call any of its members reflectively here — only its static field initializers run, and those code paths are reachable through normal (non-reflective) use of the same framework controls, so the trimmer already preserves them. There is no DAM member kind that satisfies RunClassConstructor for a runtime-supplied Type; suppressing at this leaf is the documented AOT contract for XAML-driven styling.")]
    public static DependencyProperty? FromName(Type ownerType, string name)
    {
        ArgumentNullException.ThrowIfNull(ownerType);
        ArgumentNullException.ThrowIfNull(name);

        for (Type? type = ownerType; type != null; type = type.BaseType)
        {
            if (_registered.TryGetValue((type, name), out var dp))
                return dp;
        }

        // Cache miss — prime the static constructors along the inheritance chain.
        var primedAny = false;
        for (Type? type = ownerType; type != null; type = type.BaseType)
        {
            if (_cctorPrimed.TryAdd(type, 0))
            {
                System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(type.TypeHandle);
                primedAny = true;
            }
        }

        if (!primedAny)
            return null;

        for (Type? type = ownerType; type != null; type = type.BaseType)
        {
            if (_registered.TryGetValue((type, name), out var dp))
                return dp;
        }

        return null;
    }

    /// <summary>
    /// Adds the specified type as an owner of this dependency property, optionally with type-specific metadata.
    /// This enables the WPF-style shared property pattern where multiple types (e.g. Control, TextBlock)
    /// share the same DependencyProperty instance so that property inheritance works across the visual tree.
    /// </summary>
    /// <param name="ownerType">The type to register as an additional owner.</param>
    /// <param name="typeMetadata">Optional metadata for this owner type. If null, the DefaultMetadata is used.</param>
    /// <returns>This DependencyProperty instance (for assignment to a static field).</returns>
    public DependencyProperty AddOwner(Type ownerType, PropertyMetadata? typeMetadata = null)
    {
        ArgumentNullException.ThrowIfNull(ownerType);

        if (typeMetadata is not null)
            OverrideMetadata(ownerType, typeMetadata);

        // Register under the new owner so the global registry can find it
        _registered.TryAdd((ownerType, Name), this);

        // Keep cache maintenance serialized with GetMetadata. OverrideMetadata already invalidates
        // the cache when owner-specific metadata was supplied; this second clear is harmless and
        // preserves the existing AddOwner invalidation behavior.
        lock (_metadataSync)
        {
            Volatile.Write(ref _metadataCache, null);
        }

        return this;
    }

    /// <summary>
    /// Overrides the metadata for this property when used by the specified type.
    /// </summary>
    /// <param name="forType">The type to override metadata for.</param>
    /// <param name="typeMetadata">The new metadata.</param>
    public void OverrideMetadata(Type forType, PropertyMetadata typeMetadata)
    {
        if (ReadOnly)
            throw new InvalidOperationException($"Metadata for read-only property '{Name}' must be overridden with its DependencyPropertyKey.");

        OverrideMetadataCore(forType, typeMetadata);
    }

    /// <summary>
    /// Overrides metadata for a read-only dependency property using its authorization key.
    /// </summary>
    public void OverrideMetadata(Type forType, PropertyMetadata typeMetadata, DependencyPropertyKey key)
    {
        ArgumentNullException.ThrowIfNull(key);

        if (!ReadOnly)
            throw new InvalidOperationException($"Dependency property '{Name}' is not read-only.");

        if (!ReferenceEquals(key.DependencyProperty, this))
            throw new ArgumentException($"The supplied key does not authorize metadata changes for '{Name}'.", nameof(key));

        OverrideMetadataCore(forType, typeMetadata);
    }

    private void OverrideMetadataCore(Type forType, PropertyMetadata typeMetadata)
    {
        ArgumentNullException.ThrowIfNull(forType);
        ArgumentNullException.ThrowIfNull(typeMetadata);

        if (!typeof(DependencyObject).IsAssignableFrom(forType))
            throw new ArgumentException("Metadata can only be overridden for DependencyObject-derived types.", nameof(forType));

        lock (_metadataSync)
        {
            if (typeMetadata.Sealed)
                throw new ArgumentException("Property metadata is already in use.", nameof(typeMetadata));

            if (forType == OwnerType || _typeMetadata?.ContainsKey(forType) == true)
                throw new ArgumentException($"Metadata is already registered for type '{forType.FullName}'.", nameof(forType));

            var baseMetadata = forType.BaseType is null
                ? DefaultMetadata
                : GetMetadata(forType.BaseType);

            if (!baseMetadata.GetType().IsAssignableFrom(typeMetadata.GetType()))
            {
                throw new ArgumentException(
                    $"Metadata type '{typeMetadata.GetType().FullName}' must derive from '{baseMetadata.GetType().FullName}'.",
                    nameof(typeMetadata));
            }

            if (typeMetadata.IsDefaultValueModified)
                ValidateDefaultValue(typeMetadata, PropertyType, forType, Name, ValidateValueCallback);

            typeMetadata.InvokeMerge(baseMetadata, this);
            // These are conservative capabilities, not the metadata for a
            // particular owner. Failed overrides may leave a slow path enabled.
            if (typeMetadata.Inherits) Volatile.Write(ref _typeMetadataInherits, true);
            if (typeMetadata.CoerceValueCallback != null) Volatile.Write(ref _typeMetadataCoerces, true);
            Interlocked.Increment(ref _inheritanceVersion);

            // Empty the old inherited answers before publishing the slow-path
            // flag. Once readers observe the flag they can no longer return a
            // stale cache entry while OnApply is still running.
            var metadataByType = _typeMetadata ??= new Dictionary<Type, PropertyMetadata>();
            Volatile.Write(ref _metadataCache, null);
            Volatile.Write(ref _hasTypeMetadata, 1);
            metadataByType[forType] = typeMetadata;
            bool wasApplyingMetadata = _isApplyingMetadata;
            Volatile.Write(ref _isApplyingMetadata, true);

            try
            {
                typeMetadata.Seal(this, forType);
                if (typeMetadata.Inherits) Volatile.Write(ref _typeMetadataInherits, true);
                if (typeMetadata.CoerceValueCallback != null) Volatile.Write(ref _typeMetadataCoerces, true);
                Interlocked.Increment(ref _inheritanceVersion);
            }
            catch
            {
                metadataByType.Remove(forType);
                Volatile.Write(ref _metadataCache, null);
                if (metadataByType.Count == 0)
                {
                    _typeMetadata = null;
                    Volatile.Write(ref _hasTypeMetadata, 0);
                }
                throw;
            }
            finally
            {
                Volatile.Write(ref _isApplyingMetadata, wasApplyingMetadata);
                // OnApply can query descendants before failing. Invalidate
                // those provisional source answers after rollback as well.
                Interlocked.Increment(ref _inheritanceVersion);
            }
        }
    }

    /// <summary>
    /// Gets the metadata for this property as used by the specified type.
    /// Walks up the type hierarchy to find the most specific metadata, falling back to DefaultMetadata.
    /// </summary>
    /// <param name="forType">The type to look up metadata for.</param>
    /// <returns>The most specific PropertyMetadata for the given type.</returns>
    public PropertyMetadata GetMetadata(Type forType)
    {
        ArgumentNullException.ThrowIfNull(forType);

        if (Volatile.Read(ref _hasTypeMetadata) == 0)
            return DefaultMetadata;

        // Keep the type and metadata in one immutable entry: two independent
        // volatile fields can pair one reader's type with another reader's value.
        // Replacing the cache on an override also prevents an in-flight old
        // lookup from publishing its answer into the new cache generation.
        var cache = Volatile.Read(ref _metadataCache);
        if (cache != null)
        {
            var last = Volatile.Read(ref cache.Last);
            if (last?.Type == forType)
                return last.Metadata;

            if (cache.Entries.TryGetValue(forType, out var cached))
            {
                Volatile.Write(ref cache.Last, cached);
                return cached.Metadata;
            }
        }

        lock (_metadataSync)
        {
            if (_hasTypeMetadata == 0)
                return DefaultMetadata;

            // An override may have replaced the cache while this reader waited.
            // Reentrant OnApply lookups can inspect provisional metadata, but
            // must not expose it to a reader outside this property lock.
            cache = _metadataCache;
            if (cache != null && cache.Entries.TryGetValue(forType, out var cached))
            {
                Volatile.Write(ref cache.Last, cached);
                return cached.Metadata;
            }

            var resolved = DefaultMetadata;
            var type = forType;
            while (type != null)
            {
                // Preserve the original owner's metadata barrier even when an
                // override is registered for one of that owner's base types.
                if (type == OwnerType)
                    break;

                if (_typeMetadata?.TryGetValue(type, out var metadata) == true)
                {
                    resolved = metadata;
                    break;
                }
                type = type.BaseType;
            }

            if (!_isApplyingMetadata)
            {
                if (cache == null)
                {
                    cache = new MetadataLookupCache();
                    Volatile.Write(ref _metadataCache, cache);
                }

                var entry = new MetadataCacheEntry(forType, resolved);
                cache.Entries[forType] = entry;
                Volatile.Write(ref cache.Last, entry);
            }
            return resolved;
        }
    }

    /// <summary>
    /// Gets the metadata used by a specific dependency object instance.
    /// </summary>
    public PropertyMetadata GetMetadata(DependencyObject dependencyObject)
    {
        ArgumentNullException.ThrowIfNull(dependencyObject);
        return GetMetadata(dependencyObject.GetType());
    }

    /// <summary>
    /// Gets the metadata used by a cached dependency-object type descriptor.
    /// </summary>
    public PropertyMetadata GetMetadata(DependencyObjectType? dependencyObjectType)
    {
        return dependencyObjectType is null
            ? DefaultMetadata
            : GetMetadata(dependencyObjectType.SystemType);
    }

    /// <summary>
    /// Returns the effective default value of this property as seen by <paramref name="forType"/>,
    /// guaranteeing that a non-nullable value-type property never yields <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// Mirrors WPF's <c>AutoCreateInstance</c> default-value behaviour. If a value-type property is
    /// registered with a null/absent metadata default (the 3-arg <see cref="Register(string, Type, Type)"/>
    /// overload, <c>new PropertyMetadata()</c>, or <c>PropertyMetadata(null)</c>), the registered default is
    /// <see langword="null"/> and the generated CLR getter (<c>(Thickness)GetValue(...)</c>) would unbox
    /// that null and throw at layout. Here a boxed <c>default(T)</c> is synthesized so a plain
    /// <see cref="DependencyObject.GetValue"/> with no higher-precedence value still returns a usable
    /// struct. Reference types and <see cref="Nullable{T}"/> keep their genuine null default.
    /// </remarks>
    internal object? GetEffectiveDefaultValue(Type forType)
    {
        var metadataDefault = GetMetadata(forType).DefaultValue;
        if (metadataDefault is not null)
            return metadataDefault;

        // Null metadata default: legal for reference types and Nullable<T>; for a non-nullable value
        // type, synthesize default(T) once and reuse the boxed instance.
        if (AcceptsNull)
            return null;

        // A synthesized value-type default is never null, so the box doubles as its own "computed"
        // signal: gating solely on (box is null) is race-free on weak memory models (no separate flag
        // that could be observed set before the box store is visible) and cannot loop forever.
        var box = _valueTypeDefaultBox;
        if (box is null)
        {
            box = SynthesizeValueTypeDefault(PropertyType);
            _valueTypeDefaultBox = box;
        }

        return box;
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2067:RequiresUnreferencedCode",
        Justification = "Reached only for a non-nullable value type whose registered default is null. A value type always has an intrinsic parameterless (default) constructor performing zero-initialization that the trimmer never removes, so Activator.CreateInstance's PublicParameterlessConstructor requirement is structurally satisfied even though the value-type Type flowing in here does not carry the DAM annotation. The AOT-safe DefaultValueTypeBox table handles every primitive/enum/framework struct first; the Activator fallback runs only for an exotic user-defined struct DP registered with a null default.")]
    private static object SynthesizeValueTypeDefault(Type valueType)
        => BindingValueCoercion.DefaultValueTypeBox(valueType) ?? System.Activator.CreateInstance(valueType)!;

    /// <inheritdoc />
    public override string ToString() => $"{OwnerType.Name}.{Name}";

    /// <inheritdoc />
    public override int GetHashCode() => GlobalIndex;
}

/// <summary>
/// Key for a read-only dependency property, allowing internal set access.
/// </summary>
public sealed class DependencyPropertyKey
{
    /// <summary>
    /// Gets the associated dependency property.
    /// </summary>
    public DependencyProperty DependencyProperty { get; }

    internal DependencyPropertyKey(DependencyProperty dp)
    {
        DependencyProperty = dp;
    }

    /// <summary>
    /// Overrides metadata for the associated read-only dependency property.
    /// </summary>
    public void OverrideMetadata(Type forType, PropertyMetadata typeMetadata)
    {
        DependencyProperty.OverrideMetadata(forType, typeMetadata, this);
    }
}

/// <summary>
/// Metadata for a dependency property.
/// </summary>
public class PropertyMetadata
{
    private object? _defaultValue;
    private PropertyChangedCallback? _propertyChangedCallback;
    private CoerceValueCallback? _coerceValueCallback;
    private AutomaticTransitionFactoryCallback? _automaticTransitionFactory;
    private bool _inherits;
    private bool _defaultValueModified;
    private bool _inheritsModified;
    private bool _isSealed;

    /// <summary>
    /// Gets or sets the default value for the property.
    /// </summary>
    public object? DefaultValue
    {
        get => _defaultValue;
        set
        {
            ThrowIfSealed();

            if (ReferenceEquals(value, DependencyProperty.UnsetValue))
                throw new ArgumentException("DependencyProperty.UnsetValue cannot be used as a metadata default.", nameof(value));

            _defaultValue = value;
            _defaultValueModified = true;
        }
    }

    /// <summary>
    /// Gets the callback invoked when the property value changes.
    /// </summary>
    public PropertyChangedCallback? PropertyChangedCallback
    {
        get => _propertyChangedCallback;
        set
        {
            ThrowIfSealed();
            _propertyChangedCallback = value;
        }
    }

    /// <summary>
    /// Gets the callback invoked to coerce the property value.
    /// </summary>
    public CoerceValueCallback? CoerceValueCallback
    {
        get => _coerceValueCallback;
        set
        {
            ThrowIfSealed();
            _coerceValueCallback = value;
        }
    }

    /// <summary>
    /// Gets a value indicating whether this property inherits its value from parent elements.
    /// </summary>
    /// <remarks>
    /// The setter is intentionally <c>internal</c>: only <see cref="FrameworkPropertyMetadata"/>
    /// (which translates <see cref="FrameworkPropertyMetadataOptions.Inherits"/> into this flag)
    /// and the <see cref="PropertyMetadata"/> constructor that accepts an <c>inherits</c>
    /// parameter are allowed to write it. Public callers must go through
    /// <see cref="FrameworkPropertyMetadata"/> or the 4-arg <see cref="PropertyMetadata"/>
    /// constructor so the value is locked at construction time.
    /// </remarks>
    internal bool Inherits
    {
        get => _inherits;
        set
        {
            ThrowIfSealed();
            _inherits = value;
            _inheritsModified = true;
        }
    }

    /// <summary>
    /// Gets or sets the factory used to create automatic transition animations for this property.
    /// When null, the framework falls back to the global type-based animation factory.
    /// </summary>
    public AutomaticTransitionFactoryCallback? AutomaticTransitionFactory
    {
        get => _automaticTransitionFactory;
        set
        {
            ThrowIfSealed();
            _automaticTransitionFactory = value;
        }
    }

    /// <summary>
    /// Gets whether this metadata has been applied to a dependency property.
    /// </summary>
    protected bool IsSealed => _isSealed;

    internal bool Sealed => _isSealed;
    internal bool IsDefaultValueModified => _defaultValueModified;

    /// <summary>
    /// Initializes a new instance of the <see cref="PropertyMetadata"/> class.
    /// </summary>
    public PropertyMetadata()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PropertyMetadata"/> class.
    /// </summary>
    /// <param name="defaultValue">The default value.</param>
    public PropertyMetadata(object? defaultValue)
    {
        DefaultValue = defaultValue;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PropertyMetadata"/> class.
    /// </summary>
    /// <param name="propertyChangedCallback">The property changed callback.</param>
    public PropertyMetadata(PropertyChangedCallback? propertyChangedCallback)
    {
        PropertyChangedCallback = propertyChangedCallback;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PropertyMetadata"/> class.
    /// </summary>
    /// <param name="defaultValue">The default value.</param>
    /// <param name="propertyChangedCallback">The property changed callback.</param>
    public PropertyMetadata(object? defaultValue, PropertyChangedCallback? propertyChangedCallback)
    {
        DefaultValue = defaultValue;
        PropertyChangedCallback = propertyChangedCallback;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PropertyMetadata"/> class.
    /// </summary>
    /// <param name="defaultValue">The default value.</param>
    /// <param name="propertyChangedCallback">The property changed callback.</param>
    /// <param name="coerceValueCallback">The coerce value callback.</param>
    public PropertyMetadata(object? defaultValue, PropertyChangedCallback? propertyChangedCallback, CoerceValueCallback? coerceValueCallback)
    {
        DefaultValue = defaultValue;
        PropertyChangedCallback = propertyChangedCallback;
        CoerceValueCallback = coerceValueCallback;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PropertyMetadata"/> class.
    /// </summary>
    /// <param name="defaultValue">The default value.</param>
    /// <param name="propertyChangedCallback">The property changed callback.</param>
    /// <param name="coerceValueCallback">The coerce value callback.</param>
    /// <param name="inherits">Whether the property value inherits from parent elements.</param>
    public PropertyMetadata(object? defaultValue, PropertyChangedCallback? propertyChangedCallback, CoerceValueCallback? coerceValueCallback, bool inherits)
    {
        DefaultValue = defaultValue;
        PropertyChangedCallback = propertyChangedCallback;
        CoerceValueCallback = coerceValueCallback;
        Inherits = inherits;
    }

    /// <summary>
    /// Merges inherited metadata into this instance before it is applied.
    /// </summary>
    protected virtual void Merge(PropertyMetadata baseMetadata, DependencyProperty dp)
    {
        ArgumentNullException.ThrowIfNull(baseMetadata);
        ArgumentNullException.ThrowIfNull(dp);
        ThrowIfSealed();

        if (!_defaultValueModified)
            _defaultValue = baseMetadata.DefaultValue;

        if (baseMetadata.PropertyChangedCallback is not null)
            _propertyChangedCallback = baseMetadata.PropertyChangedCallback + _propertyChangedCallback;

        _coerceValueCallback ??= baseMetadata.CoerceValueCallback;
        _automaticTransitionFactory ??= baseMetadata.AutomaticTransitionFactory;

        if (!_inheritsModified)
            _inherits = baseMetadata.Inherits;
    }

    /// <summary>
    /// Called immediately before this metadata becomes immutable.
    /// </summary>
    protected virtual void OnApply(DependencyProperty dp, Type targetType)
    {
    }

    internal void InvokeMerge(PropertyMetadata baseMetadata, DependencyProperty dp)
    {
        Merge(baseMetadata, dp);
    }

    internal void Seal(DependencyProperty dp, Type targetType)
    {
        if (_isSealed)
            return;

        OnApply(dp, targetType);
        _isSealed = true;
    }

    internal void ThrowIfSealed()
    {
        if (_isSealed)
            throw new InvalidOperationException("Property metadata cannot be changed after it has been applied to a dependency property.");
    }
}

/// <summary>
/// Creates an automatic transition animation for a dependency property.
/// </summary>
/// <param name="property">The property being transitioned.</param>
/// <param name="fromValue">The currently displayed value.</param>
/// <param name="toValue">The new target base value.</param>
/// <param name="duration">The transition duration.</param>
/// <param name="timingFunction">The framework timing preset.</param>
/// <returns>An animation timeline, or null to fall back to the default type-based transition behavior.</returns>
public delegate IAnimationTimeline? AutomaticTransitionFactoryCallback(
    DependencyProperty property,
    object? fromValue,
    object? toValue,
    TimeSpan duration,
    TransitionTimingFunction timingFunction);

/// <summary>
/// Callback for property changed notifications.
/// </summary>
/// <param name="d">The dependency object.</param>
/// <param name="e">The event arguments.</param>
public delegate void PropertyChangedCallback(DependencyObject d, DependencyPropertyChangedEventArgs e);

/// <summary>
/// Callback for coercing property values.
/// </summary>
/// <param name="d">The dependency object.</param>
/// <param name="baseValue">The base value to coerce.</param>
/// <returns>The coerced value.</returns>
public delegate object? CoerceValueCallback(DependencyObject d, object? baseValue);

/// <summary>
/// Event arguments for dependency property changes.
/// </summary>
public readonly struct DependencyPropertyChangedEventArgs
{
    /// <summary>
    /// Gets the property that changed.
    /// </summary>
    public DependencyProperty Property { get; }

    /// <summary>
    /// Gets the old value.
    /// </summary>
    public object? OldValue { get; }

    /// <summary>
    /// Gets the new value.
    /// </summary>
    public object? NewValue { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="DependencyPropertyChangedEventArgs"/> struct.
    /// </summary>
    public DependencyPropertyChangedEventArgs(DependencyProperty property, object? oldValue, object? newValue)
    {
        Property = property;
        OldValue = oldValue;
        NewValue = newValue;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) =>
        Equals((DependencyPropertyChangedEventArgs)obj!);

    /// <summary>Compares two property-change records.</summary>
    public bool Equals(DependencyPropertyChangedEventArgs args) =>
        ReferenceEquals(Property, args.Property)
        && ReferenceEquals(OldValue, args.OldValue)
        && ReferenceEquals(NewValue, args.NewValue);

    /// <inheritdoc />
    public override int GetHashCode() => base.GetHashCode();

    public static bool operator ==(
        DependencyPropertyChangedEventArgs left,
        DependencyPropertyChangedEventArgs right) => left.Equals(right);

    public static bool operator !=(
        DependencyPropertyChangedEventArgs left,
        DependencyPropertyChangedEventArgs right) => !left.Equals(right);
}
