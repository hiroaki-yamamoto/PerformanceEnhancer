using PerformanceEnhancer.Core.Parallel;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class SectionBParallelTests {
  [Fact]
  public void DispatchSupportsCustomTwoItemThresholdForMultiMap() {
    ParallelTickContext.ResetStats();
    var queue = new DeferredCommitQueue();
    int[] maps = { 10, 20 };
    int visited = 0;

    bool usedParallel = ParallelPawnDispatcher.Dispatch(
      maps,
      tick: 123,
      maxDegreeOfParallelism: Math.Max(2, Environment.ProcessorCount),
      idSelector: static id => id,
      action: _ => {
        Thread.SpinWait(10_000);
        Interlocked.Increment(ref visited);
      },
      commitQueue: queue,
      onError: null,
      minItemsForParallel: 2);

    Assert.True(usedParallel);
    Assert.Equal(2, visited);
    Assert.Equal(2, ParallelTickContext.LastBatchPawnCount);
    Assert.Equal(0, ParallelTickContext.TotalErrors);

    // Below threshold still runs sequentially.
    bool singleUsedParallel = ParallelPawnDispatcher.Dispatch(
      new[] { 10 },
      tick: 124,
      maxDegreeOfParallelism: 4,
      idSelector: static id => id,
      action: _ => Interlocked.Increment(ref visited),
      commitQueue: queue,
      onError: null,
      minItemsForParallel: 2);

    Assert.False(singleUsedParallel);
    Assert.Equal(3, visited);
  }

  [Fact]
  public void DispatchIndexedWritesDisjointSlotsDeterministically() {
    ParallelTickContext.ResetStats();
    var queue = new DeferredCommitQueue();
    const int count = 128;
    var results = new bool[count];

    bool usedParallel = ParallelPawnDispatcher.DispatchIndexed(
      count,
      tick: 15000,
      maxDegreeOfParallelism: Math.Max(2, Environment.ProcessorCount),
      action: i => {
        Assert.True(ParallelTickContext.IsWorkerThread);
        results[i] = (i % 3) == 0;
      },
      commitQueue: queue);

    Assert.True(usedParallel);
    Assert.False(ParallelTickContext.InParallelPhase);
    Assert.False(ParallelTickContext.IsWorkerThread);
    for (int i = 0; i < count; i++) {
      Assert.Equal((i % 3) == 0, results[i]);
    }
  }

  [Fact]
  public void DispatchIndexedCapturesErrorsAndFallsBackWhenSingleCore() {
    ParallelTickContext.ResetStats();
    var queue = new DeferredCommitQueue();
    int callerThread = Environment.CurrentManagedThreadId;
    int errors = 0;

    bool usedParallel = ParallelPawnDispatcher.DispatchIndexed(
      12,
      tick: 15,
      maxDegreeOfParallelism: 2,
      action: i => {
        if (i % 4 == 0) {
          throw new InvalidOperationException($"err-{i}");
        }
      },
      commitQueue: queue,
      onError: _ => {
        Assert.Equal(callerThread, Environment.CurrentManagedThreadId);
        errors++;
      });

    Assert.True(usedParallel);
    Assert.Equal(3, errors);
    Assert.Equal(3, ParallelTickContext.TotalErrors);

    int seqSum = 0;
    bool seqUsed = ParallelPawnDispatcher.DispatchIndexed(
      5,
      tick: 16,
      maxDegreeOfParallelism: 1,
      action: i => seqSum += i,
      commitQueue: queue);

    Assert.False(seqUsed);
    Assert.Equal(10, seqSum);
  }

  [Fact]
  public void DispatchIndexedStaysInlineInsideActiveParallelPhase() {
    long outer = ParallelTickContext.TryEnterParallelPhase();
    Assert.True(outer > 0);
    try {
      var queue = new DeferredCommitQueue();
      int ran = 0;
      bool used = ParallelPawnDispatcher.DispatchIndexed(
        8,
        tick: 1,
        maxDegreeOfParallelism: 4,
        action: _ => ran++,
        commitQueue: queue);
      Assert.False(used);
      Assert.Equal(8, ran);
    } finally {
      ParallelTickContext.ExitParallelPhase(0);
    }
  }

  [Fact]
  public void StaggeredAlertSchedulerSpreadsVanillaFramesWithoutBursts() {
    var scheduler = new StaggeredAlertScheduler();
    int[] runsPerCategory = new int[StaggeredAlertScheduler.CategoryCount];

    for (int frame = 0; frame < 40; frame++) {
      int activeThisFrame = 0;
      for (int cat = 0; cat < StaggeredAlertScheduler.CategoryCount; cat++) {
        if (scheduler.ShouldRunCategory(cat, intervalTicks: 1, frame)) {
          runsPerCategory[cat]++;
          activeThisFrame++;
        }
      }
      Assert.True(activeThisFrame <= 1);
    }

    Assert.Equal(new[] { 2, 2, 2, 2 }, runsPerCategory);
    Assert.True(scheduler.ShouldRunCategory(0, 1, 0));
    Assert.True(scheduler.ShouldRunCategory(1, 1, 5));
    Assert.True(scheduler.ShouldRunCategory(2, 1, 10));
    Assert.True(scheduler.ShouldRunCategory(3, 1, 15));
    Assert.False(scheduler.ShouldRunCategory(4, 1, 0));
    Assert.False(scheduler.ShouldRunCategory(-1, 1, 0));
  }

  [Fact]
  public void StaggeredAlertSchedulerRotatesCategoriesOnThrottledCycles() {
    var scheduler = new StaggeredAlertScheduler();
    int[] expectedOrder = { 0, 1, 2, 3, 0, 1, 2, 3 };

    for (int step = 0; step < expectedOrder.Length; step++) {
      int selected = scheduler.AdvanceCycle();
      Assert.Equal(expectedOrder[step], selected);
      Assert.Equal(expectedOrder[step], scheduler.ActiveCategory);

      int activeCount = 0;
      for (int cat = 0; cat < StaggeredAlertScheduler.CategoryCount; cat++) {
        if (scheduler.ShouldRunCategory(cat, intervalTicks: 30, step)) {
          Assert.Equal(expectedOrder[step], cat);
          activeCount++;
        }
      }
      Assert.Equal(1, activeCount);
    }

    scheduler.Reset();
    Assert.Equal(-1, scheduler.ActiveCategory);
    Assert.Equal(0, scheduler.AdvanceCycle());
  }

  [Fact]
  public void StaggeredAlertSchedulerAdvanceCycleIsThreadSafe() {
    var scheduler = new StaggeredAlertScheduler();
    var counts = new int[StaggeredAlertScheduler.CategoryCount];

    Parallel.For(0, 4000, _ => {
      int cat = scheduler.AdvanceCycle();
      Interlocked.Increment(ref counts[cat]);
    });

    Assert.Equal(new[] { 1000, 1000, 1000, 1000 }, counts);
  }

  [Fact]
  public void TickListBucketHelperHandlesNormalRareLongAndMinValue() {
    Assert.Equal(0, TickListBucketHelper.GetItemBucketIndex(12345, 1));
    Assert.Equal(0, TickListBucketHelper.GetActiveBucketIndex(999, 1));

    Assert.Equal(12, TickListBucketHelper.GetItemBucketIndex(262, 250));
    Assert.Equal(12, TickListBucketHelper.GetItemBucketIndex(-262, 250));
    int minBucket = TickListBucketHelper.GetItemBucketIndex(
      int.MinValue, 2000);
    Assert.InRange(minBucket, 0, 1999);
    Assert.Equal((int)((-(long)int.MinValue) % 2000), minBucket);

    Assert.Equal(50, TickListBucketHelper.GetActiveBucketIndex(2050, 2000));
    Assert.Equal(1999, TickListBucketHelper.GetActiveBucketIndex(-1, 2000));
  }
}
