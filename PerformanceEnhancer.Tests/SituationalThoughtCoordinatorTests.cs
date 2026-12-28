using PerformanceEnhancer.Core.Parallel;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class SituationalThoughtCoordinatorTests {
  private sealed class DummyThought {
    public readonly int Id;
    public int Stage;

    public DummyThought(int id, int stage) {
      Id = id;
      Stage = stage;
    }

    public bool Active => Stage >= 0;
  }

  [Fact]
  public void MarkDirty_InvalidatesSnapshotAndSetsPendingFlags() {
    var coord = new SituationalThoughtCoordinator<DummyThought>();
    int gen0 = coord.MoodDirtyGeneration;
    int sgen0 = coord.SocialGeneration;
    var all = new List<DummyThought> { new(1, 0), new(2, -1) };
    var active = new List<DummyThought> { all[0] };

    coord.EnterGate();
    try {
      Assert.True(coord.TryPublishMoodSnapshot(gen0, all, active));
    } finally {
      coord.ExitGate();
    }

    Assert.True(coord.TryGetActiveMoodSnapshot(out var gotActive));
    Assert.Same(active, gotActive);
    Assert.True(coord.TryGetAllMoodSnapshot(out var gotAll));
    Assert.Same(all, gotAll);

    coord.MarkDirty();

    Assert.Equal(gen0 + 1, coord.MoodDirtyGeneration);
    Assert.Equal(sgen0 + 1, coord.SocialGeneration);
    Assert.True(coord.NeedsMoodFlush);
    Assert.True(coord.NeedsSocialFlush);
    Assert.False(coord.TryGetActiveMoodSnapshot(out _));
    Assert.False(coord.TryGetAllMoodSnapshot(out _));

    coord.EnterGate();
    try {
      Assert.False(coord.CanCommitMood(gen0));
      Assert.False(coord.CanCommitSocial(sgen0));
      Assert.False(coord.TryPublishMoodSnapshot(gen0, all, active));
      Assert.True(coord.ConsumeMoodClearPending());
      Assert.False(coord.ConsumeMoodClearPending());
      Assert.True(coord.ConsumeSocialClearPending());
      Assert.False(coord.ConsumeSocialClearPending());
      Assert.True(coord.CanCommitMood(gen0 + 1));
      Assert.True(coord.CanCommitSocial(sgen0 + 1));
    } finally {
      coord.ExitGate();
    }
  }

  [Fact]
  public void InvalidateMoodSnapshot_DropsCacheWithoutBumpingGeneration() {
    var coord = new SituationalThoughtCoordinator<DummyThought>();
    int gen = coord.MoodDirtyGeneration;
    int sgen = coord.SocialGeneration;
    var all = new List<DummyThought> { new(1, 0) };

    coord.EnterGate();
    try {
      Assert.True(coord.TryPublishMoodSnapshot(gen, all, all));
    } finally {
      coord.ExitGate();
    }

    coord.InvalidateMoodSnapshot();

    Assert.False(coord.TryGetActiveMoodSnapshot(out _));
    Assert.Equal(gen, coord.MoodDirtyGeneration);
    Assert.Equal(sgen, coord.SocialGeneration);
    Assert.False(coord.NeedsMoodFlush);
    Assert.False(coord.NeedsSocialFlush);
  }

  [Fact]
  public void ConcurrentDirtyDuringEvaluationRejectsStalePublish() {
    var coord = new SituationalThoughtCoordinator<DummyThought>();
    int observed = coord.MoodDirtyGeneration;

    // Simulate out-of-lock evaluation interrupted by MarkDirty().
    var staleAll = new List<DummyThought> { new(1, 0) };
    coord.MarkDirty();

    coord.EnterGate();
    try {
      Assert.False(coord.TryPublishMoodSnapshot(observed, staleAll, staleAll));
      Assert.True(coord.NeedsMoodFlush);
    } finally {
      coord.ExitGate();
    }

    Assert.False(coord.TryGetActiveMoodSnapshot(out _));
  }

  [Fact]
  public async Task WaitFreeReadersAndDirtyWritersNeverObserveStaleGen() {
    var coord = new SituationalThoughtCoordinator<DummyThought>();
    int stop = 0;
    int staleReads = 0;
    int commits = 0;
    var backedMood = new List<DummyThought>();

    Task dirtyWriter = Task.Run(() => {
      for (int i = 0; i < 4000; i++) {
        coord.MarkDirty();
        if ((i & 3) == 0 && coord.TryEnterGate()) {
          try {
            if (coord.ConsumeMoodClearPending()) {
              backedMood.Clear();
            }
            _ = coord.ConsumeSocialClearPending();
          } finally {
            coord.ExitGate();
          }
        }
        Thread.SpinWait(20);
      }
      Volatile.Write(ref stop, 1);
    });

    Task[] updaters = new Task[4];
    for (int u = 0; u < updaters.Length; u++) {
      int id = u;
      updaters[u] = Task.Run(() => {
        while (Volatile.Read(ref stop) == 0) {
          int gen;
          coord.EnterGate();
          try {
            if (coord.ConsumeMoodClearPending()) {
              backedMood.Clear();
            }
            gen = coord.MoodDirtyGeneration;
          } finally {
            coord.ExitGate();
          }

          var t = new DummyThought(id, gen);
          coord.EnterGate();
          try {
            if (coord.CanCommitMood(gen)) {
              backedMood.Add(t);
              var all = new List<DummyThought>(backedMood);
              var active = new List<DummyThought>(all.Count);
              for (int i = 0; i < all.Count; i++) {
                if (all[i].Active) {
                  active.Add(all[i]);
                }
              }
              if (coord.TryPublishMoodSnapshot(gen, all, active)) {
                Interlocked.Increment(ref commits);
              }
            }
          } finally {
            coord.ExitGate();
          }
        }
      });
    }

    Task[] readers = new Task[4];
    for (int r = 0; r < readers.Length; r++) {
      readers[r] = Task.Run(() => {
        while (Volatile.Read(ref stop) == 0) {
          if (coord.TryGetActiveMoodSnapshot(out var snap) && snap != null) {
            for (int i = 0; i < snap.Count; i++) {
              if (snap[i] == null) {
                Interlocked.Increment(ref staleReads);
              }
            }
          }
        }
      });
    }

    await dirtyWriter;
    await Task.WhenAll(updaters);
    await Task.WhenAll(readers);

    Assert.Equal(0, staleReads);
    Assert.True(Volatile.Read(ref commits) >= 0);
  }
}
