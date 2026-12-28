using PerformanceEnhancer.Core.Parallel;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class MechanitorConcurrencyTests {
  private sealed class SyncState {
    public readonly Lock Gate = new();
    public int Version;
  }

  [Fact]
  public async Task ListSnapshotCacheIsolatesDefQueriesUnderConcurrentWrites() {
    var cache = new ListSnapshotCache<(string Def, int Id)>();
    var live = new List<(string Def, int Id)> {
      ("BandNode", 1),
      ("BandNode", 2),
      ("BandNode", 3),
      ("Wall", 10),
    };
    using var rw = new ReaderWriterLockSlim(
      LockRecursionPolicy.SupportsRecursion);
    int stop = 0;

    Task writer = Task.Run(() => {
      for (int i = 0; i < 400; i++) {
        rw.EnterWriteLock();
        try {
          cache.Invalidate();
          if ((i & 1) == 0) {
            live.Add(("Turret", 100 + i));
          } else {
            live.RemoveAll(x => x.Def == "Turret");
          }
          cache.Invalidate();
        } finally {
          rw.ExitWriteLock();
        }
      }
      Volatile.Write(ref stop, 1);
    });

    Task[] readers = new Task[6];
    for (int r = 0; r < readers.Length; r++) {
      bool queryBandNodes = (r & 1) == 0;
      readers[r] = Task.Run(() => {
        while (Volatile.Read(ref stop) == 0) {
          List<(string Def, int Id)> snap;
          rw.EnterReadLock();
          try {
            snap = cache.GetOrCreate(live);
          } finally {
            rw.ExitReadLock();
          }

          string target = queryBandNodes ? "BandNode" : "Wall";
          var matches = new List<(string Def, int Id)>();
          for (int i = 0; i < snap.Count; i++) {
            if (snap[i].Def == target) {
              matches.Add(snap[i]);
            }
          }
          Assert.Equal(queryBandNodes ? 3 : 1, matches.Count);
        }
      });
    }

    await Task.WhenAll(readers.Prepend(writer));
  }

  [Fact]
  public async Task CopyOnWriteControlledPawnsNeverExposesTransientEmptyList() {
    var state = new SyncState();
    var assigned = new List<string> { "mech-1", "mech-2", "mech-3", "mech-4" };
    List<string> controlled = new(assigned);
    int stop = 0;
    int emptyReads = 0;
    int tornReads = 0;

    Task[] writers = new Task[3];
    for (int w = 0; w < writers.Length; w++) {
      writers[w] = Task.Run(() => {
        for (int iter = 0; iter < 300; iter++) {
          for (int attempt = 0; attempt < 4; attempt++) {
            int startVer;
            List<string> copy;
            state.Gate.Enter();
            try {
              startVer = state.Version;
              copy = new List<string>(assigned);
            } finally {
              state.Gate.Exit();
            }

            // Simulate stat evaluation outside the per-instance gate.
            var next = new List<string>(copy.Count);
            for (int i = copy.Count - 1; i >= 0; i--) {
              next.Add(copy[i]);
            }

            bool committed = false;
            state.Gate.Enter();
            try {
              if (state.Version == startVer || attempt == 3) {
                state.Version++;
                Volatile.Write(ref controlled, next);
                committed = true;
              }
            } finally {
              state.Gate.Exit();
            }
            if (committed) {
              break;
            }
          }
        }
      });
    }

    Task[] readers = new Task[6];
    for (int r = 0; r < readers.Length; r++) {
      readers[r] = Task.Run(() => {
        while (Volatile.Read(ref stop) == 0) {
          List<string> snap = Volatile.Read(ref controlled);
          if (snap.Count == 0) {
            Interlocked.Increment(ref emptyReads);
          } else if (snap.Count != 4 || !snap.Contains("mech-2")) {
            Interlocked.Increment(ref tornReads);
          }
        }
      });
    }

    await Task.WhenAll(writers);
    Volatile.Write(ref stop, 1);
    await Task.WhenAll(readers);

    Assert.Equal(0, emptyReads);
    Assert.Equal(0, tornReads);
  }

  [Fact]
  public async Task CopyOnWriteDirectRelationsWaitFreeReadersNeverMissEntry() {
    List<(string Def, int Id)> relations = new() {
      ("Overseer", 42),
      ("Spouse", 7),
    };
    var writerGate = new Lock();
    int stop = 0;
    int missingOverseer = 0;

    Task writer = Task.Run(() => {
      for (int i = 0; i < 400; i++) {
        writerGate.Enter();
        try {
          List<(string Def, int Id)> cur = Volatile.Read(ref relations);
          var next = new List<(string Def, int Id)>(cur.Count + 1);
          for (int j = 0; j < cur.Count; j++) {
            if (cur[j].Def != "Bond") {
              next.Add(cur[j]);
            }
          }
          if ((i & 1) == 0) {
            next.Add(("Bond", 100 + i));
          }
          Volatile.Write(ref relations, next);
        } finally {
          writerGate.Exit();
        }
      }
      Volatile.Write(ref stop, 1);
    });

    Task[] readers = new Task[6];
    for (int r = 0; r < readers.Length; r++) {
      readers[r] = Task.Run(() => {
        while (Volatile.Read(ref stop) == 0) {
          List<(string Def, int Id)> snap = Volatile.Read(ref relations);
          bool found = false;
          for (int i = 0; i < snap.Count; i++) {
            if (snap[i].Def == "Overseer" && snap[i].Id == 42) {
              found = true;
              break;
            }
          }
          if (!found) {
            Interlocked.Increment(ref missingOverseer);
          }
        }
      });
    }

    await Task.WhenAll(readers.Prepend(writer));
    Assert.Equal(0, missingOverseer);
  }
}
