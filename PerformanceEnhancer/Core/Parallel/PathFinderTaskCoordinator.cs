using System.Collections.Concurrent;

namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Coordinates task-parallel pathfinding requests for a single map
/// <c>PathFinder</c> instance while keeping each A* execution strictly
/// isolated on its own lock-free pooled scratch state.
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
///       <see cref="QueueLock"/> and <see cref="DeltaLock"/>.
///     </description>
///   </item>
/// </list>
/// Scratch buffer pooling uses a lock-free
/// <see cref="ConcurrentStack{T}"/>.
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
  /// Level 3 pure leaf lock guarding incremental map cell delta lists.
  /// </summary>
  public readonly Lock DeltaLock = new();

  private readonly ConcurrentStack<
    (TBatch Batch, TState State, TOutput Output)> _pool = new();
  private Action<TBatch>? _disposeBatch;
  private Action<TState>? _disposeState;
  private Action<TOutput>? _disposeOutput;
  private int _disposed;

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
  /// Acquires an exclusive set of scratch buffers for one path search
  /// lock-free, allocating a new set only when the pool is empty.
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
    ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    if (_pool.TryPop(out var entry)) {
      return new SearchLease(this, entry.Batch, entry.State, entry.Output);
    }

    TBatch batch = batchFactory();
    Interlocked.Increment(ref _totalPoolAllocations);
    TState state = stateFactory();
    TOutput output = outputFactory();
    return new SearchLease(this, batch, state, output);
  }

  /// <summary>
  /// Acquires an exclusive set of scratch buffers lock-free while passing
  /// <paramref name="arg"/> directly to cached static factories to avoid
  /// per-call closure allocations on hot paths.
  /// </summary>
  /// <typeparam name="TArg">Factory argument type.</typeparam>
  /// <param name="arg">
  /// Argument forwarded to each factory on pool miss.
  /// </param>
  /// <param name="batchFactory">Factory for a new scratch batch.</param>
  /// <param name="stateFactory">Factory for a new unique state buffer.</param>
  /// <param name="outputFactory">Factory for a new output buffer.</param>
  /// <returns>Disposable lease holding the rented buffers.</returns>
  public SearchLease Rent<TArg>(
    TArg arg,
    Func<TArg, TBatch> batchFactory,
    Func<TArg, TState> stateFactory,
    Func<TArg, TOutput> outputFactory) {
    ArgumentNullException.ThrowIfNull(batchFactory);
    ArgumentNullException.ThrowIfNull(stateFactory);
    ArgumentNullException.ThrowIfNull(outputFactory);
    ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    if (_pool.TryPop(out var entry)) {
      return new SearchLease(this, entry.Batch, entry.State, entry.Output);
    }

    TBatch batch = batchFactory(arg);
    Interlocked.Increment(ref _totalPoolAllocations);
    TState state = stateFactory(arg);
    TOutput output = outputFactory(arg);
    return new SearchLease(this, batch, state, output);
  }

  /// <summary>
  /// Returns a set of scratch buffers to the lock-free pool, or disposes
  /// them immediately using any registered custom disposers if the
  /// coordinator has already been disposed.
  /// </summary>
  /// <param name="batch">Scratch batch to return.</param>
  /// <param name="state">Unique state buffer to return.</param>
  /// <param name="output">Output buffer to return.</param>
  public void Return(TBatch batch, TState state, TOutput output) {
    if (Volatile.Read(ref _disposed) != 0) {
      DisposeTuple(batch, state, output);
      return;
    }

    _pool.Push((batch, state, output));
    // Dekker barrier paired with Interlocked.Exchange(_disposed, 1) in
    // DrainAndDispose ensures late returns never leak in the pool.
    Interlocked.MemoryBarrier();
    if (Volatile.Read(ref _disposed) != 0) {
      DrainPool();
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
  /// dispatch <see cref="IDisposable"/> directly). Disposers are retained so
  /// any late <see cref="Return"/> also frees native buffers cleanly.
  /// </summary>
  /// <param name="disposeBatch">Optional disposer for batches.</param>
  /// <param name="disposeState">Optional disposer for unique states.</param>
  /// <param name="disposeOutput">Optional disposer for outputs.</param>
  public void DrainAndDispose(
    Action<TBatch>? disposeBatch = null,
    Action<TState>? disposeState = null,
    Action<TOutput>? disposeOutput = null) {
    if (disposeBatch != null) {
      Volatile.Write(ref _disposeBatch, disposeBatch);
    }
    if (disposeState != null) {
      Volatile.Write(ref _disposeState, disposeState);
    }
    if (disposeOutput != null) {
      Volatile.Write(ref _disposeOutput, disposeOutput);
    }
    Interlocked.Exchange(ref _disposed, 1);
    DrainPool();
  }

  /// <summary>
  /// Disposes pooled buffers and releases the underlying reader-writer lock.
  /// </summary>
  public void Dispose() {
    DrainAndDispose();
    DataLock.Dispose();
  }

  private void DrainPool() {
    while (_pool.TryPop(out var entry)) {
      DisposeTuple(entry.Batch, entry.State, entry.Output);
    }
  }

  private void DisposeTuple(TBatch batch, TState state, TOutput output) {
    Action<TBatch>? db = Volatile.Read(ref _disposeBatch);
    if (db != null) {
      db(batch);
    } else {
      (batch as IDisposable)?.Dispose();
    }

    Action<TState>? ds = Volatile.Read(ref _disposeState);
    if (ds != null) {
      ds(state);
    } else {
      (state as IDisposable)?.Dispose();
    }

    Action<TOutput>? dout = Volatile.Read(ref _disposeOutput);
    if (dout != null) {
      dout(output);
    } else {
      (output as IDisposable)?.Dispose();
    }
  }
}
