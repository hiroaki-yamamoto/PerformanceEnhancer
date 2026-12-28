namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Executes independent simulation items across multiple worker threads using
/// a fork-join barrier, per-item isolated RNG seeds, and main-thread
/// deferred action draining.
/// </summary>
public static class ParallelPawnDispatcher {
  private static readonly ParallelWorkerPool WorkerPool = new();

  /// <summary>
  /// Minimum item count required before dispatching work onto the worker pool
  /// so tiny colonies avoid barrier overhead.
  /// </summary>
  public const int MinItemsForParallel = 4;

  /// <summary>
  /// Runs <paramref name="action"/> across <paramref name="items"/> using up
  /// to <paramref name="maxDegreeOfParallelism"/> threads when eligible,
  /// draining <paramref name="commitQueue"/> on the calling thread afterward.
  /// </summary>
  /// <typeparam name="T">Item type.</typeparam>
  /// <param name="items">Snapshot of items to execute.</param>
  /// <param name="tick">Current simulation tick for RNG seeding.</param>
  /// <param name="maxDegreeOfParallelism">Maximum worker threads.</param>
  /// <param name="idSelector">Stable integer ID selector per item.</param>
  /// <param name="action">Work delegate invoked for each item.</param>
  /// <param name="commitQueue">Deferred main-thread action queue.</param>
  /// <param name="onError">
  /// Optional error callback invoked on the calling thread. When <c>null</c>
  /// during parallel execution, worker exceptions are counted in
  /// <see cref="ParallelTickContext.TotalErrors"/> without aborting the batch.
  /// </param>
  /// <returns>
  /// <c>true</c> if items ran through the parallel barrier; <c>false</c> if
  /// they executed sequentially on the calling thread.
  /// </returns>
  public static bool Dispatch<T>(
    IReadOnlyList<T> items,
    int tick,
    int maxDegreeOfParallelism,
    Func<T, int> idSelector,
    Action<T> action,
    DeferredCommitQueue commitQueue,
    Action<Exception>? onError = null) =>
    Dispatch(
      items,
      tick,
      maxDegreeOfParallelism,
      idSelector,
      action,
      commitQueue,
      onError,
      MinItemsForParallel);

  /// <summary>
  /// Runs <paramref name="action"/> across <paramref name="items"/> using up
  /// to <paramref name="maxDegreeOfParallelism"/> threads when
  /// <paramref name="items"/> has at least
  /// <paramref name="minItemsForParallel"/> entries (e.g. <c>2</c> for
  /// multi-map batches), draining <paramref name="commitQueue"/> on the
  /// calling thread afterward.
  /// </summary>
  /// <typeparam name="T">Item type.</typeparam>
  /// <param name="items">Snapshot of items to execute.</param>
  /// <param name="tick">Current simulation tick for RNG seeding.</param>
  /// <param name="maxDegreeOfParallelism">Maximum worker threads.</param>
  /// <param name="idSelector">Stable integer ID selector per item.</param>
  /// <param name="action">Work delegate invoked for each item.</param>
  /// <param name="commitQueue">Deferred main-thread action queue.</param>
  /// <param name="onError">
  /// Optional error callback invoked on the calling thread. When <c>null</c>
  /// during parallel execution, worker exceptions are counted in
  /// <see cref="ParallelTickContext.TotalErrors"/> without aborting the batch.
  /// </param>
  /// <param name="minItemsForParallel">
  /// Minimum item count required to use the worker pool (clamped to &gt;= 2).
  /// </param>
  /// <returns>
  /// <c>true</c> if items ran through the parallel barrier; <c>false</c> if
  /// they executed sequentially on the calling thread.
  /// </returns>
  public static bool Dispatch<T>(
    IReadOnlyList<T> items,
    int tick,
    int maxDegreeOfParallelism,
    Func<T, int> idSelector,
    Action<T> action,
    DeferredCommitQueue commitQueue,
    Action<Exception>? onError,
    int minItemsForParallel) {
    ArgumentNullException.ThrowIfNull(items);
    ArgumentNullException.ThrowIfNull(idSelector);
    ArgumentNullException.ThrowIfNull(action);
    ArgumentNullException.ThrowIfNull(commitQueue);

    int count = items.Count;
    if (count == 0) {
      return false;
    }

    int threshold = Math.Max(2, minItemsForParallel);
    if (maxDegreeOfParallelism <= 1 || count < threshold) {
      RunSequential(items, action, onError);
      return false;
    }

    long batchId = ParallelTickContext.TryEnterParallelPhase();
    if (batchId == 0) {
      // Nested call while a parallel phase is already active: stay inline.
      RunSequential(items, action, onError);
      return false;
    }

    TypedBatch<T> batch = TypedBatch<T>.Shared;
    batch.Configure(
      items, count, batchId, tick, idSelector, action, commitQueue, onError);
    try {
      int participants = Math.Min(count, maxDegreeOfParallelism);
      WorkerPool.Execute(batch, participants);
    } finally {
      batch.Clear();
      ParallelTickContext.ExitParallelPhase(count);
    }

    int drained = commitQueue.DrainAll(onError);
    ParallelTickContext.RecordDeferredDrained(drained);
    return true;
  }

  /// <summary>
  /// Executes <paramref name="action"/> for each index in
  /// <c>[0, count)</c> across up to <paramref name="maxDegreeOfParallelism"/>
  /// threads with wait-free index claiming. Ideal for map-reduce phases that
  /// write disjoint output slots before a sequential main-thread reduce step.
  /// </summary>
  /// <param name="count">Total number of indices to process.</param>
  /// <param name="tick">Current simulation tick for RNG seeding.</param>
  /// <param name="maxDegreeOfParallelism">Maximum worker threads.</param>
  /// <param name="action">Work delegate invoked with each index.</param>
  /// <param name="commitQueue">Deferred main-thread action queue.</param>
  /// <param name="onError">Optional error callback on calling thread.</param>
  /// <param name="minItemsForParallel">
  /// Minimum item count required to use the worker pool (clamped to &gt;= 2).
  /// </param>
  /// <returns>
  /// <c>true</c> if indices ran through the parallel barrier; <c>false</c> if
  /// they executed sequentially on the calling thread.
  /// </returns>
  public static bool DispatchIndexed(
    int count,
    int tick,
    int maxDegreeOfParallelism,
    Action<int> action,
    DeferredCommitQueue commitQueue,
    Action<Exception>? onError = null,
    int minItemsForParallel = MinItemsForParallel) {
    ArgumentNullException.ThrowIfNull(action);
    ArgumentNullException.ThrowIfNull(commitQueue);

    if (count <= 0) {
      return false;
    }

    int threshold = Math.Max(2, minItemsForParallel);
    if (maxDegreeOfParallelism <= 1 || count < threshold) {
      for (int i = 0; i < count; i++) {
        try {
          action(i);
        } catch (Exception ex) {
          if (onError != null) {
            onError(ex);
          } else {
            throw;
          }
        }
      }
      return false;
    }

    long batchId = ParallelTickContext.TryEnterParallelPhase();
    if (batchId == 0) {
      for (int i = 0; i < count; i++) {
        try {
          action(i);
        } catch (Exception ex) {
          if (onError != null) {
            onError(ex);
          } else {
            throw;
          }
        }
      }
      return false;
    }

    IndexedBatch batch = IndexedBatch.Shared;
    batch.Configure(count, batchId, tick, action, commitQueue, onError);
    try {
      int participants = Math.Min(count, maxDegreeOfParallelism);
      WorkerPool.Execute(batch, participants);
    } finally {
      batch.Clear();
      ParallelTickContext.ExitParallelPhase(count);
    }

    int drained = commitQueue.DrainAll(onError);
    ParallelTickContext.RecordDeferredDrained(drained);
    return true;
  }

  private static void RunSequential<T>(
    IReadOnlyList<T> items,
    Action<T> action,
    Action<Exception>? onError) {
    int count = items.Count;
    for (int i = 0; i < count; i++) {
      try {
        action(items[i]);
      } catch (Exception ex) {
        if (onError != null) {
          onError(ex);
        } else {
          throw;
        }
      }
    }
  }

  /// <summary>
  /// Reusable zero-allocation work batch claiming items dynamically one at a
  /// time via <see cref="Interlocked.Increment(ref int)"/> so slow items
  /// never stall peer workers behind coarse range chunks.
  /// </summary>
  private sealed class TypedBatch<T> : ParallelWorkerPool.IWorkBatch {
    // Only one parallel batch executes at a time (guarded by
    // ParallelTickContext.TryEnterParallelPhase), so a single reusable
    // instance per T eliminates per-tick heap allocations completely.
    public static readonly TypedBatch<T> Shared = new();

    private IReadOnlyList<T>? _items;
    private int _count;
    private long _batchId;
    private int _tick;
    private Func<T, int>? _idSelector;
    private Action<T>? _action;
    private DeferredCommitQueue? _commitQueue;
    private Action<Exception>? _onError;
    private int _nextIndex;

    public void Configure(
      IReadOnlyList<T> items,
      int count,
      long batchId,
      int tick,
      Func<T, int> idSelector,
      Action<T> action,
      DeferredCommitQueue commitQueue,
      Action<Exception>? onError) {
      _items = items;
      _count = count;
      _batchId = batchId;
      _tick = tick;
      _idSelector = idSelector;
      _action = action;
      _commitQueue = commitQueue;
      _onError = onError;
      Volatile.Write(ref _nextIndex, -1);
    }

    public void Clear() {
      _items = null;
      _count = 0;
      _idSelector = null;
      _action = null;
      _commitQueue = null;
      _onError = null;
    }

    public void RunWorkerLoop() {
      IReadOnlyList<T>? items = _items;
      Func<T, int>? idSelector = _idSelector;
      Action<T>? action = _action;
      DeferredCommitQueue? commitQueue = _commitQueue;
      if (items == null ||
          idSelector == null ||
          action == null ||
          commitQueue == null) {
        return;
      }

      int count = _count;
      long batchId = _batchId;
      int tick = _tick;
      Action<Exception>? onError = _onError;

      while (true) {
        int index = Interlocked.Increment(ref _nextIndex);
        if (index >= count) {
          break;
        }

        T item = items[index];
        int entityId = idSelector(item);
        ParallelTickContext.EnterWorker(batchId, tick, entityId);
        try {
          action(item);
        } catch (Exception ex) {
          ParallelTickContext.RecordError();
          if (onError != null) {
            commitQueue.Enqueue(() => onError(ex));
          }
        } finally {
          ParallelTickContext.ExitWorker();
        }
      }
    }
  }

  /// <summary>
  /// Reusable zero-allocation work batch executing an indexed delegate across
  /// <c>[0, count)</c> with wait-free atomic index claiming.
  /// </summary>
  private sealed class IndexedBatch : ParallelWorkerPool.IWorkBatch {
    public static readonly IndexedBatch Shared = new();

    private int _count;
    private long _batchId;
    private int _tick;
    private Action<int>? _action;
    private DeferredCommitQueue? _commitQueue;
    private Action<Exception>? _onError;
    private int _nextIndex;

    public void Configure(
      int count,
      long batchId,
      int tick,
      Action<int> action,
      DeferredCommitQueue commitQueue,
      Action<Exception>? onError) {
      _count = count;
      _batchId = batchId;
      _tick = tick;
      _action = action;
      _commitQueue = commitQueue;
      _onError = onError;
      Volatile.Write(ref _nextIndex, -1);
    }

    public void Clear() {
      _count = 0;
      _action = null;
      _commitQueue = null;
      _onError = null;
    }

    public void RunWorkerLoop() {
      Action<int>? action = _action;
      DeferredCommitQueue? commitQueue = _commitQueue;
      if (action == null || commitQueue == null) {
        return;
      }

      int count = _count;
      long batchId = _batchId;
      int tick = _tick;
      Action<Exception>? onError = _onError;

      while (true) {
        int index = Interlocked.Increment(ref _nextIndex);
        if (index >= count) {
          break;
        }

        ParallelTickContext.EnterWorker(batchId, tick, index);
        try {
          action(index);
        } catch (Exception ex) {
          ParallelTickContext.RecordError();
          if (onError != null) {
            commitQueue.Enqueue(() => onError(ex));
          }
        } finally {
          ParallelTickContext.ExitWorker();
        }
      }
    }
  }
}
