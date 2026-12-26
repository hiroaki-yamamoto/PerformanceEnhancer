using HarmonyLib;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Parallel;
using PerformanceEnhancer.Core.Settings;
using PerformanceEnhancer.Settings;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// OPT-TPS-12: Experimental opt-in parallel pawn ticking module (default OFF).
/// Owns the shared <see cref="DeferredCommitQueue"/> barrier queue and checks
/// for incompatible third-party parallel-tick mods before activating.
/// </summary>
public sealed class ParallelPawnTickModule : PatchModuleBase {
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

  private static int _maxDegreeOfParallelism =
    SettingsDefaults.DefaultParallelPawnTickCores;

  /// <summary>
  /// Maximum number of CPU cores configured for parallel pawn ticks.
  /// Thread-safe for lock-free reads from worker dispatch code.
  /// </summary>
  public static int MaxDegreeOfParallelism =>
    Volatile.Read(ref _maxDegreeOfParallelism);

  /// <summary>
  /// Updates the configured CPU core count atomically after clamping it to
  /// this machine's supported range.
  /// </summary>
  /// <param name="cores">Requested number of CPU cores.</param>
  public static void SetMaxDegreeOfParallelism(int cores) {
    int clamped = SettingsDefaults.ClampParallelPawnTickCores(cores);
    Volatile.Write(ref _maxDegreeOfParallelism, clamped);
  }

  /// <summary>Initializes the OPT-TPS-12 module descriptor.</summary>
  public ParallelPawnTickModule()
    : base(ModuleId, nameof(OptimizationSettings.EnableParallelPawnTicks)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableParallelPawnTicks;

  /// <inheritdoc />
  public override CompatDecision ResolveCompat(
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
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _ = harmony;
    SetMaxDegreeOfParallelism(settings.ParallelPawnTickCores);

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
        "Opt-in barrier infrastructure ready " +
        $"(guarded safe mode, {MaxDegreeOfParallelism} cores)."),
      0);
  }

  /// <inheritdoc />
  public override void OnWorldOrMapReset() {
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
