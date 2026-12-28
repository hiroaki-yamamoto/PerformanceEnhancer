using PerformanceEnhancer.Core.Parallel;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class MapPawnsSnapshotTests {
  [Fact]
  public void GetOrCreateNonNullReturnsSharedEmptyForEmptyOrAllNullLists() {
    var cache = new ListSnapshotCache<string?>();

    var empty = new List<string?>();
    List<string?> emptySnap1 = cache.GetOrCreateNonNull(empty);
    List<string?> emptySnap2 = cache.GetOrCreateNonNull(empty);
    Assert.Empty(emptySnap1);
    Assert.Same(emptySnap1, emptySnap2);

    var allNull = new List<string?> { null, null, null };
    List<string?> nullSnap1 = cache.GetOrCreateNonNull(allNull);
    List<string?> nullSnap2 = cache.GetOrCreateNonNull(allNull);
    Assert.Empty(nullSnap1);
    Assert.Same(emptySnap1, nullSnap1);
    Assert.Same(nullSnap1, nullSnap2);
    // Live list must never be mutated on read.
    Assert.Equal(3, allNull.Count);

    // After invalidation, adding a non-null element becomes visible.
    cache.Invalidate();
    allNull.Add("pawn-a");
    List<string?> updated = cache.GetOrCreateNonNull(allNull);
    Assert.Equal(new[] { "pawn-a" }, updated);
  }

  [Fact]
  public void GetOrCreateNonNullStripsNullsWithoutMutatingSource() {
    var cache = new ListSnapshotCache<string?>();

    var clean = new List<string?> { "a", "b", "c" };
    List<string?> cleanSnap1 = cache.GetOrCreateNonNull(clean);
    List<string?> cleanSnap2 = cache.GetOrCreateNonNull(clean);
    Assert.Same(cleanSnap1, cleanSnap2);
    Assert.NotSame(clean, cleanSnap1);
    Assert.Equal(new[] { "a", "b", "c" }, cleanSnap1);

    var mixed = new List<string?> { null, "a", null, "b", null };
    List<string?> mixedSnap1 = cache.GetOrCreateNonNull(mixed);
    List<string?> mixedSnap2 = cache.GetOrCreateNonNull(mixed);
    Assert.Same(mixedSnap1, mixedSnap2);
    Assert.Equal(new[] { "a", "b" }, mixedSnap1);
    Assert.Equal(5, mixed.Count);

    cache.Invalidate();
    mixed.Add("c");
    List<string?> mixedSnap3 = cache.GetOrCreateNonNull(mixed);
    Assert.NotSame(mixedSnap1, mixedSnap3);
    Assert.Equal(new[] { "a", "b" }, mixedSnap1);
    Assert.Equal(new[] { "a", "b", "c" }, mixedSnap3);
  }

  [Fact]
  public async Task GetOrCreateNonNullIsSafeUnderConcurrentReadsAndWrites() {
    var cache = new ListSnapshotCache<string?>();
    var live = new List<string?> { "p0", null, "p1" };
    using var rw = new ReaderWriterLockSlim(
      LockRecursionPolicy.SupportsRecursion);
    int stop = 0;

    Task writer = Task.Run(() => {
      for (int i = 2; i <= 500; i++) {
        rw.EnterWriteLock();
        try {
          cache.Invalidate();
          if ((i & 3) == 0) {
            live.Add(null);
          } else {
            live.Add($"p{i}");
          }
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
          List<string?> snap;
          rw.EnterReadLock();
          try {
            snap = cache.GetOrCreateNonNull(live);
          } finally {
            rw.ExitReadLock();
          }
          for (int i = 0; i < snap.Count; i++) {
            Assert.NotNull(snap[i]);
          }
        }
      });
    }

    await Task.WhenAll(readers.Prepend(writer));
  }
}
