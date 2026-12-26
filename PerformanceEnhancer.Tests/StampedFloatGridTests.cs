using PerformanceEnhancer.Core.Caches;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class StampedFloatGridTests {
  [Fact]
  public void HitInvalidationTtlAndStaleWriteRejectionWork() {
    Assert.Throws<ArgumentOutOfRangeException>(() => new StampedFloatGrid(-1));

    var grid = new StampedFloatGrid(16);
    Assert.False(grid.TryGet(5, 100, 1024, out _));

    Assert.True(grid.TryCaptureVersion(5, out int cv, out int gv));
    grid.SetIfCurrent(5, 3.5f, 100, cv, gv);
    Assert.True(grid.TryGet(5, 100, 1024, out float v));
    Assert.Equal(3.5f, v);

    // Within TTL still hits
    Assert.True(grid.TryGet(5, 1124, 1024, out v));
    Assert.Equal(3.5f, v);

    // Past TTL misses
    Assert.False(grid.TryGet(5, 1125, 1024, out _));
    // Negative TTL never hits
    Assert.False(grid.TryGet(5, 100, -1, out _));

    // Invalidate cell drops entry and rejects stale writeback
    Assert.True(grid.TryCaptureVersion(5, out int staleCv, out int staleGv));
    grid.InvalidateCell(5);
    grid.SetIfCurrent(5, 9.0f, 200, staleCv, staleGv);
    Assert.False(grid.TryGet(5, 200, 1024, out _));

    // Fresh capture succeeds
    Assert.True(grid.TryCaptureVersion(5, out cv, out gv));
    grid.SetIfCurrent(5, 7.25f, 200, cv, gv);
    Assert.True(grid.TryGet(5, 200, 1024, out v));
    Assert.Equal(7.25f, v);

    // Global invalidation clears all
    grid.InvalidateAll();
    Assert.False(grid.TryGet(5, 200, 1024, out _));
  }

  [Fact]
  public void ConcurrentReadersNeverObserveTornValues() {
    var grid = new StampedFloatGrid(32);

    Parallel.For(0, 6, worker => {
      if (worker < 2) {
        for (int i = 0; i < 1000; i++) {
          int idx = i & 31;
          float expected = idx * 10f;
          if (grid.TryCaptureVersion(idx, out int cv, out int gv)) {
            grid.SetIfCurrent(idx, expected, i, cv, gv);
          }
          if ((i & 63) == 0) {
            grid.InvalidateCell(idx);
          }
        }
      } else {
        for (int i = 0; i < 2000; i++) {
          int idx = i & 31;
          if (grid.TryGet(idx, i, 2000, out float actual)) {
            Assert.Equal(idx * 10f, actual);
          }
        }
      }
    });
  }
}
