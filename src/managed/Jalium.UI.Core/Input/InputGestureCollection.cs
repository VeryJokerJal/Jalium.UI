using System.Collections;
using System.Collections.ObjectModel;

namespace Jalium.UI.Input;

/// <summary>
/// Represents an ordered collection of InputGesture objects.
/// </summary>
public sealed class InputGestureCollection : IList<InputGesture>, IList
{
    private readonly List<InputGesture> _gestures;
    private volatile InputGesture[]? _dispatchSnapshot;
    private bool _isReadOnly;

    /// <summary>
    /// Initializes a new instance of the InputGestureCollection class.
    /// </summary>
    public InputGestureCollection()
    {
        _gestures = new List<InputGesture>();
        _isReadOnly = false;
    }

    /// <summary>
    /// Initializes a new instance of the InputGestureCollection class with the specified gestures.
    /// </summary>
    /// <param name="inputGestures">The gestures to add to the collection.</param>
    public InputGestureCollection(IList inputGestures)
    {
        ArgumentNullException.ThrowIfNull(inputGestures);
        _gestures = new List<InputGesture>(inputGestures.Count);
        foreach (object? value in inputGestures)
        {
            if (value is not InputGesture gesture)
                throw new NotSupportedException("Collection only accepts InputGesture instances.");
            _gestures.Add(gesture);
        }
        _isReadOnly = false;
    }

    /// <summary>
    /// Initializes a new instance of the InputGestureCollection class with the specified gestures and read-only state.
    /// </summary>
    internal InputGestureCollection(IEnumerable<InputGesture> gestures, bool isReadOnly)
    {
        _gestures = new List<InputGesture>(gestures);
        _isReadOnly = isReadOnly;
    }

    /// <summary>
    /// Gets or sets the gesture at the specified index.
    /// </summary>
    public InputGesture this[int index]
    {
        get => _gestures[index];
        set
        {
            CheckReadOnly();
            SetGesture(index, value);
        }
    }

    object? IList.this[int index]
    {
        get => _gestures[index];
        set
        {
            CheckReadOnly();
            if (value is InputGesture gesture)
                SetGesture(index, gesture);
        }
    }

    private void SetGesture(int index, InputGesture gesture)
    {
        lock (_gestures)
        {
            _gestures[index] = gesture;
            _dispatchSnapshot = null;
        }
    }

    // A gesture callback may edit this collection while matching. Keep the
    // current dispatch's view stable and publish a new snapshot after a change.
    internal ReadOnlySpan<InputGesture> GetDispatchSnapshot()
    {
        if (_dispatchSnapshot is { } snapshot)
            return snapshot;

        lock (_gestures)
            return _dispatchSnapshot ??= _gestures.ToArray();
    }

    /// <summary>
    /// Gets the number of gestures in the collection.
    /// </summary>
    public int Count => _gestures.Count;

    /// <summary>
    /// Gets a value indicating whether the collection is read-only.
    /// </summary>
    public bool IsReadOnly => _isReadOnly;

    bool IList.IsFixedSize => _isReadOnly;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => ((ICollection)_gestures).SyncRoot;

    /// <summary>
    /// Adds a gesture to the collection.
    /// </summary>
    public int Add(InputGesture inputGesture)
    {
        CheckReadOnly();
        ArgumentNullException.ThrowIfNull(inputGesture);
        return AppendGesture(inputGesture);
    }

    void ICollection<InputGesture>.Add(InputGesture item) => Add(item);

    private int AppendGesture(InputGesture gesture)
    {
        lock (_gestures)
        {
            _gestures.Add(gesture);
            _dispatchSnapshot = null;
            return _gestures.Count - 1;
        }
    }

    /// <summary>
    /// Adds the input gestures in <paramref name="collection"/> to the end of the collection.
    /// </summary>
    public void AddRange(ICollection collection)
    {
        CheckReadOnly();
        ArgumentNullException.ThrowIfNull(collection);
        if (collection.Count <= 0)
        {
            return;
        }

        foreach (object? item in collection)
        {
            if (item is not InputGesture gesture)
            {
                throw new NotSupportedException("Collection only accepts InputGesture instances.");
            }

            AppendGesture(gesture);
        }
    }

    int IList.Add(object? value)
    {
        CheckReadOnly();
        return value is InputGesture gesture ? AppendGesture(gesture) : -1;
    }

    /// <summary>
    /// Removes all gestures from the collection.
    /// </summary>
    public void Clear()
    {
        CheckReadOnly();
        lock (_gestures)
        {
            _gestures.Clear();
            _dispatchSnapshot = null;
        }
    }

    /// <summary>
    /// Determines whether the collection contains a specific gesture.
    /// </summary>
    public bool Contains(InputGesture item) => _gestures.Contains(item);
    bool IList.Contains(object? value) => value is InputGesture gesture && _gestures.Contains(gesture);

    /// <summary>
    /// Copies the gestures to an array.
    /// </summary>
    public void CopyTo(InputGesture[] array, int arrayIndex) => _gestures.CopyTo(array, arrayIndex);
    void ICollection.CopyTo(Array array, int index) => ((ICollection)_gestures).CopyTo(array, index);

    /// <summary>
    /// Returns an enumerator that iterates through the collection.
    /// </summary>
    public IEnumerator GetEnumerator() => _gestures.GetEnumerator();
    IEnumerator<InputGesture> IEnumerable<InputGesture>.GetEnumerator() => _gestures.GetEnumerator();

    /// <summary>
    /// Returns the index of the specified gesture.
    /// </summary>
    public int IndexOf(InputGesture item) => _gestures.IndexOf(item);
    int IList.IndexOf(object? value) => value is InputGesture gesture ? _gestures.IndexOf(gesture) : -1;

    /// <summary>
    /// Inserts a gesture at the specified index.
    /// </summary>
    public void Insert(int index, InputGesture item)
    {
        CheckReadOnly();
        lock (_gestures)
        {
            _gestures.Insert(index, item);
            _dispatchSnapshot = null;
        }
    }

    void IList.Insert(int index, object? value)
    {
        if (value is InputGesture gesture)
            Insert(index, gesture);
        else
            CheckReadOnly();
    }

    /// <summary>
    /// Removes the specified gesture from the collection.
    /// </summary>
    public void Remove(InputGesture inputGesture)
    {
        CheckReadOnly();
        RemoveGesture(inputGesture);
    }

    bool ICollection<InputGesture>.Remove(InputGesture item)
    {
        CheckReadOnly();
        return RemoveGesture(item);
    }

    void IList.Remove(object? value)
    {
        CheckReadOnly();
        if (value is InputGesture gesture)
            RemoveGesture(gesture);
    }

    private bool RemoveGesture(InputGesture gesture)
    {
        lock (_gestures)
        {
            if (!_gestures.Remove(gesture)) return false;
            _dispatchSnapshot = null;
            return true;
        }
    }

    /// <summary>
    /// Removes the gesture at the specified index.
    /// </summary>
    public void RemoveAt(int index)
    {
        CheckReadOnly();
        lock (_gestures)
        {
            _gestures.RemoveAt(index);
            _dispatchSnapshot = null;
        }
    }

    /// <summary>
    /// Makes this collection read-only.
    /// </summary>
    public void Seal()
    {
        _isReadOnly = true;
    }

    /// <summary>
    /// Makes this collection read-only.
    /// </summary>
    internal InputGestureCollection AsReadOnly()
    {
        return new InputGestureCollection(_gestures, true);
    }

    private void CheckReadOnly()
    {
        if (_isReadOnly)
            throw new NotSupportedException("Collection is read-only.");
    }
}
