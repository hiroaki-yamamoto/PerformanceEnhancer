using PerformanceEnhancer.Core.Parallel;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class WorkSettingsSnapshotTests {
  [Fact]
  public void GetOrBuild_CachesAndReusesPublishedSnapshot() {
    var cache = new DualListSnapshotCache<string>();
    int builds = 0;
    int publishes = 0;

    Assert.Null(cache.Current);

    DualListSnapshotCache<string>.Snapshot first = cache.GetOrBuild(
      "ctx",
      _ => {
        builds++;
        return new DualListSnapshotCache<string>.Snapshot(
          new List<string> { "normal-1" },
          new List<string> { "emerg-1" });
      },
      (_, _) => publishes++);

    DualListSnapshotCache<string>.Snapshot second = cache.GetOrBuild(
      "ctx",
      _ => {
        builds++;
        return new DualListSnapshotCache<string>.Snapshot(
          new List<string> { "normal-2" },
          new List<string> { "emerg-2" });
      },
      (_, _) => publishes++);

    Assert.Same(first, second);
    Assert.Same(first, cache.Current);
    Assert.Equal(1, builds);
    Assert.Equal(1, publishes);
    Assert.Equal(new[] { "normal-1" }, first.Primary);
    Assert.Equal(new[] { "emerg-1" }, first.Secondary);
  }

  [Fact]
  public void Invalidate_ClearsCurrentWithoutMutatingInFlightSnapshot() {
    var cache = new DualListSnapshotCache<int>();
    DualListSnapshotCache<int>.Snapshot first = cache.GetOrBuild(
      0,
      _ => new DualListSnapshotCache<int>.Snapshot(
        new List<int> { 1, 2 },
        new List<int> { 10 }));

    cache.Invalidate();
    Assert.Null(cache.Current);
    Assert.Equal(new[] { 1, 2 }, first.Primary);
    Assert.Equal(new[] { 10 }, first.Secondary);

    DualListSnapshotCache<int>.Snapshot rebuilt = cache.GetOrBuild(
      0,
      _ => new DualListSnapshotCache<int>.Snapshot(
        new List<int> { 3 },
        new List<int> { 30 }));

    Assert.NotSame(first, rebuilt);
    Assert.Equal(new[] { 3 }, rebuilt.Primary);
    Assert.Equal(new[] { 30 }, rebuilt.Secondary);
  }

  [Fact]
  public void ActiveWriter_PreventsPublishingAndSupportsReentrantNesting() {
    var cache = new DualListSnapshotCache<string>();
    int publishes = 0;

    cache.GetOrBuild(
      0,
      _ => new DualListSnapshotCache<string>.Snapshot(
        new List<string> { "initial" },
        new List<string> { "initial-e" }),
      (_, _) => publishes++);
    Assert.NotNull(cache.Current);

    cache.BeginWrite();
    Assert.True(cache.HasActiveWriters);
    Assert.Null(cache.Current);

    // Nested writer (e.g., EnableAndInitialize -> SetPriority -> Disable).
    cache.BeginWrite();
    Assert.True(cache.HasActiveWriters);

    DualListSnapshotCache<string>.Snapshot duringWrite = cache.GetOrBuild(
      0,
      _ => new DualListSnapshotCache<string>.Snapshot(
        new List<string> { "mid-write" },
        new List<string> { "mid-write-e" }),
      (_, _) => publishes++);

    Assert.Equal(new[] { "mid-write" }, duringWrite.Primary);
    Assert.Null(cache.Current);
    Assert.Equal(1, publishes);

    cache.EndWrite();
    Assert.True(cache.HasActiveWriters);
    Assert.Null(cache.Current);

    cache.EndWrite();
    Assert.False(cache.HasActiveWriters);
    Assert.Null(cache.Current);

    DualListSnapshotCache<string>.Snapshot afterWrite = cache.GetOrBuild(
      0,
      _ => new DualListSnapshotCache<string>.Snapshot(
        new List<string> { "final" },
        new List<string> { "final-e" }),
      (_, _) => publishes++);

    Assert.Same(afterWrite, cache.Current);
    Assert.Equal(new[] { "final" }, afterWrite.Primary);
    Assert.Equal(2, publishes);
  }

  [Fact]
  public void IsStale_RebuildsOnceAndAllowsWaitersToReuseFreshSnapshot() {
    var cache = new DualListSnapshotCache<int>();
    bool dirty = true;
    int builds = 0;

    DualListSnapshotCache<int>.Snapshot initial = cache.GetOrBuild(
      0,
      _ => {
        builds++;
        return new DualListSnapshotCache<int>.Snapshot(
          new List<int> { 1 },
          new List<int> { 1 });
      },
      (_, _) => dirty = false,
      _ => dirty);
    Assert.Equal(1, builds);
    Assert.False(dirty);

    // External code marks dirty directly without calling Invalidate().
    dirty = true;
    DualListSnapshotCache<int>.Snapshot refreshed = cache.GetOrBuild(
      0,
      _ => {
        builds++;
        return new DualListSnapshotCache<int>.Snapshot(
          new List<int> { 2 },
          new List<int> { 2 });
      },
      (_, _) => dirty = false,
      _ => dirty);
    Assert.NotSame(initial, refreshed);
    Assert.Equal(2, builds);
    Assert.False(dirty);

    // Waiter entering with the same isStale check sees dirty == false.
    DualListSnapshotCache<int>.Snapshot reused = cache.GetOrBuild(
      0,
      _ => {
        builds++;
        return new DualListSnapshotCache<int>.Snapshot(
          new List<int> { 3 },
          new List<int> { 3 });
      },
      (_, _) => dirty = false,
      _ => dirty);
    Assert.Same(refreshed, reused);
    Assert.Equal(2, builds);
  }

  [Fact]
  public void GetOrBuild_RecoversCleanlyAfterBuilderException() {
    var cache = new DualListSnapshotCache<int>();
    Assert.Throws<InvalidOperationException>(() => cache.GetOrBuild<int>(
      0,
      _ => throw new InvalidOperationException("boom")));

    Assert.Null(cache.Current);

    DualListSnapshotCache<int>.Snapshot ok = cache.GetOrBuild(
      0,
      _ => new DualListSnapshotCache<int>.Snapshot(
        new List<int> { 42 },
        new List<int> { 99 }));

    Assert.Equal(new[] { 42 }, ok.Primary);
    Assert.Equal(new[] { 99 }, ok.Secondary);
  }

  [Fact]
  public void EndWrite_DoesNotUnderflowWhenCalledWithoutMatchingBegin() {
    var cache = new DualListSnapshotCache<int>();
    cache.EndWrite();
    Assert.False(cache.HasActiveWriters);

    int publishes = 0;
    cache.GetOrBuild(
      0,
      _ => new DualListSnapshotCache<int>.Snapshot(
        new List<int> { 7 },
        new List<int> { 8 }),
      (_, _) => publishes++);
    Assert.Equal(1, publishes);
    Assert.NotNull(cache.Current);
  }

  [Fact]
  public async Task ConcurrentReadersAndWriters_NeverExposeMismatchedPairs() {
    var cache = new DualListSnapshotCache<int>();
    int version = 0;
    int publishedVersion = 0;
    int stop = 0;

    var writer = Task.Run(() => {
      for (int i = 1; i <= 2000; i++) {
        cache.BeginWrite();
        try {
          Volatile.Write(ref version, i);
          Thread.Yield();
        } finally {
          cache.EndWrite();
        }
      }
      Volatile.Write(ref stop, 1);
    });

    Parallel.For(0, 4, _ => {
      while (Volatile.Read(ref stop) == 0) {
        DualListSnapshotCache<int>.Snapshot snap = cache.GetOrBuild(
          0,
          _ => {
            int v = Volatile.Read(ref version);
            return new DualListSnapshotCache<int>.Snapshot(
              new List<int> { v },
              new List<int> { v * 10 });
          },
          (_, s) => Volatile.Write(ref publishedVersion, s.Primary[0]));

        Assert.Single(snap.Primary);
        Assert.Single(snap.Secondary);
        Assert.Equal(snap.Primary[0] * 10, snap.Secondary[0]);
      }
    });

    await writer;

    // Final read after all writers finish must observe the latest version.
    DualListSnapshotCache<int>.Snapshot finalSnap = cache.GetOrBuild(
      0,
      _ => {
        int v = Volatile.Read(ref version);
        return new DualListSnapshotCache<int>.Snapshot(
          new List<int> { v },
          new List<int> { v * 10 });
      },
      (_, s) => Volatile.Write(ref publishedVersion, s.Primary[0]));

    Assert.Equal(2000, finalSnap.Primary[0]);
    Assert.Equal(20000, finalSnap.Secondary[0]);
    Assert.Equal(2000, Volatile.Read(ref publishedVersion));
  }
}
