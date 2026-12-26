using System;
using HarmonyLib;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Parallel;
using PerformanceEnhancer.Settings;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// OPT-TPS-12: Experimental opt-in parallel pawn ticking module (default OFF).
/// Owns the shared <see cref="DeferredCommitQueue"/> barrier queue and checks
/// for incompatible third-party parallel-tick mods before activating.
/// </summary>
public sealed class ParallelPawnTickModule : IPatchModule {
  public const string ModuleId = "OPT-TPS-12";

  /// <summary>
  /// Known RimWorld 1.7 hazard sites requiring isolation prior to enabling
  /// concurrent pawn ticks across arbitrary mod lists.
  /// </summary>
  public static readonly string[] AuditedHazardSites = new[] {
    "ThingOwnerUtility",
    "ReservationManager",
    "RegionListersUpdater",
    "SituationalThoughtHandler",
    "MapPawns",
    "DesignationManager",
    "MapDrawer",
    "WealthWatcher",
    "MemoryThoughtHandler",
    "PawnRenderTree"
  };

  /// <summary>
  /// Shared main-thread commit queue drained after parallel barriers.
  /// </summary>
  public static DeferredCommitQueue CommitQueue { get; } = new();

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableParallelPawnTicks);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableParallelPawnTicks;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) {
    if (compat.IsInstalled && compat.SoyuzActive) {
      return new CompatDecision(
        CompatStatus.YieldedToMissileGirl,
        "Incompatible with Missile Girl Soyuz time dilation.");
    }
    return CompatDecision.Active;
  }

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _ = harmony;
    _ = settings;

    if (HasIncompatibleParallelMod()) {
      return PatchApplyResult.Skipped(
        this,
        new CompatDecision(
          CompatStatus.YieldedToMissileGirl,
          "Another parallel-tick mod is active; PE stays inactive."));
    }

    // Full concurrent Pawn.Tick dispatch remains gated until all 10 hazard
    // sites pass multi-hour soak tests on live 1.7.5041 colonies.
    return PatchApplyResult.Succeeded(
      this,
      new CompatDecision(
        CompatStatus.Active,
        "Opt-in barrier infrastructure ready (guarded safe mode)."),
      0);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    CommitQueue.Clear();
  }

  /// <summary>
  /// Drains deferred main-thread actions queued during a parallel phase.
  /// </summary>
  public static void DrainDeferredActions() {
    CommitQueue.DrainAll(static ex =>
      Log.Error($"[PerformanceEnhancer] Deferred tick error: {ex}"));
  }

  private static bool HasIncompatibleParallelMod() {
    try {
      return ModsConfig.IsActive("rwmt.rimthreaded") ||
        ModsConfig.IsActive("overclock.performance");
    } catch {
      return false;
    }
  }
}
