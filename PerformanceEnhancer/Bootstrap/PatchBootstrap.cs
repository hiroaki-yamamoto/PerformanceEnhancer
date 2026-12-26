using System;
using System.Reflection;
using HarmonyLib;
using PerformanceEnhancer.Compat;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Modules;
using PerformanceEnhancer.Modules.Fps;
using PerformanceEnhancer.Modules.Gc;
using PerformanceEnhancer.Modules.Tps;
using PerformanceEnhancer.Settings;
using Verse;

namespace PerformanceEnhancer.Bootstrap;

/// <summary>
/// Performs guarded startup initialization of Harmony patches and wires
/// map/game lifecycle reset hooks so transient caches never leak references.
/// </summary>
[StaticConstructorOnStartup]
public static class PatchBootstrap {
  public const string HarmonyId = "performanceenhancer.rimworld";

  /// <summary>Global module registry queried by the settings UI.</summary>
  public static PatchModuleRegistry Registry { get; } = new();

  private static Harmony? _harmony;

  static PatchBootstrap() {
    try {
      OptimizationSettings settings = PerformanceEnhancerMod.Settings;
      settings.CaptureBootSnapshot();

      MissileGirlState compat = MissileGirlCompat.DetectOnce();
      _harmony = new Harmony(HarmonyId);

      RegisterModules();
      Registry.ApplyAll(_harmony, settings, compat);
      HookLifecycleResets(_harmony);

      Log.Message(
        "[PerformanceEnhancer] Initialized. " +
        $"MissileGirl={compat.IsInstalled}.");
    } catch (Exception ex) {
      Log.Error(
        $"[PerformanceEnhancer] Fatal bootstrap error: {ex}");
    }
  }

  private static void RegisterModules() {
    // P0: Core TPS
    Registry.Register(new ReservationIndexModule());
    Registry.Register(new BeautyCellCacheModule());
    Registry.Register(new ThoughtIndexModule());
    Registry.Register(new ColonyAggregateCacheModule());
    Registry.Register(new StyleDominanceCacheModule());
    Registry.Register(new WorldPawnIndexModule());
    Registry.Register(new WorkSearchReorderModule());
    Registry.Register(new HaulStorageCacheModule());

    // P1: High TPS & FPS
    Registry.Register(new StatCacheModule());
    Registry.Register(new ComfortTempCacheModule());
    Registry.Register(new RegionUpdateSkipModule());
    Registry.Register(new PathFinderPoolingModule());
    Registry.Register(new SectionLayerUnboxModule());
    Registry.Register(new SectionLayerPoolingModule());
    Registry.Register(new DrawStringGuardModule());

    // P2: Steady Wins
    Registry.Register(new RepairableEarlyExitModule());
    Registry.Register(new DeepDrillFastPathModule());
    Registry.Register(new HungryPawnTickCacheModule());
    Registry.Register(new ContainerPawnCacheModule());
    Registry.Register(new FactionPawnTypeCacheModule());
    Registry.Register(new HotPathDiagnosticGuardsModule());
    Registry.Register(new AlertThrottlingModule());
    Registry.Register(new ZeroAllocCollectionHelpersModule());
    Registry.Register(new ZeroAllocRadialModule());
    Registry.Register(new TextAndGrammarCacheModule());

    // P3: Startup
    Registry.Register(new XmlLoadCacheModule());

    // P4: Experimental (default OFF)
    Registry.Register(new ParallelPawnTickModule());
  }

  private static void HookLifecycleResets(Harmony harmony) {
    MethodInfo? clearCaches = AccessTools.Method(
      typeof(Game), nameof(Game.ClearCaches));
    if (clearCaches != null) {
      harmony.Patch(
        clearCaches,
        postfix: new HarmonyMethod(
          typeof(PatchBootstrap), nameof(OnReset)));
    }
    MethodInfo? removeMap = AccessTools.Method(
      typeof(Game), nameof(Game.DeinitAndRemoveMap),
      new[] { typeof(Map), typeof(bool) });
    if (removeMap != null) {
      harmony.Patch(
        removeMap,
        postfix: new HarmonyMethod(
          typeof(PatchBootstrap), nameof(OnReset)));
    }
  }

  private static void OnReset() {
    Registry.ResetAllCaches();
  }
}
