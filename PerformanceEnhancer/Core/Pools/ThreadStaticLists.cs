using System;
using System.Collections.Generic;

namespace PerformanceEnhancer.Core.Pools;

/// <summary>
/// Provides thread-local reusable <see cref="List{T}"/> buffers to avoid
/// heap allocations on hot paths without risking cross-thread races.
/// </summary>
/// <typeparam name="T">Element type stored in the scratch list.</typeparam>
public static class ThreadStaticLists<T> {
  private const int MaxRetainedCapacity = 4096;

  [ThreadStatic]
  private static Stack<List<T>>? _pool;

  /// <summary>
  /// Rents an empty <see cref="List{T}"/> owned by the current thread.
  /// Callers must pair every rent with <see cref="Return"/> in a finally
  /// block to prevent leaks and avoid retaining stale references.
  /// </summary>
  /// <returns>An empty list safe for single-thread temporary use.</returns>
  public static List<T> Rent() {
    Stack<List<T>>? pool = _pool;
    if (pool != null && pool.Count > 0) {
      return pool.Pop();
    }
    return new List<T>();
  }

  /// <summary>
  /// Clears and returns a previously rented list to the current thread's
  /// pool. Lists exceeding the retention cap are dropped for GC.
  /// </summary>
  /// <param name="list">List to clear and recycle.</param>
  public static void Return(List<T> list) {
    if (list == null) {
      return;
    }
    list.Clear();
    if (list.Capacity > MaxRetainedCapacity) {
      return;
    }
    Stack<List<T>> pool = _pool ??= new Stack<List<T>>(4);
    if (pool.Count < 8) {
      pool.Push(list);
    }
  }
}
