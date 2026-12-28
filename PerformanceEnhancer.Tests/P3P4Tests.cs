using PerformanceEnhancer.Core.Caches;
using PerformanceEnhancer.Core.Parallel;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class P3P4Tests {
  [Fact]
  public void DeferredCommitQueueDrainsAllConcurrentActions() {
    var queue = new DeferredCommitQueue();
    int total = 0;

    Parallel.For(0, 8, worker => {
      for (int i = 0; i < 100; i++) {
        queue.Enqueue(() => total++);
      }
    });

    int drained = queue.DrainAll();
    Assert.Equal(800, drained);
    Assert.Equal(800, total);
    Assert.Equal(0, queue.Count);
  }

  [Fact]
  public void DeferredCommitQueueCapturesErrorsWhenHandlerProvided() {
    var queue = new DeferredCommitQueue();
    int errors = 0;
    queue.Enqueue(() => throw new InvalidOperationException("boom"));
    queue.Enqueue(() => { });

    int drained = queue.DrainAll(_ => errors++);
    Assert.Equal(2, drained);
    Assert.Equal(1, errors);
  }

  [Fact]
  public void WorkerSeedProviderIsDeterministicAndWellSeparated() {
    int s1 = WorkerSeedProvider.DeriveSeed(100, 1);
    int s2 = WorkerSeedProvider.DeriveSeed(100, 1);
    int s3 = WorkerSeedProvider.DeriveSeed(100, 2);
    int s4 = WorkerSeedProvider.DeriveSeed(101, 1);

    Assert.Equal(s1, s2);
    Assert.NotEqual(s1, s3);
    Assert.NotEqual(s1, s4);
  }

  [Fact]
  public void ParallelPawnDispatcherRunsAcrossItemsAndDrainsDeferred() {
    ParallelTickContext.ResetStats();
    var queue = new DeferredCommitQueue();
    int callerThread = Environment.CurrentManagedThreadId;
    int processed = 0;
    int deferredRanOnCaller = 0;
    int seenWorkerFlag = 0;
    int[] items = Enumerable.Range(1, 64).ToArray();

    bool usedParallel = ParallelPawnDispatcher.Dispatch(
      items,
      tick: 42,
      maxDegreeOfParallelism: Math.Max(2, Environment.ProcessorCount),
      idSelector: static x => x,
      action: x => {
        if (ParallelTickContext.IsWorkerThread) {
          Interlocked.Increment(ref seenWorkerFlag);
        }
        Thread.SpinWait(50_000);
        Interlocked.Increment(ref processed);
        queue.Enqueue(() => {
          Assert.False(ParallelTickContext.IsWorkerThread);
          Assert.Equal(callerThread, Environment.CurrentManagedThreadId);
          deferredRanOnCaller++;
        });
      },
      commitQueue: queue);

    Assert.True(usedParallel);
    Assert.False(ParallelTickContext.InParallelPhase);
    Assert.False(ParallelTickContext.IsWorkerThread);
    Assert.Equal(64, processed);
    Assert.Equal(64, seenWorkerFlag);
    Assert.Equal(64, deferredRanOnCaller);
    Assert.Equal(0, queue.Count);
    Assert.Equal(64, ParallelTickContext.LastBatchPawnCount);
    Assert.True(ParallelTickContext.LastWorkerCount >= 1);
    Assert.Equal(1, ParallelTickContext.TotalBatches);
    Assert.Equal(64, ParallelTickContext.TotalPawnsProcessed);
    Assert.Equal(64, ParallelTickContext.TotalDeferredActions);
    Assert.Equal(0, ParallelTickContext.TotalErrors);
  }

  [Fact]
  public void ParallelPawnDispatcherFallsBackToSequentialForSingleCore() {
    var queue = new DeferredCommitQueue();
    int processed = 0;
    int[] items = Enumerable.Range(1, 16).ToArray();

    bool usedParallel = ParallelPawnDispatcher.Dispatch(
      items,
      tick: 1,
      maxDegreeOfParallelism: 1,
      idSelector: static x => x,
      action: _ => processed++,
      commitQueue: queue);

    Assert.False(usedParallel);
    Assert.Equal(16, processed);
  }

  [Fact]
  public void ParallelPawnDispatcherCapturesWorkerExceptionsOnCaller() {
    ParallelTickContext.ResetStats();
    var queue = new DeferredCommitQueue();
    int callerThread = Environment.CurrentManagedThreadId;
    int errors = 0;
    int[] items = Enumerable.Range(1, 12).ToArray();

    bool usedParallel = ParallelPawnDispatcher.Dispatch(
      items,
      tick: 7,
      maxDegreeOfParallelism: 2,
      idSelector: static x => x,
      action: x => {
        if (x % 3 == 0) {
          throw new InvalidOperationException($"fail {x}");
        }
      },
      commitQueue: queue,
      onError: _ => {
        Assert.Equal(callerThread, Environment.CurrentManagedThreadId);
        errors++;
      });

    Assert.True(usedParallel);
    Assert.Equal(4, errors);
    Assert.Equal(4, ParallelTickContext.TotalErrors);
  }

  [Fact]
  public void ParallelTickContextIsolatesWorkerRngStatePerThread() {
    Assert.False(ParallelTickContext.IsWorkerThread);
    ParallelTickContext.EnterWorker(batchId: 99, tick: 10, entityId: 5);
    int seedA = ParallelTickContext.WorkerSeed;
    ParallelTickContext.WorkerIterations = 7;
    ulong savedA = ParallelTickContext.WorkerStateCompressed;

    var otherSeed = 0;
    var otherIter = -1;
    var t = new Thread(() => {
      ParallelTickContext.EnterWorker(batchId: 99, tick: 10, entityId: 6);
      otherSeed = ParallelTickContext.WorkerSeed;
      otherIter = ParallelTickContext.WorkerIterations;
      ParallelTickContext.WorkerStateStack.Push(1234UL);
      ParallelTickContext.ExitWorker();
    });
    t.Start();
    t.Join();

    Assert.Equal(seedA, ParallelTickContext.WorkerSeed);
    Assert.Equal(7, ParallelTickContext.WorkerIterations);
    Assert.Equal(savedA, ParallelTickContext.WorkerStateCompressed);
    Assert.NotEqual(seedA, otherSeed);
    Assert.Equal(0, otherIter);

    int iterBefore = ParallelTickContext.NextWorkerIteration(out int curSeed);
    Assert.Equal(7, iterBefore);
    Assert.Equal(seedA, curSeed);
    Assert.Equal(8, ParallelTickContext.WorkerIterations);

    ParallelTickContext.ExitWorker();
    Assert.False(ParallelTickContext.IsWorkerThread);
  }

  [Fact]
  public void ParallelPawnDispatcherHandlesCoreCountChangesAcrossBatches() {
    ParallelTickContext.ResetStats();
    var queue = new DeferredCommitQueue();
    int[] items = Enumerable.Range(1, 16).ToArray();
    int count = 0;

    Assert.True(ParallelPawnDispatcher.Dispatch(
      items, 1, 2, static x => x,
      _ => Interlocked.Increment(ref count), queue));
    Assert.True(ParallelPawnDispatcher.Dispatch(
      items, 2, 4, static x => x,
      _ => Interlocked.Increment(ref count), queue));
    Assert.True(ParallelPawnDispatcher.Dispatch(
      items, 3, 2, static x => x,
      _ => Interlocked.Increment(ref count), queue));

    Assert.Equal(48, count);
    Assert.Equal(3, ParallelTickContext.TotalBatches);
  }

  [Fact]
  public void ParallelTickContextHandlesNestedWorkerDepth() {
    Assert.False(ParallelTickContext.IsWorkerThread);
    ParallelTickContext.EnterWorker(batchId: 101, tick: 20, entityId: 1);
    int outerSeed = ParallelTickContext.WorkerSeed;
    ParallelTickContext.WorkerIterations = 3;

    ParallelTickContext.EnterWorker(batchId: 101, tick: 20, entityId: 2);
    Assert.True(ParallelTickContext.IsWorkerThread);
    Assert.Equal(outerSeed, ParallelTickContext.WorkerSeed);
    Assert.Equal(3, ParallelTickContext.WorkerIterations);

    ParallelTickContext.ExitWorker();
    Assert.True(ParallelTickContext.IsWorkerThread);

    ParallelTickContext.ExitWorker();
    Assert.False(ParallelTickContext.IsWorkerThread);
  }

  [Fact]
  public void XmlManifestScannerDetectsFileChangesDeterministically() {
    string tempDir = Path.Combine(
      Path.GetTempPath(), $"pe_scan_{Guid.NewGuid():N}");
    try {
      Directory.CreateDirectory(tempDir);
      string fileA = Path.Combine(tempDir, "a.xml");
      string fileB = Path.Combine(tempDir, "b.xml");
      File.WriteAllText(fileA, "<Defs />");
      File.WriteAllText(fileB, "<Defs />");

      var entries1 = new List<string>();
      XmlManifestScanner.AppendDirectoryEntries("mod0", tempDir, entries1);
      Assert.Equal(2, entries1.Count);
      string d1 = XmlCacheManifest.ComputeDigest("v1", entries1);

      File.WriteAllText(fileB, "<Defs><Item /></Defs>");
      var entries2 = new List<string>();
      XmlManifestScanner.AppendDirectoryEntries("mod0", tempDir, entries2);
      string d2 = XmlCacheManifest.ComputeDigest("v1", entries2);

      Assert.NotEqual(d1, d2);
    } finally {
      if (Directory.Exists(tempDir)) {
        Directory.Delete(tempDir, recursive: true);
      }
    }
  }

  [Fact]
  public void ParallelPawnDispatcherEngagesMultipleWorkersAndStealsWork() {
    if (Environment.ProcessorCount < 2) {
      return;
    }

    ParallelTickContext.ResetStats();
    var queue = new DeferredCommitQueue();
    int[] items = Enumerable.Range(0, 32).ToArray();
    int fastCompletedBeforeStraggler = 0;
    using var stragglerStarted = new ManualResetEventSlim(false);
    using var releaseStraggler = new ManualResetEventSlim(false);

    bool usedParallel = ParallelPawnDispatcher.Dispatch(
      items,
      tick: 500,
      maxDegreeOfParallelism: Math.Min(4, Environment.ProcessorCount),
      idSelector: static x => x,
      action: x => {
        if (x == 0) {
          stragglerStarted.Set();
          releaseStraggler.Wait(TimeSpan.FromSeconds(5));
          return;
        }
        int done = Interlocked.Increment(ref fastCompletedBeforeStraggler);
        if (done == items.Length - 1) {
          releaseStraggler.Set();
        }
      },
      commitQueue: queue);

    Assert.True(usedParallel);
    Assert.True(stragglerStarted.IsSet);
    Assert.Equal(items.Length - 1, fastCompletedBeforeStraggler);
    Assert.True(ParallelTickContext.LastWorkerCount >= 2);
  }

  [Fact]
  public void ParallelPawnDispatcherHandlesRapidRepeatedBatches() {
    ParallelTickContext.ResetStats();
    var queue = new DeferredCommitQueue();
    int[] items = Enumerable.Range(1, 24).ToArray();
    int cores = Math.Min(4, Math.Max(2, Environment.ProcessorCount));
    int totalProcessed = 0;
    int totalDeferred = 0;

    for (int tick = 1; tick <= 50; tick++) {
      bool usedParallel = ParallelPawnDispatcher.Dispatch(
        items,
        tick: tick,
        maxDegreeOfParallelism: cores,
        idSelector: static x => x,
        action: _ => {
          Interlocked.Increment(ref totalProcessed);
          queue.Enqueue(() => totalDeferred++);
        },
        commitQueue: queue);
      Assert.True(usedParallel);
    }

    Assert.Equal(50 * 24, totalProcessed);
    Assert.Equal(50 * 24, totalDeferred);
    Assert.Equal(50, ParallelTickContext.TotalBatches);
    Assert.Equal(0, ParallelTickContext.TotalErrors);
  }

  [Fact]
  public void ListSnapshotCacheReusesSnapshotsAndIsolatesMutations() {
    var cache = new ListSnapshotCache<int>();
    var empty = new List<int>();
    List<int> emptySnap1 = cache.GetOrCreate(empty);
    List<int> emptySnap2 = cache.GetOrCreate(empty);
    Assert.Empty(emptySnap1);
    Assert.Same(emptySnap1, emptySnap2);

    var live = new List<int> { 10, 20, 30 };
    List<int> snap1 = cache.GetOrCreate(live);
    List<int> snap2 = cache.GetOrCreate(live);
    Assert.Same(snap1, snap2);
    Assert.NotSame(live, snap1);
    Assert.Equal(new[] { 10, 20, 30 }, snap1);

    cache.Invalidate();
    cache.Invalidate(); // idempotent empty fast path
    live.Add(40);
    List<int> snap3 = cache.GetOrCreate(live);
    Assert.NotSame(snap1, snap3);
    Assert.Equal(new[] { 10, 20, 30 }, snap1);
    Assert.Equal(new[] { 10, 20, 30, 40 }, snap3);
    cache.Invalidate();
    List<int> snap4 = cache.GetOrCreate(live);
    Assert.NotSame(snap3, snap4);
    Assert.Equal(new[] { 10, 20, 30, 40 }, snap4);
  }

  [Fact]
  public async Task ListSnapshotCacheHandlesConcurrentReadsAndInvalidations() {
    var cache = new ListSnapshotCache<int>();
    var live = new List<int> { 0 };
    using var rw = new ReaderWriterLockSlim(
      LockRecursionPolicy.SupportsRecursion);
    int stop = 0;

    Task writer = Task.Run(() => {
      for (int i = 1; i <= 500; i++) {
        rw.EnterWriteLock();
        try {
          cache.Invalidate();
          live.Add(i);
          if (live.Count > 32) {
            live.RemoveAt(0);
          }
          cache.Invalidate();
        } finally {
          rw.ExitWriteLock();
        }
      }
      Volatile.Write(ref stop, 1);
    });

    Task[] readers = new Task[4];
    for (int r = 0; r < readers.Length; r++) {
      readers[r] = Task.Run(() => {
        while (Volatile.Read(ref stop) == 0) {
          List<int> snapshot;
          rw.EnterReadLock();
          try {
            snapshot = cache.GetOrCreate(live);
          } finally {
            rw.ExitReadLock();
          }
          int prev = -1;
          for (int i = 0; i < snapshot.Count; i++) {
            int cur = snapshot[i];
            Assert.True(cur > prev);
            prev = cur;
          }
        }
      });
    }

    await Task.WhenAll(readers.Prepend(writer));
    Assert.NotEmpty(live);
  }

  [Fact]
  public void ReentrantLevel1AndRwWriteSupportsNestedResourceCounterReads() {
    var simLock = new Lock();
    using var rwLock = new ReaderWriterLockSlim(
      LockRecursionPolicy.SupportsRecursion);
    var counts = new Dictionary<int, int>();

    int GetCount(int key) {
      simLock.Enter();
      try {
        rwLock.EnterWriteLock();
        try {
          if (!counts.TryGetValue(key, out int value)) {
            counts[key] = 0;
            return 0;
          }
          return value;
        } finally {
          rwLock.ExitWriteLock();
        }
      } finally {
        simLock.Exit();
      }
    }

    int GetCountInCategory(int startKey, int length) {
      simLock.Enter();
      try {
        rwLock.EnterWriteLock();
        try {
          int sum = 0;
          for (int k = startKey; k < startKey + length; k++) {
            sum += GetCount(k);
          }
          return sum;
        } finally {
          rwLock.ExitWriteLock();
        }
      } finally {
        simLock.Exit();
      }
    }

    Parallel.For(0, 64, i => {
      int sum = GetCountInCategory(i % 8, 4);
      Assert.True(sum >= 0);
    });
    Assert.Equal(11, counts.Count);
  }

  [Fact]
  public void ParallelPawnDispatcherAlternatesCoreCountsWithoutStalling() {
    ParallelTickContext.ResetStats();
    var queue = new DeferredCommitQueue();
    int[] items = Enumerable.Range(1, 32).ToArray();
    int maxCores = Math.Min(4, Math.Max(2, Environment.ProcessorCount));
    int processed = 0;

    for (int i = 0; i < 40; i++) {
      int cores = (i & 1) == 0 ? maxCores : 2;
      bool used = ParallelPawnDispatcher.Dispatch(
        items,
        tick: i + 1,
        maxDegreeOfParallelism: cores,
        idSelector: static x => x,
        action: x => {
          if ((x & 3) == 0) {
            Thread.SpinWait(2_000);
          }
          Interlocked.Increment(ref processed);
        },
        commitQueue: queue);
      Assert.True(used);
    }

    Assert.Equal(40 * 32, processed);
    Assert.Equal(0, ParallelTickContext.TotalErrors);
  }

  [Fact]
  public void ReentrantCapacityCacheSupportsRecursiveWriteReadWritePattern() {
    var simLock = new Lock();
    using var rwLock = new ReaderWriterLockSlim(
      LockRecursionPolicy.SupportsRecursion);
    var values = new Dictionary<int, float>();

    float ReadOrCompute(int key) {
      rwLock.EnterReadLock();
      try {
        if (values.TryGetValue(key, out float hit)) {
          return hit;
        }
      } finally {
        rwLock.ExitReadLock();
      }

      simLock.Enter();
      try {
        rwLock.EnterWriteLock();
        try {
          if (values.TryGetValue(key, out float hit)) {
            return hit;
          }
          // Recursive dependent lookup (mirrors Moving -> Consciousness).
          float dep = key > 0 ? ReadOrCompute(key - 1) : 1f;
          float computed = dep + 0.5f;
          values[key] = computed;
          return computed;
        } finally {
          rwLock.ExitWriteLock();
        }
      } finally {
        simLock.Exit();
      }
    }

    Parallel.For(0, 64, i => {
      int key = i % 10;
      float val = ReadOrCompute(key);
      Assert.Equal(1f + (key + 1) * 0.5f, val);
    });
  }

  [Fact]
  public void ComputeChunkSizeAdaptsSmoothlyAndClampsToBounds() {
    Assert.Equal(1, ParallelPawnDispatcher.ComputeChunkSize(0, 4));
    Assert.Equal(1, ParallelPawnDispatcher.ComputeChunkSize(-5, 4));
    Assert.Equal(1, ParallelPawnDispatcher.ComputeChunkSize(500, 1));

    // Small batches stay on single-item claiming.
    Assert.Equal(1, ParallelPawnDispatcher.ComputeChunkSize(32, 2));
    Assert.Equal(1, ParallelPawnDispatcher.ComputeChunkSize(32, 4));
    Assert.Equal(1, ParallelPawnDispatcher.ComputeChunkSize(64, 8));
    Assert.Equal(1, ParallelPawnDispatcher.ComputeChunkSize(128, 16));

    // Mid-size ramp with 4 participants.
    Assert.Equal(3, ParallelPawnDispatcher.ComputeChunkSize(48, 4));
    Assert.Equal(4, ParallelPawnDispatcher.ComputeChunkSize(64, 4));
    Assert.Equal(6, ParallelPawnDispatcher.ComputeChunkSize(100, 4));
    Assert.Equal(
      ParallelPawnDispatcher.MaxChunkSize,
      ParallelPawnDispatcher.ComputeChunkSize(128, 4));

    // High participant count ramp and clamping.
    Assert.Equal(4, ParallelPawnDispatcher.ComputeChunkSize(256, 16));
    Assert.Equal(
      ParallelPawnDispatcher.MaxChunkSize,
      ParallelPawnDispatcher.ComputeChunkSize(512, 16));
    Assert.Equal(
      ParallelPawnDispatcher.MaxChunkSize,
      ParallelPawnDispatcher.ComputeChunkSize(int.MaxValue, 8));
  }

  [Fact]
  public void ParallelPawnDispatcherProcessesLargeChunkedBatchesExactlyOnce() {
    ParallelTickContext.ResetStats();
    var queue = new DeferredCommitQueue();
    const int count = 1024;
    int[] items = Enumerable.Range(0, count).ToArray();
    int[] typedHits = new int[count];
    int[] indexedHits = new int[count];
    int typedErrors = 0;
    int indexedErrors = 0;
    int cores = Math.Max(2, Environment.ProcessorCount);

    bool typedParallel = ParallelPawnDispatcher.Dispatch(
      items,
      tick: 900,
      maxDegreeOfParallelism: cores,
      idSelector: static x => x,
      action: x => {
        Interlocked.Increment(ref typedHits[x]);
        if (x % 17 == 0) {
          throw new InvalidOperationException($"typed-{x}");
        }
      },
      commitQueue: queue,
      onError: _ => typedErrors++);

    bool indexedParallel = ParallelPawnDispatcher.DispatchIndexed(
      count,
      tick: 901,
      maxDegreeOfParallelism: cores,
      action: i => {
        Interlocked.Increment(ref indexedHits[i]);
        if (i % 19 == 0) {
          throw new InvalidOperationException($"indexed-{i}");
        }
      },
      commitQueue: queue,
      onError: _ => indexedErrors++);

    Assert.True(typedParallel);
    Assert.True(indexedParallel);
    Assert.Equal((count + 16) / 17, typedErrors);
    Assert.Equal((count + 18) / 19, indexedErrors);
    for (int i = 0; i < count; i++) {
      Assert.Equal(1, typedHits[i]);
      Assert.Equal(1, indexedHits[i]);
    }
  }
}
