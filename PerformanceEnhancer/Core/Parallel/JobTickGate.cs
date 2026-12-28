using System.Collections.Concurrent;

namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Lock-free per-<c>Pawn_JobTracker</c> execution gate that keeps
/// <c>JobDriver.DriverTick</c> and <c>JobDriver.DriverTickInterval</c>
/// parallel across pawns while deferring cross-pawn <c>EndCurrentJob</c>
/// requests until the active tick completes.
/// </summary>
public sealed class JobTickGate {
  private int _activeThreadId;
  private int _activeDepth;
  private int _mutatingThreadId;
  private int _mutatingDepth;
  private ConcurrentQueue<Action>? _pendingOps;

  /// <summary>
  /// Attempts to acquire tick ownership for <paramref name="threadId"/>.
  /// Returns <c>false</c> without blocking if another thread is already
  /// ticking or mutating this pawn's job tracker.
  /// </summary>
  /// <param name="threadId">Calling managed thread identifier.</param>
  /// <returns><c>true</c> if tick ownership was acquired.</returns>
  public bool TryEnterTick(int threadId) {
    int mutating = Volatile.Read(ref _mutatingThreadId);
    if (mutating != 0 && mutating != threadId) {
      return false;
    }

    if (Volatile.Read(ref _activeThreadId) == threadId) {
      _activeDepth++;
      return true;
    }

    if (Interlocked.CompareExchange(ref _activeThreadId, threadId, 0) != 0) {
      return false;
    }

    // Re-check mutation state after the full-fence CAS to prevent a race
    // with a concurrent EnterMutation on another thread.
    mutating = Volatile.Read(ref _mutatingThreadId);
    if (mutating != 0 && mutating != threadId) {
      Interlocked.Exchange(ref _activeThreadId, 0);
      return false;
    }

    _activeDepth = 1;
    return true;
  }

  /// <summary>
  /// Releases tick ownership acquired by <see cref="TryEnterTick"/> and
  /// drains any cross-pawn operations queued during the active tick.
  /// </summary>
  /// <param name="threadId">Calling managed thread identifier.</param>
  /// <param name="enqueueFallback">
  /// Optional fallback scheduler invoked if an operation arrived right as
  /// ownership was released and could not be re-claimed locally.
  /// </param>
  /// <param name="onError">
  /// Optional callback invoked when a drained operation throws.
  /// </param>
  public void ExitTick(
    int threadId,
    Action<Action>? enqueueFallback = null,
    Action<Exception>? onError = null) {
    if (Volatile.Read(ref _activeThreadId) != threadId || _activeDepth <= 0) {
      return;
    }
    if (_activeDepth > 1) {
      _activeDepth--;
      return;
    }

    while (true) {
      DrainPending(onError);
      _activeDepth = 0;
      // Full fence so a concurrent TryDeferIfTickingOnOtherThread either
      // observes 0 here or had its Enqueue become visible before IsEmpty.
      Interlocked.Exchange(ref _activeThreadId, 0);

      ConcurrentQueue<Action>? pending = Volatile.Read(ref _pendingOps);
      if (pending == null || pending.IsEmpty) {
        return;
      }

      if (Interlocked.CompareExchange(ref _activeThreadId, threadId, 0) != 0) {
        if (enqueueFallback != null) {
          enqueueFallback(() => DrainPending(onError));
        }
        return;
      }

      _activeDepth = 1;
    }
  }

  /// <summary>
  /// Defers <paramref name="operation"/> when another thread currently owns
  /// tick execution for this job tracker.
  /// </summary>
  /// <param name="threadId">Calling managed thread identifier.</param>
  /// <param name="operation">Operation to run once the tick ends.</param>
  /// <param name="enqueueFallback">
  /// Optional fallback scheduler invoked if the owning thread released tick
  /// ownership before noticing the queued operation.
  /// </param>
  /// <returns>
  /// <c>true</c> if <paramref name="operation"/> was deferred; <c>false</c>
  /// if the caller should execute it inline immediately.
  /// </returns>
  public bool TryDeferIfTickingOnOtherThread(
    int threadId,
    Action operation,
    Action<Action>? enqueueFallback = null) {
    int active = Volatile.Read(ref _activeThreadId);
    if (active == 0 || active == threadId) {
      return false;
    }

    ConcurrentQueue<Action> pending = EnsurePendingQueue();
    pending.Enqueue(operation);
    // Full barrier between Enqueue and re-reading _activeThreadId (Dekker
    // handoff) so no deferred operation can be orphaned.
    Interlocked.MemoryBarrier();
    if (Volatile.Read(ref _activeThreadId) == 0) {
      if (enqueueFallback != null) {
        enqueueFallback(() => DrainPending(null));
      } else {
        DrainPending(null);
      }
    }
    return true;
  }

  /// <summary>
  /// Marks the start of a serialized job-tracker mutation (caller must hold
  /// the global simulation lock).
  /// </summary>
  /// <param name="threadId">Calling managed thread identifier.</param>
  public void EnterMutation(int threadId) {
    if (_mutatingDepth == 0) {
      // Full barrier pairs with TryEnterTick's CAS + read on weak models.
      Interlocked.Exchange(ref _mutatingThreadId, threadId);
    }
    _mutatingDepth++;
  }

  /// <summary>
  /// Marks the end of a serialized job-tracker mutation (caller must hold
  /// the global simulation lock).
  /// </summary>
  public void ExitMutation() {
    if (_mutatingDepth <= 0) {
      return;
    }
    _mutatingDepth--;
    if (_mutatingDepth == 0) {
      Interlocked.Exchange(ref _mutatingThreadId, 0);
    }
  }

  /// <summary>
  /// Drains all currently queued cross-pawn operations in FIFO order.
  /// </summary>
  /// <param name="onError">Optional error handler for failed items.</param>
  public void DrainPending(Action<Exception>? onError = null) {
    ConcurrentQueue<Action>? pending = Volatile.Read(ref _pendingOps);
    if (pending == null) {
      return;
    }
    while (pending.TryDequeue(out Action? op)) {
      try {
        op();
      } catch (Exception ex) {
        if (onError != null) {
          onError(ex);
        } else {
          throw;
        }
      }
    }
  }

  private ConcurrentQueue<Action> EnsurePendingQueue() {
    ConcurrentQueue<Action>? queue = Volatile.Read(ref _pendingOps);
    if (queue != null) {
      return queue;
    }
    var created = new ConcurrentQueue<Action>();
    return Interlocked.CompareExchange(ref _pendingOps, created, null)
      ?? created;
  }
}
