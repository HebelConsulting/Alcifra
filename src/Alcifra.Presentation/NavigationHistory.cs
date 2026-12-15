namespace Alcifra.Presentation;

/// <summary>
/// Back/forward history of places visited in one workbench window (#2829), shared by the web and desktop clients so
/// both answer the same question ("where does Back go?") the same way. Session-only state: it lives in memory for the
/// window and is cleared on sign-out.
/// </summary>
/// <typeparam name="T">The place a client restores — a record with value equality.</typeparam>
public sealed class NavigationHistory<T>
    where T : notnull
{
    private readonly List<T> _back = [];
    private readonly List<T> _forward = [];
    private readonly IEqualityComparer<T> _comparer;
    private readonly int _capacity;

    public NavigationHistory(int capacity = 100, IEqualityComparer<T>? comparer = null)
    {
        _capacity = capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));
        _comparer = comparer ?? EqualityComparer<T>.Default;
    }

    /// <summary>The place currently visited, or default when nothing has been recorded yet.</summary>
    public T? Current { get; private set; }

    public bool HasCurrent { get; private set; }

    public bool CanGoBack => _back.Count > 0;

    public bool CanGoForward => _forward.Count > 0;

    /// <summary>The places behind the current one, oldest first (for tests and diagnostics).</summary>
    public IReadOnlyList<T> BackEntries => _back;

    /// <summary>The places ahead of the current one, next first.</summary>
    public IReadOnlyList<T> ForwardEntries => _forward;

    /// <summary>
    /// Records a visit. A visit to the place already current is ignored; any new visit clears the forward stack.
    /// Returns true when the current place changed.
    /// </summary>
    public bool Record(T entry)
    {
        if (HasCurrent && _comparer.Equals(Current!, entry))
        {
            return false;
        }

        if (HasCurrent)
        {
            _back.Add(Current!);
            if (_back.Count > _capacity)
            {
                _back.RemoveAt(0);
            }
        }

        Current = entry;
        HasCurrent = true;
        _forward.Clear();
        return true;
    }

    /// <summary>Steps back one place; returns false when there is nowhere to go.</summary>
    public bool TryBack(out T entry)
    {
        if (_back.Count == 0)
        {
            entry = default!;
            return false;
        }

        if (HasCurrent)
        {
            _forward.Add(Current!);
            if (_forward.Count > _capacity)
            {
                _forward.RemoveAt(0);
            }
        }

        entry = _back[^1];
        _back.RemoveAt(_back.Count - 1);
        Current = entry;
        HasCurrent = true;
        return true;
    }

    /// <summary>Steps forward one place; returns false when there is nowhere to go.</summary>
    public bool TryForward(out T entry)
    {
        if (_forward.Count == 0)
        {
            entry = default!;
            return false;
        }

        if (HasCurrent)
        {
            _back.Add(Current!);
            if (_back.Count > _capacity)
            {
                _back.RemoveAt(0);
            }
        }

        entry = _forward[^1];
        _forward.RemoveAt(_forward.Count - 1);
        Current = entry;
        HasCurrent = true;
        return true;
    }

    public void Clear()
    {
        _back.Clear();
        _forward.Clear();
        Current = default;
        HasCurrent = false;
    }
}
