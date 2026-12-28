using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class ThoughtMemoryCowTests {
  private sealed class MemoryItem {
    public readonly int Id;

    public MemoryItem(int id) {
      Id = id;
    }

    public int MoodOffset() => Id + 1;
  }

  private sealed class MemoryHolder {
    public List<MemoryItem> Memories = new();
  }

  [Fact]
  public async Task CowMemoryAddRemoveNeverExposesNullOrOutOfRangeToReaders() {
    var holder = new MemoryHolder();
    var writeLock = new Lock();
    int stop = 0;
    int nullReads = 0;
    int oobReads = 0;
    long readIterations = 0;

    Task[] writers = new Task[2];
    for (int w = 0; w < writers.Length; w++) {
      int writerId = w;
      writers[w] = Task.Run(() => {
        var owned = new List<MemoryItem>();
        for (int i = 0; i < 4000; i++) {
          writeLock.Enter();
          try {
            if (owned.Count < 16 || (i & 1) == 0) {
              var item = new MemoryItem((writerId * 10000) + i);
              List<MemoryItem> cur = Volatile.Read(ref holder.Memories);
              var next = new List<MemoryItem>(cur.Count + 1);
              next.AddRange(cur);
              next.Add(item);
              Volatile.Write(ref holder.Memories, next);
              owned.Add(item);
            } else {
              MemoryItem target = owned[0];
              owned.RemoveAt(0);
              List<MemoryItem> cur = Volatile.Read(ref holder.Memories);
              int idx = cur.IndexOf(target);
              if (idx >= 0) {
                var next = new List<MemoryItem>(
                  cur.Count > 1 ? cur.Count - 1 : 0);
                for (int j = 0; j < cur.Count; j++) {
                  if (j != idx) {
                    next.Add(cur[j]);
                  }
                }
                Volatile.Write(ref holder.Memories, next);
              }
            }
          } finally {
            writeLock.Exit();
          }
        }
      });
    }

    Task[] readers = new Task[6];
    for (int r = 0; r < readers.Length; r++) {
      readers[r] = Task.Run(() => {
        while (Volatile.Read(ref stop) == 0) {
          List<MemoryItem> snapshot = Volatile.Read(ref holder.Memories);
          try {
            int count = snapshot.Count;
            for (int i = 0; i < count; i++) {
              MemoryItem item = snapshot[i];
              if (item == null) {
                Interlocked.Increment(ref nullReads);
              } else {
                _ = item.MoodOffset();
              }
            }
          } catch (ArgumentOutOfRangeException) {
            Interlocked.Increment(ref oobReads);
          }
          Interlocked.Increment(ref readIterations);
        }
      });
    }

    await Task.WhenAll(writers);
    Volatile.Write(ref stop, 1);
    await Task.WhenAll(readers);

    Assert.Equal(0, nullReads);
    Assert.Equal(0, oobReads);
    Assert.True(Volatile.Read(ref readIterations) > 0);
  }

  [Fact]
  public void CowSnapshotRemainsStableAfterAddAndRemove() {
    var first = new MemoryItem(1);
    var second = new MemoryItem(2);
    var third = new MemoryItem(3);
    var holder = new MemoryHolder {
      Memories = new List<MemoryItem> { first, second }
    };

    List<MemoryItem> before = Volatile.Read(ref holder.Memories);
    var afterAdd = new List<MemoryItem>(before.Count + 1);
    afterAdd.AddRange(before);
    afterAdd.Add(third);
    Volatile.Write(ref holder.Memories, afterAdd);

    Assert.Equal(2, before.Count);
    Assert.Equal(3, holder.Memories.Count);

    var afterRemove = new List<MemoryItem>(afterAdd.Count - 1);
    for (int i = 0; i < afterAdd.Count; i++) {
      if (afterAdd[i] != second) {
        afterRemove.Add(afterAdd[i]);
      }
    }
    Volatile.Write(ref holder.Memories, afterRemove);

    Assert.Equal(2, before.Count);
    Assert.Equal(new[] { first, second }, before);
    Assert.Equal(new[] { first, third }, holder.Memories);
  }

  [Fact]
  public async Task LeafLockBatchRemovalAndAddsNeverLoseUpdates() {
    var holder = new MemoryHolder();
    var leafLock = new Lock();
    int added = 0;
    int removed = 0;

    Task[] writers = new Task[4];
    for (int w = 0; w < writers.Length; w++) {
      int group = w;
      writers[w] = Task.Run(() => {
        for (int i = 0; i < 1500; i++) {
          if ((i & 3) == 0) {
            // Simulate wait-free scan followed by single-pass batch removal.
            List<MemoryItem> snap = Volatile.Read(ref holder.Memories);
            bool any = false;
            for (int j = 0; j < snap.Count; j++) {
              if (snap[j].Id % 4 == group) {
                any = true;
                break;
              }
            }
            if (!any) {
              continue;
            }
            leafLock.Enter();
            try {
              List<MemoryItem> cur = Volatile.Read(ref holder.Memories);
              List<MemoryItem>? next = null;
              int localRemoved = 0;
              for (int j = 0; j < cur.Count; j++) {
                MemoryItem item = cur[j];
                if (item.Id % 4 == group) {
                  if (next == null) {
                    next = new List<MemoryItem>(cur.Count - 1);
                    for (int k = 0; k < j; k++) {
                      next.Add(cur[k]);
                    }
                  }
                  localRemoved++;
                } else {
                  next?.Add(item);
                }
              }
              if (next != null) {
                Volatile.Write(ref holder.Memories, next);
                Interlocked.Add(ref removed, localRemoved);
              }
            } finally {
              leafLock.Exit();
            }
          } else {
            var item = new MemoryItem((i * 4) + group);
            leafLock.Enter();
            try {
              List<MemoryItem> cur = Volatile.Read(ref holder.Memories);
              var next = new List<MemoryItem>(cur.Count + 1);
              next.AddRange(cur);
              next.Add(item);
              Volatile.Write(ref holder.Memories, next);
              Interlocked.Increment(ref added);
            } finally {
              leafLock.Exit();
            }
          }
        }
      });
    }

    await Task.WhenAll(writers);
    Assert.Equal(added - removed, Volatile.Read(ref holder.Memories).Count);
  }
}
