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
}
