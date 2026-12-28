using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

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
  /// Maximum number of items a worker may claim in a single atomic
  /// operation during adaptive chunking.
  /// </summary>
  public const int MaxChunkSize = 8;

  /// <summary>
  /// Computes an adaptive chunk size in <c>[1, MaxChunkSize]</c> from the
  /// estimated remaining items and active participant count so large
  /// lightweight batches amortize atomic contention while small and tail
  /// batches retain single-item work stealing.
  /// </summary>
  /// <param name="remaining">Estimated remaining item count.</param>
  /// <param name="participants">
  /// Active participants including the calling thread.
  /// </param>
  /// <returns>Chunk size clamped to <c>[1, MaxChunkSize]</c>.</returns>
  internal static int ComputeChunkSize(int remaining, int participants) {
    if (remaining <= 0 || participants <= 1) {
      return 1;
    }
    // Keep small batches and tails on single-item claiming so a blocked
    // straggler never traps sibling items inside the same chunk.
    long p = participants;
    long singleItemThreshold = Math.Max(32L, p * 8L);
    if (remaining <= singleItemThreshold) {
      return 1;
    }
    long chunk = remaining / (p * 4L);
    if (chunk <= 1) {
      return 1;
    }
    return chunk < MaxChunkSize ? (int)chunk : MaxChunkSize;
  }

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

    int participants = Math.Min(count, maxDegreeOfParallelism);
    TypedBatch<T> batch = TypedBatch<T>.Shared;
    batch.Configure(
      items,
      count,
      batchId,
      tick,
      participants,
      idSelector,
      action,
      commitQueue,
      onError);
    try {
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

    int participants = Math.Min(count, maxDegreeOfParallelism);
    IndexedBatch batch = IndexedBatch.Shared;
    batch.Configure(
      count, batchId, tick, participants, action, commitQueue, onError);
    try {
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
  /// Cache-line-isolated wait-free index counter that claims adaptive chunks
  /// via a single atomic <see cref="Interlocked.Add(ref long, long)"/>
  /// without false sharing against read-only batch configuration fields.
  /// </summary>
  [StructLayout(LayoutKind.Explicit, Size = 128)]
  private struct ChunkIndexCounter {
    [FieldOffset(64)]
    private long _value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Reset() => Volatile.Write(ref _value, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryClaimRange(
      int count,
      int participants,
      out int start,
      out int endExclusive) {
      long current = Volatile.Read(ref _value);
      if (current >= count) {
        start = 0;
        endExclusive = 0;
        return false;
      }
      int remaining = (int)(count - current);
      int chunk = ComputeChunkSize(remaining, participants);
      long end = Interlocked.Add(ref _value, chunk);
      long begin = end - chunk;
      if (begin >= count) {
        start = 0;
        endExclusive = 0;
        return false;
      }
      start = (int)begin;
      endExclusive = end > count ? count : (int)end;
      return true;
    }
  }

  /// <summary>
  /// Reusable zero-allocation work batch claiming adaptive chunks of items
  /// via wait-free <see cref="ChunkIndexCounter"/> so large lightweight
  /// batches avoid cache-line bouncing while tails keep fine-grained work
  /// stealing.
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
    private int _participants;
    private Func<T, int>? _idSelector;
    private Action<T>? _action;
    private DeferredCommitQueue? _commitQueue;
    private Action<Exception>? _onError;
    private ChunkIndexCounter _nextIndex;

    public void Configure(
      IReadOnlyList<T> items,
      int count,
      long batchId,
      int tick,
      int participants,
      Func<T, int> idSelector,
      Action<T> action,
      DeferredCommitQueue commitQueue,
      Action<Exception>? onError) {
      _items = items;
      _count = count;
      _batchId = batchId;
      _tick = tick;
      _participants = participants;
      _idSelector = idSelector;
      _action = action;
      _commitQueue = commitQueue;
      _onError = onError;
      _nextIndex.Reset();
    }

    public void Clear() {
      _items = null;
      _count = 0;
      _participants = 0;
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
      int participants = _participants;
      Action<Exception>? onError = _onError;

      while (_nextIndex.TryClaimRange(
          count, participants, out int start, out int endExclusive)) {
        for (int index = start; index < endExclusive; index++) {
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
  }

  /// <summary>
  /// Reusable zero-allocation work batch executing an indexed delegate across
  /// <c>[0, count)</c> with wait-free adaptive chunk claiming.
  /// </summary>
  private sealed class IndexedBatch : ParallelWorkerPool.IWorkBatch {
    public static readonly IndexedBatch Shared = new();

    private int _count;
    private long _batchId;
    private int _tick;
    private int _participants;
    private Action<int>? _action;
    private DeferredCommitQueue? _commitQueue;
    private Action<Exception>? _onError;
    private ChunkIndexCounter _nextIndex;

    public void Configure(
      int count,
      long batchId,
      int tick,
      int participants,
      Action<int> action,
      DeferredCommitQueue commitQueue,
      Action<Exception>? onError) {
      _count = count;
      _batchId = batchId;
      _tick = tick;
      _participants = participants;
      _action = action;
      _commitQueue = commitQueue;
      _onError = onError;
      _nextIndex.Reset();
    }

    public void Clear() {
      _count = 0;
      _participants = 0;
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
      int participants = _participants;
      Action<Exception>? onError = _onError;

      while (_nextIndex.TryClaimRange(
          count, participants, out int start, out int endExclusive)) {
        for (int index = start; index < endExclusive; index++) {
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
}
