using PerformanceEnhancer.Core.Parallel;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class PathFinderTaskCoordinatorTests {
  private sealed class DisposableBox(int id) : IDisposable {
    public int Id { get; } = id;
    public int DisposeCount => Volatile.Read(ref _disposeCount);
    private int _disposeCount;

    public void Dispose() {
      Interlocked.Increment(ref _disposeCount);
    }
  }

  [Fact]
  public async Task CoordinatorExecutesConcurrentReadersWithIsolatedBuffers() {
    const int workers = 4;
    using var coord =
      new PathFinderTaskCoordinator<DisposableBox, DisposableBox,
        DisposableBox>();
    using var barrier = new Barrier(workers);

    int nextId = 0;
    var seenBatchIds = new int[workers];
    var seenStateIds = new int[workers];
    var seenOutputIds = new int[workers];

    Task[] tasks = Enumerable.Range(0, workers).Select(i => Task.Run(() => {
      using var lease = coord.Rent(
        () => new DisposableBox(Interlocked.Increment(ref nextId)),
        () => new DisposableBox(Interlocked.Increment(ref nextId)),
        () => new DisposableBox(Interlocked.Increment(ref nextId)));

      coord.DataLock.EnterReadLock();
      try {
        coord.RecordSearchStart();
        try {
          seenBatchIds[i] = lease.Batch.Id;
          seenStateIds[i] = lease.State.Id;
          seenOutputIds[i] = lease.Output.Id;
          // Force all workers to overlap inside DataLock.Read.
          Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(5)));
        } finally {
          coord.RecordSearchEnd();
        }
      } finally {
        coord.DataLock.ExitReadLock();
      }
    })).ToArray();

    await Task.WhenAll(tasks);

    Assert.Equal(workers, coord.PeakConcurrentSearches);
    Assert.Equal(0, coord.ActiveSearches);
    Assert.Equal(workers, coord.TotalSearches);
    Assert.Equal(workers, coord.TotalPoolAllocations);
    Assert.Equal(workers, seenBatchIds.Distinct().Count());
    Assert.Equal(workers, seenStateIds.Distinct().Count());
    Assert.Equal(workers, seenOutputIds.Distinct().Count());
  }

  [Fact]
  public void CoordinatorReusesPooledBuffersSequentially() {
    using var coord =
      new PathFinderTaskCoordinator<DisposableBox, DisposableBox,
        DisposableBox>();
    int batchAllocs = 0;
    int stateAllocs = 0;
    int outputAllocs = 0;

    DisposableBox? firstBatch = null;
    for (int i = 0; i < 20; i++) {
      using var lease = coord.Rent(
        () => new DisposableBox(Interlocked.Increment(ref batchAllocs)),
        () => new DisposableBox(Interlocked.Increment(ref stateAllocs)),
        () => new DisposableBox(Interlocked.Increment(ref outputAllocs)));
      firstBatch ??= lease.Batch;
      Assert.Same(firstBatch, lease.Batch);
    }

    Assert.Equal(1, batchAllocs);
    Assert.Equal(1, stateAllocs);
    Assert.Equal(1, outputAllocs);
    Assert.Equal(1, coord.TotalPoolAllocations);
  }

  [Fact]
  public async Task CoordinatorEnforcesReaderWriterExclusivityOnRefresh() {
    using var coord =
      new PathFinderTaskCoordinator<DisposableBox, DisposableBox,
        DisposableBox>();
    int activeReaders = 0;
    int writerActive = 0;
    int violations = 0;
    int version = 0;

    Task[] tasks = Enumerable.Range(0, 6).Select(i => Task.Run(() => {
      for (int iter = 0; iter < 50; iter++) {
        if ((i == 0) && (iter % 5 == 0)) {
          coord.DataLock.EnterWriteLock();
          try {
            Volatile.Write(ref writerActive, 1);
            if (Volatile.Read(ref activeReaders) != 0) {
              Interlocked.Increment(ref violations);
            }
            Thread.SpinWait(5_000);
            Volatile.Write(ref version, version + 1);
            coord.RecordPrepRefresh();
          } finally {
            Volatile.Write(ref writerActive, 0);
            coord.DataLock.ExitWriteLock();
          }
        } else {
          coord.DataLock.EnterReadLock();
          try {
            Interlocked.Increment(ref activeReaders);
            if (Volatile.Read(ref writerActive) != 0) {
              Interlocked.Increment(ref violations);
            }
            _ = Volatile.Read(ref version);
            Thread.SpinWait(1_000);
          } finally {
            Interlocked.Decrement(ref activeReaders);
            coord.DataLock.ExitReadLock();
          }
        }
      }
    })).ToArray();

    await Task.WhenAll(tasks);

    Assert.Equal(0, violations);
    Assert.Equal(10, coord.TotalPrepRefreshes);
  }

  [Fact]
  public async Task CoordinatorSupportsLevel1PrepThenConcurrentSearch() {
    const int threads = 4;
    const int itersPerThread = 40;
    var simLock = new Lock();
    using var coord =
      new PathFinderTaskCoordinator<DisposableBox, DisposableBox,
        DisposableBox>();
    using var overlapBarrier = new Barrier(threads);

    int snapshotEpoch = 0;
    int nextId = 0;

    // Dedicated threads avoid ThreadPool starvation on low-vCPU CI runners
    // when all workers synchronize on overlapBarrier.
    Task[] tasks = Enumerable.Range(0, threads).Select(t =>
      Task.Factory.StartNew(() => {
        for (int i = 0; i < itersPerThread; i++) {
          int desiredEpoch = i / 10;
          using var lease = coord.Rent(
            () => new DisposableBox(Interlocked.Increment(ref nextId)),
            () => new DisposableBox(Interlocked.Increment(ref nextId)),
            () => new DisposableBox(Interlocked.Increment(ref nextId)));

          bool holdingDataRead = false;
          bool holdingSimLock = false;
          try {
            simLock.Enter();
            holdingSimLock = true;
            coord.DataLock.EnterReadLock();
            holdingDataRead = true;

            if (Volatile.Read(ref snapshotEpoch) >= desiredEpoch) {
              coord.RecordReadFastPathHit();
            } else {
              coord.DataLock.ExitReadLock();
              holdingDataRead = false;

              coord.DataLock.EnterWriteLock();
              try {
                if (Volatile.Read(ref snapshotEpoch) < desiredEpoch) {
                  Volatile.Write(ref snapshotEpoch, desiredEpoch);
                }
                coord.RecordPrepRefresh();
              } finally {
                coord.DataLock.ExitWriteLock();
              }

              coord.DataLock.EnterReadLock();
              holdingDataRead = true;
            }

            simLock.Exit();
            holdingSimLock = false;

            // Concurrent leaf locks remain usable while DataLock.Read is held.
            coord.DeltaLock.Enter();
            try {
            } finally {
              coord.DeltaLock.Exit();
            }
            coord.QueueLock.Enter();
            try {
            } finally {
              coord.QueueLock.Exit();
            }

            coord.RecordSearchStart();
            try {
              if (i % 10 == 0) {
                // Force deterministic overlap at each epoch boundary (before
                // any worker can advance to the next write-lock refresh).
                Assert.True(
                  overlapBarrier.SignalAndWait(TimeSpan.FromSeconds(5)));
              }
              Thread.SpinWait(20_000);
            } finally {
              coord.RecordSearchEnd();
            }
          } finally {
            if (holdingDataRead) {
              coord.DataLock.ExitReadLock();
            }
            if (holdingSimLock) {
              simLock.Exit();
            }
          }
        }
      }, CancellationToken.None, TaskCreationOptions.LongRunning,
      TaskScheduler.Default)).ToArray();

    await Task.WhenAll(tasks);

    Assert.Equal(threads * itersPerThread, coord.TotalSearches);
    Assert.True(coord.TotalReadFastPathHits > 0);
    Assert.True(coord.TotalPrepRefreshes > 0);
    Assert.Equal(0, coord.ActiveSearches);
    Assert.True(coord.PeakConcurrentSearches >= 2);
  }

  [Fact]
  public void DrainAndDisposeHandlesPooledAndLateReturnedBuffers() {
    using var coord =
      new PathFinderTaskCoordinator<DisposableBox, DisposableBox,
        DisposableBox>();

    var pooledBatch = new DisposableBox(1);
    var pooledState = new DisposableBox(2);
    var pooledOutput = new DisposableBox(3);
    coord.Return(pooledBatch, pooledState, pooledOutput);

    var lateBatch = new DisposableBox(4);
    var lateState = new DisposableBox(5);
    var lateOutput = new DisposableBox(6);

    coord.DrainAndDispose();

    Assert.Equal(1, pooledBatch.DisposeCount);
    Assert.Equal(1, pooledState.DisposeCount);
    Assert.Equal(1, pooledOutput.DisposeCount);

    // Buffers returned after disposal must be disposed immediately.
    coord.Return(lateBatch, lateState, lateOutput);

    Assert.Equal(1, lateBatch.DisposeCount);
    Assert.Equal(1, lateState.DisposeCount);
    Assert.Equal(1, lateOutput.DisposeCount);
  }

  [Fact]
  public void RentWithArgReusesBuffersAndPassesArgumentOnMiss() {
    using var coord =
      new PathFinderTaskCoordinator<DisposableBox, DisposableBox,
        DisposableBox>();
    int observedArg = 0;

    using (var first = coord.Rent(
        42,
        arg => {
          observedArg = arg;
          return new DisposableBox(arg);
        },
        static arg => new DisposableBox(arg + 1),
        static arg => new DisposableBox(arg + 2))) {
      Assert.Equal(42, observedArg);
      Assert.Equal(42, first.Batch.Id);
      Assert.Equal(43, first.State.Id);
      Assert.Equal(44, first.Output.Id);
    }

    using var second = coord.Rent(
      99,
      static arg => new DisposableBox(arg),
      static arg => new DisposableBox(arg),
      static arg => new DisposableBox(arg));
    Assert.Equal(42, second.Batch.Id);
    Assert.Equal(1, coord.TotalPoolAllocations);
  }

  [Fact]
  public void DrainAndDisposeRetainsCustomDisposersForLateReturns() {
    using var coord =
      new PathFinderTaskCoordinator<object, object, object>();
    int disposedBatches = 0;
    int disposedStates = 0;
    int disposedOutputs = 0;

    var pooled = (new object(), new object(), new object());
    coord.Return(pooled.Item1, pooled.Item2, pooled.Item3);

    coord.DrainAndDispose(
      _ => Interlocked.Increment(ref disposedBatches),
      _ => Interlocked.Increment(ref disposedStates),
      _ => Interlocked.Increment(ref disposedOutputs));

    Assert.Equal(1, disposedBatches);
    Assert.Equal(1, disposedStates);
    Assert.Equal(1, disposedOutputs);

    // Late returns of non-IDisposable boxed types must invoke custom
    // disposers.
    coord.Return(new object(), new object(), new object());

    Assert.Equal(2, disposedBatches);
    Assert.Equal(2, disposedStates);
    Assert.Equal(2, disposedOutputs);
    Assert.Throws<ObjectDisposedException>(() => coord.Rent(
      static () => new object(),
      static () => new object(),
      static () => new object()));
  }
}
