using System.Runtime.CompilerServices;

namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Tracks thread-safe parallel tick execution state, thread-local RNG
/// buffers, and lock-free telemetry counters for OPT-TPS-12.
/// </summary>
public static class ParallelTickContext {
  private static int _inParallelPhase;
  private static long _currentBatchId;
  private static int _batchWorkerCount;
  private static int _lastWorkerCount;
  private static int _lastBatchPawnCount;
  private static long _totalBatches;
  private static long _totalPawnsProcessed;
  private static long _totalDeferredActions;
  private static long _totalErrors;

  [ThreadStatic]
  private static int _workerDepth;

  [ThreadStatic]
  private static long _seenBatchId;

  [ThreadStatic]
  private static int _workerSeed;

  [ThreadStatic]
  private static int _workerIterations;

  [ThreadStatic]
  private static Stack<ulong>? _workerStateStack;

  [ThreadStatic]
  private static List<int>? _workerTmpRange;

  /// <summary>
  /// Gets whether a parallel pawn tick phase is currently executing.
  /// </summary>
  public static bool InParallelPhase {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    get => Volatile.Read(ref _inParallelPhase) != 0;
  }

  /// <summary>
  /// Gets whether the calling thread is actively executing a parallel pawn
  /// tick item and should use isolated RNG and deferred main-thread APIs.
  /// </summary>
  public static bool IsWorkerThread {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    get => _workerDepth > 0;
  }

  /// <summary>Gets or sets this worker thread's RNG seed.</summary>
  public static int WorkerSeed {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    get => _workerSeed;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    set => _workerSeed = value;
  }

  /// <summary>Gets or sets this worker thread's RNG iteration count.</summary>
  public static int WorkerIterations {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    get => _workerIterations;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    set => _workerIterations = value;
  }

  /// <summary>
  /// Atomically advances this worker thread's RNG iteration counter and
  /// returns the iteration index to hash alongside <paramref name="seed"/>.
  /// </summary>
  /// <param name="seed">Receives this worker thread's active RNG seed.</param>
  /// <returns>Previous iteration counter prior to increment.</returns>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static int NextWorkerIteration(out int seed) {
    seed = _workerSeed;
    int iter = _workerIterations;
    _workerIterations = iter + 1;
    return iter;
  }

  /// <summary>
  /// Gets this worker thread's RNG state stack, allocating lazily once per
  /// thread.
  /// </summary>
  public static Stack<ulong> WorkerStateStack =>
    _workerStateStack ??= new Stack<ulong>(8);

  /// <summary>
  /// Gets this worker thread's scratch list for
  /// <c>Rand.TryRangeInclusiveWhere</c>, allocating lazily once per thread.
  /// </summary>
  public static List<int> WorkerTmpRange =>
    _workerTmpRange ??= new List<int>(64);

  /// <summary>Gets the thread-local RNG state packed into 64 bits.</summary>
  public static ulong WorkerStateCompressed {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    get => (uint)_workerSeed | ((ulong)(uint)_workerIterations << 32);
  }

  /// <summary>Restores the thread-local RNG state from 64 bits.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static void SetWorkerStateCompressed(ulong state) {
    _workerSeed = (int)(state & 0xFFFFFFFFUL);
    _workerIterations = (int)((state >> 32) & 0xFFFFFFFFUL);
  }

  /// <summary>Gets the pawn count in the most recent parallel batch.</summary>
  public static int LastBatchPawnCount =>
    Volatile.Read(ref _lastBatchPawnCount);

  /// <summary>
  /// Gets the distinct thread count that executed the most recent parallel
  /// batch.
  /// </summary>
  public static int LastWorkerCount => Volatile.Read(ref _lastWorkerCount);

  /// <summary>Gets the total number of parallel batches executed.</summary>
  public static long TotalBatches => Interlocked.Read(ref _totalBatches);

  /// <summary>Gets the total number of pawns ticked in parallel.</summary>
  public static long TotalPawnsProcessed =>
    Interlocked.Read(ref _totalPawnsProcessed);

  /// <summary>Gets the total number of deferred actions drained.</summary>
  public static long TotalDeferredActions =>
    Interlocked.Read(ref _totalDeferredActions);

  /// <summary>Gets the total number of exceptions caught on workers.</summary>
  public static long TotalErrors => Interlocked.Read(ref _totalErrors);

  /// <summary>
  /// Marks the start of a parallel barrier phase and returns its batch ID.
  /// </summary>
  /// <returns>
  /// Batch ID when this caller acquired the phase, or <c>0</c> if a phase
  /// is already active.
  /// </returns>
  public static long TryEnterParallelPhase() {
    if (Interlocked.CompareExchange(ref _inParallelPhase, 1, 0) != 0) {
      return 0;
    }
    Volatile.Write(ref _batchWorkerCount, 0);
    return Interlocked.Increment(ref _currentBatchId);
  }

  /// <summary>
  /// Marks the end of a parallel barrier phase and publishes its telemetry.
  /// </summary>
  /// <param name="pawnCount">Number of pawns processed in the batch.</param>
  public static void ExitParallelPhase(int pawnCount) {
    int workers = Volatile.Read(ref _batchWorkerCount);
    Volatile.Write(ref _lastWorkerCount, workers);
    Volatile.Write(ref _lastBatchPawnCount, pawnCount);
    Interlocked.Increment(ref _totalBatches);
    Interlocked.Add(ref _totalPawnsProcessed, pawnCount);
    Volatile.Write(ref _inParallelPhase, 0);
  }

  /// <summary>
  /// Enters worker mode on the calling thread with a deterministic per-entity
  /// RNG seed derived from <paramref name="tick"/> and
  /// <paramref name="entityId"/>.
  /// </summary>
  /// <param name="batchId">Active batch identifier.</param>
  /// <param name="tick">Current simulation tick.</param>
  /// <param name="entityId">Stable entity identifier.</param>
  public static void EnterWorker(long batchId, int tick, int entityId) {
    if (_workerDepth == 0) {
      if (_seenBatchId != batchId) {
        _seenBatchId = batchId;
        Interlocked.Increment(ref _batchWorkerCount);
      }
      _workerSeed = WorkerSeedProvider.DeriveSeed(tick, entityId);
      _workerIterations = 0;
      _workerStateStack?.Clear();
    }
    _workerDepth++;
  }

  /// <summary>Leaves worker mode on the calling thread.</summary>
  public static void ExitWorker() {
    if (_workerDepth > 0) {
      _workerDepth--;
      if (_workerDepth == 0) {
        _workerStateStack?.Clear();
        _workerTmpRange?.Clear();
      }
    }
  }

  /// <summary>Records drained deferred main-thread actions.</summary>
  /// <param name="count">Number of drained actions.</param>
  public static void RecordDeferredDrained(int count) {
    if (count > 0) {
      Interlocked.Add(ref _totalDeferredActions, count);
    }
  }

  /// <summary>
  /// Records an exception captured during parallel execution.
  /// </summary>
  public static void RecordError() {
    Interlocked.Increment(ref _totalErrors);
  }

  /// <summary>
  /// Resets all diagnostic counters and clears active flags.
  /// </summary>
  public static void ResetStats() {
    Volatile.Write(ref _lastWorkerCount, 0);
    Volatile.Write(ref _lastBatchPawnCount, 0);
    Interlocked.Exchange(ref _totalBatches, 0);
    Interlocked.Exchange(ref _totalPawnsProcessed, 0);
    Interlocked.Exchange(ref _totalDeferredActions, 0);
    Interlocked.Exchange(ref _totalErrors, 0);
  }
}
