using System.Text;
using PerformanceEnhancer.Core.Caches;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Pools;
using PerformanceEnhancer.Core.Settings;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class CompatAndManifestTests {
  [Fact]
  public void MissileGirlCompatMatrixMatchesSpec() {
    CompatDecision none = MissileGirlState.NotInstalled.ResolveGagarin();
    Assert.Equal(CompatStatus.Active, none.Status);
    Assert.True(none.ShouldApply);

    var mg = new MissileGirlState(
      IsInstalled: true,
      BeautyPatchActive: true,
      ProtonActive: true,
      GagarinActive: true);

    CompatDecision beauty = mg.ResolveSupersede(
      mg.BeautyPatchActive, "beauty patch");
    Assert.Equal(CompatStatus.YieldedToMissileGirl, beauty.Status);
    Assert.False(beauty.ShouldApply);

    CompatDecision protonYield = mg.ResolveProton(preferPe: false);
    Assert.Equal(CompatStatus.YieldedToMissileGirl, protonYield.Status);

    CompatDecision protonOverride = mg.ResolveProton(preferPe: true);
    Assert.Equal(
      CompatStatus.SupersededAdviseDisableMg, protonOverride.Status);
    Assert.True(protonOverride.ShouldApply);

    CompatDecision gagarin = mg.ResolveGagarin();
    Assert.Equal(CompatStatus.YieldedToMissileGirl, gagarin.Status);
  }

  [Fact]
  public void XmlCacheManifestIsDeterministicAndAtomic() {
    string longEntry = new('x', 1024);
    string h1 = XmlCacheManifest.ComputeDigest(
      "1.7.0", new[] { "modA:1.0", "file.xml:10:99", longEntry });
    string h2 = XmlCacheManifest.ComputeDigest(
      "1.7.0", new[] { "modA:1.0", "file.xml:10:99", longEntry });
    string h3 = XmlCacheManifest.ComputeDigest(
      "1.7.0", new[] { "modA:1.0", "file.xml:11:99", longEntry });

    Assert.Equal(h1, h2);
    Assert.NotEqual(h1, h3);

    string tempDir = Path.Combine(
      Path.GetTempPath(), $"pe_test_{Guid.NewGuid():N}");
    string target = Path.Combine(tempDir, "cache.bin");
    try {
      XmlCacheManifest.WriteAtomic(target, Encoding.UTF8.GetBytes("v1"));
      Assert.Equal("v1", File.ReadAllText(target));
      XmlCacheManifest.WriteAtomic(target, Encoding.UTF8.GetBytes("v2"));
      Assert.Equal("v2", File.ReadAllText(target));
    } finally {
      if (Directory.Exists(tempDir)) {
        Directory.Delete(tempDir, recursive: true);
      }
    }
  }

  [Fact]
  public void SettingsDefaultsAndThreadStaticListsWork() {
    Assert.Equal(1, SettingsDefaults.ClampAlertInterval(0));
    Assert.Equal(240, SettingsDefaults.ClampAlertInterval(999));
    Assert.Equal(30, SettingsDefaults.ClampAlertInterval(30));

    int maxCores = SettingsDefaults.MaxParallelPawnTickCores;
    Assert.True(maxCores >= SettingsDefaults.MinParallelPawnTickCores);
    Assert.InRange(
      SettingsDefaults.DefaultParallelPawnTickCores,
      SettingsDefaults.MinParallelPawnTickCores,
      maxCores);
    Assert.Equal(1, SettingsDefaults.ClampParallelPawnTickCores(0));
    Assert.Equal(1, SettingsDefaults.ClampParallelPawnTickCores(-4, 8));
    Assert.Equal(4, SettingsDefaults.ClampParallelPawnTickCores(4, 8));
    Assert.Equal(8, SettingsDefaults.ClampParallelPawnTickCores(16, 8));
    Assert.Equal(1, SettingsDefaults.ClampParallelPawnTickCores(4, 0));
    Assert.Equal(
      maxCores, SettingsDefaults.ClampParallelPawnTickCores(maxCores + 10));

    List<int> list = ThreadStaticLists<int>.Rent();
    list.Add(1);
    list.Add(2);
    List<int> nested = ThreadStaticLists<int>.Rent();
    Assert.NotSame(list, nested);
    nested.Add(99);
    ThreadStaticLists<int>.Return(nested);
    ThreadStaticLists<int>.Return(list);

    List<int> reused = ThreadStaticLists<int>.Rent();
    Assert.Empty(reused);
    ThreadStaticLists<int>.Return(reused);
  }
}
