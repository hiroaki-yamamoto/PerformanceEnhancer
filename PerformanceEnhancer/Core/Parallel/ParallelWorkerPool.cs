namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Dedicated low-latency background worker pool using simultaneous per-worker
/// wakeups and fine-grained atomic index claiming so short per-tick pawn
/// batches engage all configured CPU cores immediately without ThreadPool
/// hill-climbing lag, range-partition straggler stalls, or per-tick delegate
/// allocations.
/// </summary>
internal sealed class ParallelWorkerPool {
  private const int WorkerSpinIterations = 16;
  private const int JoinSpinIterations = 32;

  internal interface IWorkBatch {
    void RunWorkerLoop();
  }

  private sealed class WorkerSlot {
    public readonly AutoResetEvent WakeEvent = new(false);
    public readonly Thread Thread;
    public long TargetGeneration;
    public int Sleeping;

    public WorkerSlot(ParallelWorkerPool owner, int index) {
      Thread = new Thread(() => owner.WorkerMain(this)) {
        IsBackground = true,
        Name = $"PE-PawnWorker-{index}"
      };
      Thread.Start();
    }
  }

  private readonly Lock _growGate = new();
  private readonly object _doneGate = new();
  private WorkerSlot[] _workers = Array.Empty<WorkerSlot>();
  private IWorkBatch? _activeBatch;
  private long _generation;
  private int _remainingWorkers;
  private int _mainWaiting;

  /// <summary>
  /// Executes <paramref name="batch"/> across up to
  /// <paramref name="totalParticipants"/> threads (the calling thread plus
  /// background workers) and blocks until every participant completes.
  /// Callers must serialize concurrent <see cref="Execute"/> calls externally
  /// (e.g., via <see cref="ParallelTickContext.TryEnterParallelPhase"/>).
  /// </summary>
  /// <param name="batch">Work batch to execute.</param>
  /// <param name="totalParticipants">
  /// Total concurrent threads including the calling thread (must be &gt;= 2).
  /// </param>
  public void Execute(IWorkBatch batch, int totalParticipants) {
    ArgumentNullException.ThrowIfNull(batch);
    int workersToWake = Math.Max(1, totalParticipants - 1);
    WorkerSlot[] pool = EnsureWorkerCount(workersToWake);

    long nextGen = _generation + 1;
    _generation = nextGen;
    Volatile.Write(ref _activeBatch, batch);
    Volatile.Write(ref _remainingWorkers, workersToWake);

    // Wake the exact number of background workers needed for this batch.
    // Full barrier pairs with WorkerMain's Sleeping exchange so spinning
    // workers avoid kernel AutoResetEvent transitions without lost wakeups.
    for (int i = 0; i < workersToWake; i++) {
      WorkerSlot slot = pool[i];
      Interlocked.Exchange(ref slot.TargetGeneration, nextGen);
      if (Volatile.Read(ref slot.Sleeping) != 0) {
        slot.WakeEvent.Set();
      }
    }

    try {
      // Calling thread participates immediately as worker #0.
      batch.RunWorkerLoop();
    } finally {
      WaitForWorkers();
      Volatile.Write(ref _activeBatch, null);
    }
  }

  private WorkerSlot[] EnsureWorkerCount(int required) {
    WorkerSlot[] current = Volatile.Read(ref _workers);
    if (current.Length >= required) {
      return current;
    }

    lock (_growGate) {
      current = _workers;
      if (current.Length >= required) {
        return current;
      }
      var grown = new WorkerSlot[required];
      Array.Copy(current, grown, current.Length);
      for (int i = current.Length; i < required; i++) {
        grown[i] = new WorkerSlot(this, i + 1);
      }
      Volatile.Write(ref _workers, grown);
      return grown;
    }
  }

  private void WaitForWorkers() {
    if (Volatile.Read(ref _remainingWorkers) == 0) {
      return;
    }
    var spinner = new SpinWait();
    for (int i = 0; i < JoinSpinIterations; i++) {
      if (Volatile.Read(ref _remainingWorkers) == 0) {
        return;
      }
      spinner.SpinOnce(-1);
    }
    lock (_doneGate) {
      // Full barrier pairs with Interlocked.Decrement in WorkerMain so a
      // finishing worker cannot miss _mainWaiting == 1 while we observe
      // _remainingWorkers > 0.
      Interlocked.Exchange(ref _mainWaiting, 1);
      try {
        while (Volatile.Read(ref _remainingWorkers) > 0) {
          Monitor.Wait(_doneGate);
        }
      } finally {
        Volatile.Write(ref _mainWaiting, 0);
      }
    }
  }

  private void WorkerMain(WorkerSlot slot) {
    long seenGen = 0;
    while (true) {
      long target = Volatile.Read(ref slot.TargetGeneration);
      if (target == seenGen) {
        var spinner = new SpinWait();
        for (int i = 0; i < WorkerSpinIterations; i++) {
          target = Volatile.Read(ref slot.TargetGeneration);
          if (target != seenGen) {
            break;
          }
          spinner.SpinOnce(-1);
        }
        while ((target = Volatile.Read(ref slot.TargetGeneration)) ==
            seenGen) {
          Interlocked.Exchange(ref slot.Sleeping, 1);
          target = Volatile.Read(ref slot.TargetGeneration);
          if (target != seenGen) {
            Volatile.Write(ref slot.Sleeping, 0);
            break;
          }
          slot.WakeEvent.WaitOne();
          Volatile.Write(ref slot.Sleeping, 0);
        }
      }
      seenGen = target;

      try {
        Volatile.Read(ref _activeBatch)?.RunWorkerLoop();
      } finally {
        if (Interlocked.Decrement(ref _remainingWorkers) == 0 &&
            Volatile.Read(ref _mainWaiting) != 0) {
          lock (_doneGate) {
            Monitor.PulseAll(_doneGate);
          }
        }
      }
    }
  }
}
