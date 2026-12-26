namespace PerformanceEnhancer.Core.Pools;

/// <summary>
/// Provides small, thread-local rotating array slots for fixed-lifetime
/// rebuild buffers (such as section shadow arrays) with zero contention.
/// </summary>
public static class ThreadStaticArraySlots {
  private const int SlotCount = 4;
  private const int MaxPooledLength = 1024;

  [ThreadStatic]
  private static bool[][]? _boolSlots;

  [ThreadStatic]
  private static int _boolCursor;

  /// <summary>
  /// Returns a zero-cleared <c>bool[]</c> of exact
  /// <paramref name="length"/> from the current thread's rotating pool.
  /// Lengths outside <c>0..1024</c> allocate directly.
  /// </summary>
  /// <param name="length">Required array length.</param>
  /// <returns>Zeroed boolean array of exact length.</returns>
  public static bool[] RentClearedBoolArray(int length) {
    if (length == 0) {
      return Array.Empty<bool>();
    }
    if ((uint)length > MaxPooledLength) {
      return new bool[length];
    }
    bool[][] slots = _boolSlots ??= new bool[SlotCount][];
    int slot = _boolCursor & (SlotCount - 1);
    _boolCursor = slot + 1;

    bool[]? buf = slots[slot];
    if (buf == null || buf.Length != length) {
      buf = new bool[length];
      slots[slot] = buf;
    } else {
      Array.Clear(buf, 0, length);
    }
    return buf;
  }

  /// <summary>
  /// Drops retained thread-local arrays on the calling thread.
  /// </summary>
  public static void ResetCurrentThread() {
    _boolSlots = null;
    _boolCursor = 0;
  }
}
