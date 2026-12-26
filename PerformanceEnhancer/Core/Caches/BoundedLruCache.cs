namespace PerformanceEnhancer.Core.Caches;

/// <summary>
/// Thread-safe bounded least-recently-used (LRU) cache with deterministic
/// eviction and evicted-node reuse so steady-state writes avoid allocating
/// new list nodes.
/// </summary>
/// <typeparam name="TKey">Lookup key type.</typeparam>
/// <typeparam name="TValue">Cached value type.</typeparam>
public sealed class BoundedLruCache<TKey, TValue> where TKey : notnull {
  private readonly record struct Entry(TKey Key, TValue Value);

  private readonly int _capacity;
  private readonly Dictionary<TKey, LinkedListNode<Entry>> _map;
  private readonly LinkedList<Entry> _order = new();
  private readonly Lock _gate = new();

  /// <summary>
  /// Creates a bounded LRU cache.
  /// </summary>
  /// <param name="capacity">Max retained entries (must be &gt;= 1).</param>
  /// <param name="comparer">Optional key equality comparer.</param>
  public BoundedLruCache(
    int capacity,
    IEqualityComparer<TKey>? comparer = null) {
    if (capacity < 1) {
      throw new ArgumentOutOfRangeException(nameof(capacity));
    }
    _capacity = capacity;
    _map = new Dictionary<TKey, LinkedListNode<Entry>>(capacity, comparer);
  }

  /// <summary>
  /// Gets the maximum number of entries retained before eviction.
  /// </summary>
  public int Capacity => _capacity;

  /// <summary>
  /// Gets the current number of stored entries.
  /// </summary>
  public int Count {
    get {
      lock (_gate) {
        return _map.Count;
      }
    }
  }

  /// <summary>
  /// Attempts to look up a value and promotes the entry to most-recently-used.
  /// </summary>
  /// <param name="key">Lookup key.</param>
  /// <param name="value">Receives cached value on hit.</param>
  /// <returns><c>true</c> if the key was present.</returns>
  public bool TryGet(TKey key, out TValue value) {
    lock (_gate) {
      if (_map.TryGetValue(key, out LinkedListNode<Entry>? node)) {
        if (!ReferenceEquals(node, _order.First)) {
          _order.Remove(node);
          _order.AddFirst(node);
        }
        value = node.Value.Value;
        return true;
      }
      value = default!;
      return false;
    }
  }

  /// <summary>
  /// Inserts or updates a key-value pair, reusing the evicted
  /// least-recently-used node when capacity is reached.
  /// </summary>
  /// <param name="key">Cache key.</param>
  /// <param name="value">Cache value.</param>
  public void Set(TKey key, TValue value) {
    lock (_gate) {
      if (_map.TryGetValue(key, out LinkedListNode<Entry>? existing)) {
        existing.Value = new Entry(key, value);
        if (!ReferenceEquals(existing, _order.First)) {
          _order.Remove(existing);
          _order.AddFirst(existing);
        }
        return;
      }

      LinkedListNode<Entry> node;
      if (_map.Count >= _capacity && _order.Last != null) {
        node = _order.Last;
        _order.RemoveLast();
        _map.Remove(node.Value.Key);
        node.Value = new Entry(key, value);
      } else {
        node = new LinkedListNode<Entry>(new Entry(key, value));
      }

      _order.AddFirst(node);
      _map[key] = node;
    }
  }

  /// <summary>
  /// Removes all entries from the cache.
  /// </summary>
  public void Clear() {
    lock (_gate) {
      _map.Clear();
      _order.Clear();
    }
  }
}
