using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Jalium.UI;

/// <summary>
/// Stores the source-generated type catalog used by Jalium's reflection-shaped
/// features when an application is trimmed or compiled with NativeAOT.
/// </summary>
/// <remarks>
/// Application code does not need to populate this registry. The JALXAML source
/// generator emits a module initializer that registers one lazy provider for
/// every consuming assembly. The annotations on
/// <see cref="Register(Type)"/> preserve the constructors and public members needed
/// by MVVM discovery and string-path data binding.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class AotTypeRegistry
{
    private const DynamicallyAccessedMemberTypes RegisteredTypeMembers =
        DynamicallyAccessedMemberTypes.PublicConstructors |
        DynamicallyAccessedMemberTypes.PublicProperties |
        DynamicallyAccessedMemberTypes.PublicFields;

    private static readonly ConcurrentDictionary<Assembly, AssemblyCatalog> Catalogs = new();

    private sealed class RegisteredType
    {
        private Func<int, Array>? _arrayFactory;

        public RegisteredType(
            [DynamicallyAccessedMembers(RegisteredTypeMembers)] Type type)
        {
            Type = type;
        }

        [DynamicallyAccessedMembers(RegisteredTypeMembers)]
        public Type Type { get; }

        public void RegisterArrayFactory(Func<int, Array>? arrayFactory)
        {
            if (arrayFactory != null)
            {
                Interlocked.CompareExchange(ref _arrayFactory, arrayFactory, null);
            }
        }

        public bool TryCreateArray(int length, [NotNullWhen(true)] out Array? array)
        {
            var factory = Volatile.Read(ref _arrayFactory);
            if (factory == null)
            {
                array = null;
                return false;
            }

            array = factory(length);
            return true;
        }
    }

    /// <summary>
    /// Marks an assembly as source-generator aware, including assemblies that
    /// do not declare any registrable types.
    /// </summary>
    public static void RegisterAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        Catalogs
            .GetOrAdd(assembly, static _ => new AssemblyCatalog())
            .MarkGeneratedCatalog();
    }

    /// <summary>
    /// Registers a source-generated provider whose type entries are materialized
    /// the first time the assembly catalog is requested.
    /// </summary>
    public static void RegisterAssembly(Assembly assembly, Action typeProvider)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(typeProvider);

        Catalogs
            .GetOrAdd(assembly, static _ => new AssemblyCatalog())
            .RegisterGeneratedProvider(typeProvider);
    }

    /// <summary>
    /// Registers and preserves a type declared in a consuming assembly.
    /// </summary>
    /// <remarks>
    /// This runtime-typed overload records metadata and lookup identity only. Use
    /// <see cref="Register{T}()"/> when <c>x:Array</c> must construct an array of the type
    /// under NativeAOT.
    /// </remarks>
    public static void Register(
        [DynamicallyAccessedMembers(RegisteredTypeMembers)]
        Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        Catalogs
            .GetOrAdd(type.Assembly, static _ => new AssemblyCatalog())
            .Register(type, null);
    }

    /// <summary>
    /// Strongly typed registration that also supplies a statically compiled
    /// one-dimensional array factory for <c>x:Array</c> under NativeAOT.
    /// </summary>
    public static void Register<
        [DynamicallyAccessedMembers(RegisteredTypeMembers)] T>()
    {
        Catalogs
            .GetOrAdd(typeof(T).Assembly, static _ => new AssemblyCatalog())
            .Register(typeof(T), static length => new T[length]);
    }

    /// <summary>
    /// Creates a one-dimensional zero-based array when the element type was registered
    /// through the generic source-generated contract.
    /// </summary>
    public static bool TryCreateArray(
        Type elementType,
        int length,
        [NotNullWhen(true)] out Array? array)
    {
        ArgumentNullException.ThrowIfNull(elementType);
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        if (TryCreateWellKnownArray(elementType, length, out array))
        {
            return true;
        }

        if (Catalogs.TryGetValue(elementType.Assembly, out var catalog))
        {
            catalog.EnsureMaterialized();
            if (catalog.Types.TryGetValue(elementType, out var registered) &&
                registered.TryCreateArray(length, out array))
            {
                return true;
            }
        }

        array = null;
        return false;
    }

    private static bool TryCreateWellKnownArray(
        Type elementType,
        int length,
        [NotNullWhen(true)] out Array? array)
    {
        array = elementType == typeof(object) ? new object[length] :
            elementType == typeof(string) ? new string[length] :
            elementType == typeof(bool) ? new bool[length] :
            elementType == typeof(byte) ? new byte[length] :
            elementType == typeof(sbyte) ? new sbyte[length] :
            elementType == typeof(short) ? new short[length] :
            elementType == typeof(ushort) ? new ushort[length] :
            elementType == typeof(int) ? new int[length] :
            elementType == typeof(uint) ? new uint[length] :
            elementType == typeof(long) ? new long[length] :
            elementType == typeof(ulong) ? new ulong[length] :
            elementType == typeof(nint) ? new nint[length] :
            elementType == typeof(nuint) ? new nuint[length] :
            elementType == typeof(char) ? new char[length] :
            elementType == typeof(Half) ? new Half[length] :
            elementType == typeof(float) ? new float[length] :
            elementType == typeof(double) ? new double[length] :
            elementType == typeof(decimal) ? new decimal[length] :
            elementType == typeof(DateOnly) ? new DateOnly[length] :
            elementType == typeof(TimeOnly) ? new TimeOnly[length] :
            elementType == typeof(DateTime) ? new DateTime[length] :
            elementType == typeof(DateTimeOffset) ? new DateTimeOffset[length] :
            elementType == typeof(TimeSpan) ? new TimeSpan[length] :
            elementType == typeof(Guid) ? new Guid[length] :
            elementType == typeof(Uri) ? new Uri[length] :
            elementType == typeof(Type) ? new Type[length] :
            null;
        return array != null;
    }

    /// <summary>
    /// Returns the registered types for <paramref name="assembly"/>.
    /// </summary>
    public static bool TryGetTypes(
        Assembly assembly,
        [NotNullWhen(true)] out IReadOnlyList<Type>? types)
        => TryGetTypesCore(assembly, requireCompleteCatalog: false, out types);

    /// <summary>
    /// Returns only complete generated catalogs, allowing discovery callers to
    /// distinguish explicitly registered types from a full assembly catalog.
    /// </summary>
    public static bool TryGetCompleteTypes(
        Assembly assembly,
        [NotNullWhen(true)] out IReadOnlyList<Type>? types)
        => TryGetTypesCore(assembly, requireCompleteCatalog: true, out types);

    private static bool TryGetTypesCore(
        Assembly assembly, bool requireCompleteCatalog,
        [NotNullWhen(true)] out IReadOnlyList<Type>? types)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        if (!Catalogs.TryGetValue(assembly, out var catalog))
        {
            types = null;
            return false;
        }

        if (requireCompleteCatalog && !catalog.HasGeneratedCatalog)
        {
            types = null;
            return false;
        }

        catalog.EnsureMaterialized();
        types = catalog.Types.Values
            .Select(static registered => registered.Type)
            .OrderBy(static type => type.FullName, StringComparer.Ordinal)
            .ToArray();
        return true;
    }

    /// <summary>
    /// Looks up one generated catalog entry by CLR full name.
    /// </summary>
    public static bool TryGetType(
        Assembly assembly,
        string fullName,
        [NotNullWhen(true), DynamicallyAccessedMembers(RegisteredTypeMembers)] out Type? type)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentException.ThrowIfNullOrEmpty(fullName);

        if (!Catalogs.TryGetValue(assembly, out var catalog))
        {
            type = null;
            return false;
        }

        catalog.EnsureMaterialized();
        if (catalog.FullNames.TryGetValue(fullName, out var registered))
        {
            type = registered.Type;
            return true;
        }

        type = null;
        return false;
    }

    private sealed class AssemblyCatalog
    {
        private readonly object _providerGate = new();
        private Action? _typeProviders;
        private bool _isMaterializing;
        private bool _isMaterialized;
        private int _materializingThreadId;
        private int _hasGeneratedCatalog;

        public ConcurrentDictionary<Type, RegisteredType> Types { get; } = new();

        public ConcurrentDictionary<string, RegisteredType> FullNames { get; } =
            new(StringComparer.Ordinal);

        public void Register(
            [DynamicallyAccessedMembers(RegisteredTypeMembers)] Type type,
            Func<int, Array>? arrayFactory)
        {
            var registered = new RegisteredType(type);
            if (!Types.TryAdd(type, registered))
            {
                registered = Types[type];
            }

            registered.RegisterArrayFactory(arrayFactory);

            if (type.FullName is { } fullName)
            {
                FullNames.TryAdd(fullName, registered);
            }
        }

        public bool HasGeneratedCatalog => Volatile.Read(ref _hasGeneratedCatalog) != 0;

        public void MarkGeneratedCatalog()
        {
            Volatile.Write(ref _hasGeneratedCatalog, 1);
        }

        public void RegisterGeneratedProvider(Action typeProvider)
        {
            var invokeImmediately = false;
            var currentThreadId = Environment.CurrentManagedThreadId;

            lock (_providerGate)
            {
                while (_isMaterializing && _materializingThreadId != currentThreadId)
                {
                    Monitor.Wait(_providerGate);
                }

                // A provider can trigger another module initializer for this
                // assembly. Complete that nested registration on the owning
                // thread instead of waiting for our own materialization to end.
                if (_isMaterialized || _isMaterializing)
                {
                    invokeImmediately = true;
                }
                else
                {
                    _typeProviders += typeProvider;
                }
            }

            if (invokeImmediately)
            {
                typeProvider();
            }

            // Publish completeness only after the provider is either queued under the gate
            // or has completed its immediate re-entrant invocation. A concurrent catalog read
            // before this write safely uses its reflection fallback instead of observing a
            // transiently empty "complete" catalog.
            Volatile.Write(ref _hasGeneratedCatalog, 1);
        }

        public void EnsureMaterialized()
        {
            Action? providers;
            var currentThreadId = Environment.CurrentManagedThreadId;

            lock (_providerGate)
            {
                while (_isMaterializing)
                {
                    // A provider is allowed to query its own catalog. Returning the
                    // entries materialized so far avoids a same-thread deadlock.
                    if (_materializingThreadId == currentThreadId)
                    {
                        return;
                    }

                    Monitor.Wait(_providerGate);
                }

                if (_isMaterialized)
                {
                    return;
                }

                _isMaterializing = true;
                _materializingThreadId = currentThreadId;
                providers = _typeProviders;
                _typeProviders = null;
            }

            try
            {
                providers?.Invoke();
            }
            catch
            {
                lock (_providerGate)
                {
                    // Registration is idempotent, so retrying the complete provider
                    // list after a transient failure is safe.
                    _typeProviders = (Action?)Delegate.Combine(providers, _typeProviders);
                    _isMaterializing = false;
                    _materializingThreadId = 0;
                    Monitor.PulseAll(_providerGate);
                }

                throw;
            }

            lock (_providerGate)
            {
                _isMaterialized = true;
                _isMaterializing = false;
                _materializingThreadId = 0;
                Monitor.PulseAll(_providerGate);
            }
        }
    }
}
