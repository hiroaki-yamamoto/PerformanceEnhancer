namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Coordinates task-parallel pathfinding requests for a single map
/// <c>PathFinder</c> instance while keeping each A* execution strictly
/// isolated on its own pooled scratch state.
/// </summary>
/// <remarks>
/// Lock hierarchy (matches <c>ParallelHazardGuards</c> 3-level DAG):
/// <list type="bullet">
///   <item>
///     <description>
///       Level 2: <see cref="DataLock"/> (reader-writer; multiple A* search
///       requests hold read locks simultaneously while map-data gather and
///       grid rebuild/disposal hold the write lock).
///     </description>
///   </item>
///   <item>
///     <description>
///       Level 3 (pure leaf locks, never acquire any other lock):
///       <see cref="QueueLock"/>, <see cref="PoolLock"/>, and
///       <see cref="DeltaLock"/>.
///     </description>
///   </item>
/// </list>
/// </remarks>
/// <typeparam name="TBatch">Per-search A* scratch batch type.</typeparam>
/// <typeparam name="TState">Per-request unique state buffer type.</typeparam>
/// <typeparam name="TOutput">Per-request output buffer type.</typeparam>
public sealed class PathFinderTaskCoordinator<TBatch, TState, TOutput>
  : IDisposable
  where TBatch : class
  where TState : class
  where TOutput : class {
  /// <summary>
  /// Rented per-request scratch resources returned to the coordinator when
  /// disposed.
  /// </summary>
  public readonly struct SearchLease : IDisposable {
    private readonly PathFinderTaskCoordinator<TBatch, TState, TOutput> _owner;

    /// <summary>Gets the exclusive A* scratch batch.</summary>
    public TBatch Batch { get; }

    /// <summary>Gets the exclusive per-request unique state buffer.</summary>
    public TState State { get; }

    /// <summary>Gets the exclusive per-request output buffer.</summary>
    public TOutput Output { get; }

    internal SearchLease(
      PathFinderTaskCoordinator<TBatch, TState, TOutput> owner,
      TBatch batch,
      TState state,
      TOutput output) {
      _owner = owner;
      Batch = batch;
      State = state;
      Output = output;
    }

    /// <summary>Returns all leased buffers back to the pool.</summary>
    public void Dispose() {
      _owner?.Return(Batch, State, Output);
    }
  }

  /// <summary>
  /// Level 2 reader-writer lock guarding shared map pathfinding data and
  /// cached cost grids against concurrent A* reads and grid refreshes.
  /// </summary>
  public readonly ReaderWriterLockSlim DataLock =
    new(LockRecursionPolicy.SupportsRecursion);

  /// <summary>
  /// Level 3 pure leaf lock guarding <c>PathFinder.workQueue</c>.
  /// </summary>
  public readonly Lock QueueLock = new();

  /// <summary>
  /// Level 3 pure leaf lock guarding pooled scratch buffers.
  /// </summary>
  public readonly Lock PoolLock = new();

  /// <summary>
  /// Level 3 pure leaf lock guarding incremental map cell delta lists.
  /// </summary>
  public readonly Lock DeltaLock = new();

  private readonly Stack<TBatch> _batches = new();
  private readonly Stack<TState> _states = new();
  private readonly Stack<TOutput> _outputs = new();
  private bool _disposed;

  private int _activeSearches;
  private int _peakConcurrentSearches;
  private long _totalSearches;
  private long _totalReadFastPathHits;
  private long _totalPrepRefreshes;
  private long _totalPoolAllocations;

  /// <summary>
  /// Gets the number of path searches executing right now.
  /// </summary>
  public int ActiveSearches => Volatile.Read(ref _activeSearches);

  /// <summary>
  /// Gets the maximum number of overlapping path searches observed.
  /// </summary>
  public int PeakConcurrentSearches =>
    Volatile.Read(ref _peakConcurrentSearches);

  /// <summary>Gets the total number of coordinated searches run.</summary>
  public long TotalSearches => Interlocked.Read(ref _totalSearches);

  /// <summary>
  /// Gets the total number of searches served by the read-lock fast path
  /// without needing a write-lock refresh.
  /// </summary>
  public long TotalReadFastPathHits =>
    Interlocked.Read(ref _totalReadFastPathHits);

  /// <summary>
  /// Gets the total number of write-lock snapshot refreshes performed.
  /// </summary>
  public long TotalPrepRefreshes =>
    Interlocked.Read(ref _totalPrepRefreshes);

  /// <summary>
  /// Gets the total number of native scratch buffer sets newly allocated.
  /// </summary>
  public long TotalPoolAllocations =>
    Interlocked.Read(ref _totalPoolAllocations);

  /// <summary>
  /// Acquires an exclusive set of scratch buffers for one path search,
  /// allocating missing entries outside <see cref="PoolLock"/>.
  /// </summary>
  /// <param name="batchFactory">Factory for a new scratch batch.</param>
  /// <param name="stateFactory">Factory for a new unique state buffer.</param>
  /// <param name="outputFactory">Factory for a new output buffer.</param>
  /// <returns>Disposable lease holding the rented buffers.</returns>
  public SearchLease Rent(
    Func<TBatch> batchFactory,
    Func<TState> stateFactory,
    Func<TOutput> outputFactory) {
    ArgumentNullException.ThrowIfNull(batchFactory);
    ArgumentNullException.ThrowIfNull(stateFactory);
    ArgumentNullException.ThrowIfNull(outputFactory);

    TBatch? batch = null;
    TState? state = null;
    TOutput? output = null;

    PoolLock.Enter();
    try {
      if (_batches.Count > 0) {
        batch = _batches.Pop();
      }
      if (_states.Count > 0) {
        state = _states.Pop();
      }
      if (_outputs.Count > 0) {
        output = _outputs.Pop();
      }
    } finally {
      PoolLock.Exit();
    }

    if (batch == null) {
      batch = batchFactory();
      Interlocked.Increment(ref _totalPoolAllocations);
    }
    if (state == null) {
      state = stateFactory();
    }
    if (output == null) {
      output = outputFactory();
    }

    return new SearchLease(this, batch, state, output);
  }

  /// <summary>
  /// Returns a set of scratch buffers to the pool, or disposes them
  /// immediately if the coordinator has already been disposed.
  /// </summary>
  /// <param name="batch">Scratch batch to return.</param>
  /// <param name="state">Unique state buffer to return.</param>
  /// <param name="output">Output buffer to return.</param>
  public void Return(TBatch batch, TState state, TOutput output) {
    bool disposeNow;
    PoolLock.Enter();
    try {
      disposeNow = _disposed;
      if (!disposeNow) {
        _batches.Push(batch);
        _states.Push(state);
        _outputs.Push(output);
      }
    } finally {
      PoolLock.Exit();
    }

    if (disposeNow) {
      (batch as IDisposable)?.Dispose();
      (state as IDisposable)?.Dispose();
      (output as IDisposable)?.Dispose();
    }
  }

  /// <summary>
  /// Marks the start of a task-parallel A* search and updates peak
  /// concurrency telemetry without locking.
  /// </summary>
  public void RecordSearchStart() {
    Interlocked.Increment(ref _totalSearches);
    int active = Interlocked.Increment(ref _activeSearches);
    while (true) {
      int peak = Volatile.Read(ref _peakConcurrentSearches);
      if (active <= peak) {
        break;
      }
      if (Interlocked.CompareExchange(
          ref _peakConcurrentSearches, active, peak) == peak) {
        break;
      }
    }
  }

  /// <summary>Marks the end of a task-parallel A* search.</summary>
  public void RecordSearchEnd() {
    Interlocked.Decrement(ref _activeSearches);
  }

  /// <summary>Records a read-lock fast-path hit.</summary>
  public void RecordReadFastPathHit() {
    Interlocked.Increment(ref _totalReadFastPathHits);
  }

  /// <summary>Records a write-lock snapshot refresh.</summary>
  public void RecordPrepRefresh() {
    Interlocked.Increment(ref _totalPrepRefreshes);
  }

  /// <summary>Resets all diagnostic telemetry counters.</summary>
  public void ResetStats() {
    Volatile.Write(ref _activeSearches, 0);
    Volatile.Write(ref _peakConcurrentSearches, 0);
    Interlocked.Exchange(ref _totalSearches, 0);
    Interlocked.Exchange(ref _totalReadFastPathHits, 0);
    Interlocked.Exchange(ref _totalPrepRefreshes, 0);
    Interlocked.Exchange(ref _totalPoolAllocations, 0);
  }

  /// <summary>
  /// Drains and disposes all pooled native buffers using the provided
  /// callbacks (useful when pooled types are boxed value types that do not
  /// dispatch <see cref="IDisposable"/> directly).
  /// </summary>
  /// <param name="disposeBatch">Optional disposer for batches.</param>
  /// <param name="disposeState">Optional disposer for unique states.</param>
  /// <param name="disposeOutput">Optional disposer for outputs.</param>
  public void DrainAndDispose(
    Action<TBatch>? disposeBatch = null,
    Action<TState>? disposeState = null,
    Action<TOutput>? disposeOutput = null) {
    List<TBatch>? batches = null;
    List<TState>? states = null;
    List<TOutput>? outputs = null;

    PoolLock.Enter();
    try {
      _disposed = true;
      if (_batches.Count > 0) {
        batches = new List<TBatch>(_batches);
        _batches.Clear();
      }
      if (_states.Count > 0) {
        states = new List<TState>(_states);
        _states.Clear();
      }
      if (_outputs.Count > 0) {
        outputs = new List<TOutput>(_outputs);
        _outputs.Clear();
      }
    } finally {
      PoolLock.Exit();
    }

    if (batches != null) {
      for (int i = 0; i < batches.Count; i++) {
        if (disposeBatch != null) {
          disposeBatch(batches[i]);
        } else {
          (batches[i] as IDisposable)?.Dispose();
        }
      }
    }
    if (states != null) {
      for (int i = 0; i < states.Count; i++) {
        if (disposeState != null) {
          disposeState(states[i]);
        } else {
          (states[i] as IDisposable)?.Dispose();
        }
      }
    }
    if (outputs != null) {
      for (int i = 0; i < outputs.Count; i++) {
        if (disposeOutput != null) {
          disposeOutput(outputs[i]);
        } else {
          (outputs[i] as IDisposable)?.Dispose();
        }
      }
    }
  }

  /// <summary>
  /// Disposes pooled buffers and releases the underlying reader-writer lock.
  /// </summary>
  public void Dispose() {
    DrainAndDispose();
    DataLock.Dispose();
  }
}
