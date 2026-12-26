using PerformanceEnhancer.Core.Caches;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class ReservationBucketIndexTests {
  private sealed class FakeEntry(int id, int group) {
    public int Id { get; } = id;
    public int Group { get; } = group;
  }

  [Fact]
  public void AddQueryRemoveAndClearMaintainInvariants() {
    var index = new ReservationBucketIndex<FakeEntry>();
    TargetKey thingKey = TargetKey.ForThing(42);
    TargetKey cellKey = TargetKey.ForCell(42);
    Assert.NotEqual(thingKey, cellKey);

    var e1 = new FakeEntry(1, 1);
    var e2 = new FakeEntry(2, 2);

    index.Add(thingKey, e1);
    index.Add(thingKey, e1); // duplicate ignored
    index.Add(thingKey, e2);
    index.Add(cellKey, e1);

    Assert.Equal(3, index.Count);
    Assert.Equal(2, index.GetSnapshot(thingKey).Length);
    Assert.Single(index.GetSnapshot(cellKey));

    Assert.True(index.Remove(thingKey, e1));
    Assert.False(index.Remove(thingKey, e1));
    Assert.Single(index.GetSnapshot(thingKey));
    Assert.Equal(2, index.Count);

    Assert.Equal(1, index.RemoveWhere(e => e.Group == 2));
    Assert.Empty(index.GetSnapshot(thingKey));
    Assert.Equal(1, index.Count);

    index.Clear();
    Assert.Equal(0, index.Count);
    Assert.Empty(index.GetSnapshot(cellKey));
  }

  [Fact]
  public void RebuildAtomicallyReplacesEntriesAndDeduplicates() {
    var index = new ReservationBucketIndex<FakeEntry>();
    var e1 = new FakeEntry(1, 10);
    var e2 = new FakeEntry(2, 10);
    var e3 = new FakeEntry(3, 10);
    var e4 = new FakeEntry(4, 20);

    index.Add(TargetKey.ForThing(999), new FakeEntry(99, 99));

    int count = index.Rebuild(
      new[] { e1, e1, e2, e2, e3, e4 },
      static e => TargetKey.ForThing(e.Group));

    Assert.Equal(4, count);
    Assert.Equal(4, index.Count);
    Assert.Empty(index.GetSnapshot(TargetKey.ForThing(999)));
    Assert.Equal(3, index.GetSnapshot(TargetKey.ForThing(10)).Length);
    Assert.Single(index.GetSnapshot(TargetKey.ForThing(20)));

    Assert.Equal(
      0,
      index.Rebuild(
        Array.Empty<FakeEntry>(),
        static e => TargetKey.ForThing(e.Group)));
    Assert.Equal(0, index.Count);

    // Repeated empty rebuild/clear stays clean and idempotent.
    Assert.Equal(
      0,
      index.Rebuild(
        Array.Empty<FakeEntry>(),
        static e => TargetKey.ForThing(e.Group)));
    index.Clear();
    Assert.Equal(0, index.Count);
  }

  [Fact]
  public void ConcurrentRebuildNeverExposesEmptyWindowToReaders() {
    var index = new ReservationBucketIndex<FakeEntry>();
    TargetKey persistentKey = TargetKey.ForThing(7);
    var persistent = new FakeEntry(7, 7);
    var source = new[] { persistent, new FakeEntry(8, 8) };
    index.Rebuild(source, static e => TargetKey.ForThing(e.Group));

    Parallel.For(0, 6, worker => {
      if (worker < 2) {
        for (int i = 0; i < 300; i++) {
          index.Rebuild(source, static e => TargetKey.ForThing(e.Group));
        }
      } else {
        for (int i = 0; i < 1000; i++) {
          FakeEntry[] snap = index.GetSnapshot(persistentKey);
          Assert.Single(snap);
          Assert.Same(persistent, snap[0]);
        }
      }
    });
  }

  [Fact]
  public void ConcurrentReadsAndWritesNeverThrowOrCorrupt() {
    var index = new ReservationBucketIndex<FakeEntry>();
    const int writers = 4;
    const int iterations = 250;

    Parallel.For(0, writers + 2, worker => {
      if (worker < writers) {
        for (int i = 0; i < iterations; i++) {
          TargetKey key = TargetKey.ForThing(i % 16);
          var entry = new FakeEntry(i, worker);
          index.Add(key, entry);
          if ((i & 1) == 0) {
            index.Remove(key, entry);
          }
        }
      } else {
        for (int i = 0; i < iterations * 2; i++) {
          TargetKey key = TargetKey.ForThing(i % 16);
          FakeEntry[] snap = index.GetSnapshot(key);
          for (int j = 0; j < snap.Length; j++) {
            Assert.NotNull(snap[j]);
          }
        }
      }
    });

    Assert.True(index.Count >= 0);
  }
}
