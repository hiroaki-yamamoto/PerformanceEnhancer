using PerformanceEnhancer.Core.Caches;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Core.Lifecycle;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class SnapshotAndLruTests {
  [Fact]
  public void SnapshotSlotRejectsOlderVersions() {
    var slot = new SnapshotSlot<string>();
    slot.Set(2, "v2");
    slot.Set(1, "v1");

    Assert.True(slot.TryGet(2, out string? v2));
    Assert.Equal("v2", v2);
    Assert.False(slot.TryGet(1, out _));

    slot.Clear();
    Assert.False(slot.TryGet(2, out _));
  }

  [Fact]
  public void BoundedLruEvictsLeastRecentlyUsedAndReusesNodes() {
    var cache = new BoundedLruCache<string, int>(2);
    cache.Set("a", 1);
    cache.Set("b", 2);
    Assert.True(cache.TryGet("a", out int va));
    Assert.Equal(1, va);

    cache.Set("c", 3); // evicts "b" and reuses node
    Assert.False(cache.TryGet("b", out _));
    Assert.True(cache.TryGet("a", out _));
    Assert.True(cache.TryGet("c", out int vc));
    Assert.Equal(3, vc);
    Assert.Equal(2, cache.Count);

    cache.Set("a", 10); // update existing key promotes to MRU
    cache.Set("d", 4);  // evicts "c"
    Assert.False(cache.TryGet("c", out _));
    Assert.True(cache.TryGet("a", out int updatedA));
    Assert.Equal(10, updatedA);
    Assert.True(cache.TryGet("d", out int vd));
    Assert.Equal(4, vd);

    cache.Clear();
    Assert.Equal(0, cache.Count);
    Assert.False(cache.TryGet("a", out _));
    cache.Set("e", 5);
    Assert.True(cache.TryGet("e", out int ve));
    Assert.Equal(5, ve);
  }

  [Fact]
  public void BoundedLruHandlesCapacityOneAndDynamicGrowth() {
    var single = new BoundedLruCache<int, int>(1);
    single.Set(1, 10);
    Assert.True(single.TryGet(1, out int v1));
    Assert.Equal(10, v1);
    single.Set(2, 20);
    Assert.False(single.TryGet(1, out _));
    Assert.True(single.TryGet(2, out int v2));
    Assert.Equal(20, v2);

    // Exceeds initial backing array capacity (32) to verify dynamic resize.
    var growing = new BoundedLruCache<int, int>(100);
    for (int i = 0; i < 120; i++) {
      growing.Set(i, i * 3);
    }
    Assert.Equal(100, growing.Count);
    Assert.False(growing.TryGet(0, out _));
    Assert.False(growing.TryGet(19, out _));
    Assert.True(growing.TryGet(20, out int v20));
    Assert.Equal(60, v20);
    Assert.True(growing.TryGet(119, out int v119));
    Assert.Equal(357, v119);
  }

  [Fact]
  public void BoundedLruUpdatesExistingKeyBeforeCapacityAndValidatesArgs() {
    Assert.Throws<ArgumentOutOfRangeException>(
      () => new BoundedLruCache<int, int>(0));

    var cache = new BoundedLruCache<string, int>(3);
    cache.Set("a", 1);
    cache.Set("b", 2);
    cache.Set("a", 10); // update while Count < Capacity promotes "a"
    Assert.Equal(2, cache.Count);

    cache.Set("c", 3);
    cache.Set("d", 4); // evicts LRU ("b"), keeping "a", "c", "d"
    Assert.False(cache.TryGet("b", out _));
    Assert.True(cache.TryGet("a", out int va));
    Assert.Equal(10, va);
    Assert.True(cache.TryGet("c", out int vc));
    Assert.Equal(3, vc);
    Assert.True(cache.TryGet("d", out int vd));
    Assert.Equal(4, vd);
  }

  [Fact]
  public void BoundedLruIsThreadSafe() {
    var cache = new BoundedLruCache<int, int>(64);
    Parallel.For(0, 8, worker => {
      for (int i = 0; i < 500; i++) {
        int k = (worker * 17 + i) % 128;
        cache.Set(k, k * 2);
        if (cache.TryGet(k, out int val)) {
          Assert.Equal(k * 2, val);
        }
      }
    });
    Assert.InRange(cache.Count, 1, 64);
  }

  [Fact]
  public void GenerationCounterAndDiagnosticsBehaveCorrectly() {
    var gen = new GenerationCounter();
    long initial = gen.Current;
    Assert.Equal(initial + 1, gen.Advance());

    ModuleDiagnostics.Reset();
    ModuleDiagnostics.Enabled = false;
    ModuleDiagnostics.RecordHit("M1");
    Assert.Empty(ModuleDiagnostics.Snapshot());

    ModuleDiagnostics.Enabled = true;
    try {
      ModuleDiagnostics.RecordHit("M1");
      ModuleDiagnostics.RecordMiss("M1");
      ModuleDiagnostics.ModuleSnapshot[] snap = ModuleDiagnostics.Snapshot();
      Assert.Single(snap);
      Assert.Equal(1, snap[0].Hits);
      Assert.Equal(1, snap[0].Misses);
    } finally {
      ModuleDiagnostics.Enabled = false;
      ModuleDiagnostics.Reset();
    }
  }
}
