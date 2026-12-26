using System;
using System.Collections.Generic;
using System.Reflection;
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
/// BFS/region work in <see cref="Reachability.CanReach"/> and
/// <see cref="WorkGiver_DoBill"/> ingredient search without altering
/// vanilla job or reachability semantics.
/// </summary>
public sealed class WorkSearchReorderModule : IPatchModule {
  public const string ModuleId = "OPT-TPS-05";

  private static AccessTools.FieldRef<Reachability, Map>? _mapRef;
  private static bool _active;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableWorkSearchReorder);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableWorkSearchReorder;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _mapRef = AccessTools.FieldRefAccess<Reachability, Map>("map");
    int count = 0;

    MethodInfo canReach = AccessTools.Method(
      typeof(Reachability),
      nameof(Reachability.CanReach),
      new[] {
        typeof(IntVec3),
        typeof(LocalTargetInfo),
        typeof(PathEndMode),
        typeof(TraverseParms)
      })
      ?? throw new MissingMethodException(
        nameof(Reachability), nameof(Reachability.CanReach));

    harmony.Patch(
      canReach,
      prefix: new HarmonyMethod(
        typeof(WorkSearchReorderModule), nameof(PrefixCanReach)));
    count++;

    MethodInfo? doBillHelper = AccessTools.Method(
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
      });
    if (doBillHelper != null) {
      harmony.Patch(
        doBillHelper,
        prefix: new HarmonyMethod(
          typeof(WorkSearchReorderModule), nameof(PrefixDoBillHelper)));
      count++;
    }

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    // Stateless fast-exit module.
  }

  private static bool PrefixCanReach(
    Reachability __instance,
    IntVec3 start,
    LocalTargetInfo dest,
    ref bool __result) {
    if (!_active) {
      return true;
    }
    if (!dest.IsValid) {
      __result = false;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    Map? map = _mapRef!(__instance);
    if (map == null || !start.InBounds(map) || !dest.Cell.InBounds(map)) {
      __result = false;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    if (dest.HasThing) {
      Thing t = dest.Thing;
      if (t == null || t.Destroyed || !t.Spawned || t.MapHeld != map) {
        __result = false;
        ModuleDiagnostics.RecordHit(ModuleId);
        return false;
      }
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
