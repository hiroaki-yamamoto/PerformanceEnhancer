using PerformanceEnhancer.Core.Parallel;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class VersionedSnapshotSlotTests {
  [Fact]
  public void Current_StartsNull_AndPublishesMatchingVersion() {
    var slot = new VersionedSnapshotSlot<string>();
    Assert.Null(slot.Current);
    Assert.False(slot.HasActiveWriters);

    long version = slot.CaptureVersion();
    Assert.True(version >= 0);
    Assert.True(slot.TryPublish(version, "v1"));
    Assert.Equal("v1", slot.Current);
  }

  [Fact]
  public void TryPublish_RejectsStaleVersionAfterInvalidate() {
    var slot = new VersionedSnapshotSlot<string>();
    long v1 = slot.CaptureVersion();
    Assert.True(slot.TryPublish(v1, "v1"));

    slot.Invalidate();
    Assert.Null(slot.Current);
    Assert.False(slot.TryPublish(v1, "stale"));
    Assert.Null(slot.Current);

    long v2 = slot.CaptureVersion();
    Assert.True(slot.TryPublish(v2, "v2"));
    Assert.Equal("v2", slot.Current);
  }

  [Fact]
  public void NestedWriters_PreventPublishUntilOutermostEnds() {
    var slot = new VersionedSnapshotSlot<string>();
    long before = slot.CaptureVersion();
    Assert.True(slot.TryPublish(before, "initial"));

    slot.BeginWrite();
    Assert.True(slot.HasActiveWriters);
    Assert.Null(slot.Current);
    Assert.Equal(-1L, slot.CaptureVersion());
    Assert.False(slot.TryPublish(before, "stale"));

    slot.BeginWrite();
    slot.EndWrite();
    Assert.True(slot.HasActiveWriters);
    Assert.Equal(-1L, slot.CaptureVersion());

    slot.EndWrite();
    Assert.False(slot.HasActiveWriters);
    long after = slot.CaptureVersion();
    Assert.True(after >= 0);
    Assert.True(slot.TryPublish(after, "fresh"));
    Assert.Equal("fresh", slot.Current);
  }

  [Fact]
  public async Task ConcurrentReadersAndWriters_NeverPublishStaleSnapshot() {
    var slot = new VersionedSnapshotSlot<int[]>();
    int state = 0;
    using var rw = new ReaderWriterLockSlim(
      LockRecursionPolicy.SupportsRecursion);
    const int iterations = 2000;
    int violations = 0;

    Task writer = Task.Run(() => {
      for (int i = 1; i <= iterations; i++) {
        rw.EnterWriteLock();
        slot.BeginWrite();
        try {
          Volatile.Write(ref state, i);
        } finally {
          slot.EndWrite();
          rw.ExitWriteLock();
        }
      }
    });

    Task[] readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() => {
      int maxSeen = 0;
      while (!writer.IsCompleted || slot.Current == null) {
        int[]? snap = slot.Current;
        if (snap == null) {
          rw.EnterReadLock();
          try {
            long ver = slot.CaptureVersion();
            int val = Volatile.Read(ref state);
            snap = new[] { val };
            slot.TryPublish(ver, snap);
          } finally {
            rw.ExitReadLock();
          }
        }
        int observed = snap[0];
        if (observed < maxSeen) {
          Interlocked.Increment(ref violations);
        } else {
          maxSeen = observed;
        }
        if (observed == iterations && writer.IsCompleted) {
          break;
        }
      }
    })).ToArray();

    await Task.WhenAll(readers.Prepend(writer).ToArray());
    Assert.Equal(0, violations);
    Assert.Equal(iterations, Volatile.Read(ref state));
  }
}
