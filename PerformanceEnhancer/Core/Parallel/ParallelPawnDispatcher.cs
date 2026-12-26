namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Executes independent simulation items across multiple worker threads using
/// a fork-join barrier, per-item isolated RNG seeds, and main-thread
/// deferred action draining.
/// </summary>
public static class ParallelPawnDispatcher {
  private static ParallelOptions? _cachedOptions;

  /// <summary>
  /// Minimum item count required before dispatching work onto the thread pool
  /// so small colonies avoid scheduling overhead.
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
    Action<Exception>? onError = null) {
    ArgumentNullException.ThrowIfNull(items);
    ArgumentNullException.ThrowIfNull(idSelector);
    ArgumentNullException.ThrowIfNull(action);
    ArgumentNullException.ThrowIfNull(commitQueue);

    int count = items.Count;
    if (count == 0) {
      return false;
    }

    if (maxDegreeOfParallelism <= 1 || count < MinItemsForParallel) {
      RunSequential(items, action, onError);
      return false;
    }

    long batchId = ParallelTickContext.TryEnterParallelPhase();
    if (batchId == 0) {
      // Nested call while a parallel phase is already active: stay inline.
      RunSequential(items, action, onError);
      return false;
    }

    try {
      ParallelOptions options = GetOrCreateOptions(maxDegreeOfParallelism);
      System.Threading.Tasks.Parallel.For(0, count, options, i => {
        T item = items[i];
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
      });
    } finally {
      ParallelTickContext.ExitParallelPhase(count);
    }

    int drained = commitQueue.DrainAll(onError);
    ParallelTickContext.RecordDeferredDrained(drained);
    return true;
  }

  private static ParallelOptions GetOrCreateOptions(
    int maxDegreeOfParallelism) {
    ParallelOptions? cached = Volatile.Read(ref _cachedOptions);
    if (cached != null &&
        cached.MaxDegreeOfParallelism == maxDegreeOfParallelism) {
      return cached;
    }
    var created = new ParallelOptions {
      MaxDegreeOfParallelism = maxDegreeOfParallelism
    };
    Volatile.Write(ref _cachedOptions, created);
    return created;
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
}
