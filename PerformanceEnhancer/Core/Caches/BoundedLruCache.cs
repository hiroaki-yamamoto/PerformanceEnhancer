using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PerformanceEnhancer.Core.Caches;

/// <summary>
/// Thread-safe bounded least-recently-used (LRU) cache backed by an
/// array-based intrusive doubly linked list. Eliminates per-node heap
/// allocations, improves CPU cache locality, and reuses evicted slots in
/// O(1) time.
/// </summary>
/// <typeparam name="TKey">Lookup key type.</typeparam>
/// <typeparam name="TValue">Cached value type.</typeparam>
public sealed class BoundedLruCache<TKey, TValue> where TKey : notnull {
  private struct Node {
    public TKey Key;
    public TValue Value;
    public int Prev;
    public int Next;
  }

  private const int None = -1;
  private const int InitialArrayCap = 32;

  private readonly int _capacity;
  private readonly Dictionary<TKey, int> _map;
  private readonly Lock _gate = new();
  private Node[] _nodes;
  private int _allocated;
  private int _count;
  private int _head = None;
  private int _tail = None;

  /// <summary>
  /// Creates a bounded LRU cache.
  /// </summary>
  /// <param name="capacity">Max retained entries (must be &gt;= 1).</param>
  /// <param name="comparer">Optional key equality comparer.</param>
  public BoundedLruCache(
    int capacity,
    IEqualityComparer<TKey>? comparer = null) {
    ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
    _capacity = capacity;
    int initialCap = Math.Min(capacity, InitialArrayCap);
    _map = new Dictionary<TKey, int>(initialCap, comparer);
    _nodes = new Node[initialCap];
  }

  /// <summary>
  /// Gets the maximum number of entries retained before eviction.
  /// </summary>
  public int Capacity => _capacity;

  /// <summary>
  /// Gets the current number of stored entries. Wait-free.
  /// </summary>
  public int Count => Volatile.Read(ref _count);

  /// <summary>
  /// Attempts to look up a value and promotes the entry to most-recently-used.
  /// </summary>
  /// <param name="key">Lookup key.</param>
  /// <param name="value">Receives cached value on hit.</param>
  /// <returns><c>true</c> if the key was present.</returns>
  public bool TryGet(TKey key, out TValue value) {
    lock (_gate) {
      ref int indexRef = ref CollectionsMarshal.GetValueRefOrNullRef(
        _map, key);
      if (!Unsafe.IsNullRef(ref indexRef)) {
        int index = indexRef;
        MoveToFront(index);
        value = _nodes[index].Value;
        return true;
      }
      value = default!;
      return false;
    }
  }

  /// <summary>
  /// Inserts or updates a key-value pair, reusing the evicted
  /// least-recently-used slot when capacity is reached.
  /// </summary>
  /// <param name="key">Cache key.</param>
  /// <param name="value">Cache value.</param>
  public void Set(TKey key, TValue value) {
    lock (_gate) {
      if (_map.Count < _capacity) {
        ref int slotRef = ref CollectionsMarshal.GetValueRefOrAddDefault(
          _map, key, out bool exists);
        if (exists) {
          _nodes[slotRef].Value = value;
          MoveToFront(slotRef);
          return;
        }
        int newSlot = AllocateSlot();
        slotRef = newSlot;
        _nodes[newSlot] = new Node {
          Key = key,
          Value = value,
          Prev = None,
          Next = None
        };
        AttachFront(newSlot);
        Volatile.Write(ref _count, _map.Count);
        return;
      }

      ref int existingRef = ref CollectionsMarshal.GetValueRefOrNullRef(
        _map, key);
      if (!Unsafe.IsNullRef(ref existingRef)) {
        int existing = existingRef;
        _nodes[existing].Value = value;
        MoveToFront(existing);
        return;
      }

      int slot;
      if (_tail != None) {
        slot = _tail;
        TKey evictedKey = _nodes[slot].Key;
        Detach(slot);
        _map.Remove(evictedKey);
      } else {
        slot = AllocateSlot();
      }

      _nodes[slot] = new Node {
        Key = key,
        Value = value,
        Prev = None,
        Next = None
      };
      AttachFront(slot);
      _map[key] = slot;
      Volatile.Write(ref _count, _map.Count);
    }
  }

  /// <summary>
  /// Removes all entries from the cache and clears stored references.
  /// </summary>
  public void Clear() {
    lock (_gate) {
      _map.Clear();
      if (_allocated > 0) {
        Array.Clear(_nodes, 0, _allocated);
      }
      _allocated = 0;
      _head = None;
      _tail = None;
      Volatile.Write(ref _count, 0);
    }
  }

  private int AllocateSlot() {
    if (_allocated == _nodes.Length) {
      int nextLength = (int)Math.Min((long)_nodes.Length * 2, _capacity);
      Array.Resize(ref _nodes, nextLength);
    }
    return _allocated++;
  }

  private void MoveToFront(int index) {
    if (index == _head) {
      return;
    }
    Detach(index);
    AttachFront(index);
  }

  private void Detach(int index) {
    int prev = _nodes[index].Prev;
    int next = _nodes[index].Next;
    if (prev != None) {
      _nodes[prev].Next = next;
    } else {
      _head = next;
    }
    if (next != None) {
      _nodes[next].Prev = prev;
    } else {
      _tail = prev;
    }
    _nodes[index].Prev = None;
    _nodes[index].Next = None;
  }

  private void AttachFront(int index) {
    _nodes[index].Prev = None;
    _nodes[index].Next = _head;
    if (_head != None) {
      _nodes[_head].Prev = index;
    } else {
      _tail = index;
    }
    _head = index;
  }
}
