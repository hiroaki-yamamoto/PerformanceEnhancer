using HarmonyLib;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Settings;
using RimWorld;
using Verse;
using Verse.AI;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// OPT-TPS-05: Adds zero-allocation fast-exit validation ahead of expensive
/// BFS/region work in <c>Reachability.CanReach</c> (4-parameter overload) and
/// <see cref="WorkGiver_DoBill"/> ingredient search without altering vanilla
/// job or reachability semantics.
/// </summary>
public sealed class WorkSearchReorderModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-05";

  private static AccessTools.FieldRef<Reachability, Map>? _mapRef;
  private static volatile bool _active;

  /// <summary>Initializes the OPT-TPS-05 module descriptor.</summary>
  public WorkSearchReorderModule()
    : base(ModuleId, nameof(OptimizationSettings.EnableWorkSearchReorder)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableWorkSearchReorder;

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _mapRef = AccessTools.FieldRefAccess<Reachability, Map>("map");
    Type patch = typeof(WorkSearchReorderModule);
    int count = 0;

    count += HarmonyPatchHelper.PatchRequired(
      harmony,
      typeof(Reachability),
      nameof(Reachability.CanReach),
      new[] {
        typeof(IntVec3),
        typeof(LocalTargetInfo),
        typeof(PathEndMode),
        typeof(TraverseParms)
      },
      patch,
      prefix: nameof(PrefixCanReach));

    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(WorkGiver_DoBill),
      "TryFindBestIngredientsHelper",
      new[] {
        typeof(Predicate<Thing>),
        typeof(Predicate<List<Thing>>),
        typeof(List<IngredientCount>),
        typeof(Pawn),
        typeof(Thing),
        typeof(List<ThingCount>),
        typeof(float)
      },
      patch,
      prefix: nameof(PrefixDoBillHelper));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  private static bool PrefixCanReach(
    Reachability __instance,
    IntVec3 start,
    LocalTargetInfo dest,
    PathEndMode peMode,
    TraverseParms traverseParams,
    ref bool __result) {
    if (!_active) {
      return true;
    }
    Map? map = _mapRef!(__instance);
    if (map == null) {
      return true;
    }
    // Preserve vanilla CanReachImmediate precedence before invalid/bounds
    // checks, and never reject unspawned held things whose MapHeld matches.
    Pawn? pawn = traverseParams.pawn;
    if (pawn != null && (!pawn.Spawned || pawn.Map != map)) {
      return true;
    }
    if (ReachabilityImmediate.CanReachImmediate(
        start, dest, map, peMode, pawn)) {
      __result = true;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    if (!dest.IsValid) {
      __result = false;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    if (dest.HasThing && (dest.Thing == null || dest.Thing.MapHeld != map)) {
      __result = false;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    if (!start.InBounds(map) || !dest.Cell.InBounds(map)) {
      __result = false;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }

  private static bool PrefixDoBillHelper(
    List<IngredientCount>? __2,
    Pawn? __3,
    Thing? __4,
    List<ThingCount>? __5,
    ref bool __result) {
    if (!_active) {
      return true;
    }
    if (__3 == null ||
        __4 == null ||
        !__4.Spawned ||
        __3.Map == null ||
        __2 == null ||
        __2.Count == 0) {
      __5?.Clear();
      __result = __2 != null && __2.Count == 0;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }
}
