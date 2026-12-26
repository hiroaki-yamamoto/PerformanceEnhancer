using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using PerformanceEnhancer.Core.Caches;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Settings;
using RimWorld;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// OPT-TPS-10a: Short-circuits
/// <see cref="ListerBuildingsRepairable"/> updates before touching faction
/// dictionaries when a building is not repairable or lacks hit points.
/// Supersedes Missile Girl's repairable patch.
/// </summary>
public sealed class RepairableEarlyExitModule : IPatchModule {
  public const string ModuleId = "OPT-TPS-10a";

  private static bool _active;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableRepairableEarlyExit);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableRepairableEarlyExit;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) =>
    compat.ResolveSupersede(compat.RepairPatchActive, "repairable patch");

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    MethodInfo update = AccessTools.Method(
      typeof(ListerBuildingsRepairable),
      "UpdateBuilding",
      new[] { typeof(Building) })
      ?? throw new MissingMethodException(
        nameof(ListerBuildingsRepairable), "UpdateBuilding");

    harmony.Patch(
      update,
      prefix: new HarmonyMethod(
        typeof(RepairableEarlyExitModule), nameof(PrefixUpdateBuilding)));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, 1);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
  }

  private static bool PrefixUpdateBuilding(Building b) {
    if (!_active || b == null) {
      return true;
    }
    ThingDef? def = b.def;
    if (b.Faction == null ||
        def == null ||
        !def.useHitPoints ||
        def.building == null ||
        !def.building.repairable) {
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }
}

/// <summary>
/// OPT-TPS-10b: Caches immutable biome base-resource presence per map cell
/// for <see cref="CompDeepDrill.CanDrillNow"/>. Supersedes Missile Girl's
/// deep drill patch.
/// </summary>
public sealed class DeepDrillFastPathModule : IPatchModule {
  public const string ModuleId = "OPT-TPS-10b";

  private static readonly ConditionalWeakTable<Map,
    ConcurrentDictionary<int, bool>> BaseResourceCache = new();
  private static AccessTools.FieldRef<CompDeepDrill, CompPowerTrader>?
    _powerRef;
  private static bool _active;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableDeepDrillFastPath);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableDeepDrillFastPath;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) =>
    compat.ResolveSupersede(compat.DeepDrillPatchActive, "deep drill patch");

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _powerRef = AccessTools.FieldRefAccess<CompDeepDrill, CompPowerTrader>(
      "powerComp");

    MethodInfo canDrill = AccessTools.Method(
      typeof(CompDeepDrill),
      nameof(CompDeepDrill.CanDrillNow),
      Type.EmptyTypes)
      ?? throw new MissingMethodException(
        nameof(CompDeepDrill), nameof(CompDeepDrill.CanDrillNow));

    harmony.Patch(
      canDrill,
      prefix: new HarmonyMethod(
        typeof(DeepDrillFastPathModule), nameof(PrefixCanDrillNow)));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, 1);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    BaseResourceCache.Clear();
  }

  private static bool PrefixCanDrillNow(
    CompDeepDrill __instance,
    ref bool __result) {
    if (!_active || __instance?.parent == null) {
      return true;
    }
    CompPowerTrader? power = _powerRef!(__instance);
    if (power != null && !power.PowerOn) {
      __result = false;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    Map? map = __instance.parent.Map;
    if (map == null) {
      return true;
    }
    IntVec3 pos = __instance.parent.Position;
    int idx = map.cellIndices.CellToIndex(pos);
    ConcurrentDictionary<int, bool> mapCache =
      BaseResourceCache.GetOrCreateValue(map);
    if (!mapCache.TryGetValue(idx, out bool hasBase)) {
      hasBase = DeepDrillUtility.GetBaseResource(map, pos) != null;
      mapCache[idx] = hasBase;
      ModuleDiagnostics.RecordMiss(ModuleId);
    } else {
      ModuleDiagnostics.RecordHit(ModuleId);
    }
    __result = hasBase || __instance.ValuableResourcesPresent();
    return false;
  }
}

/// <summary>
/// OPT-TPS-10c: Caches hungry baby and patient lists once per simulation tick
/// per map using immutable <see cref="SnapshotSlot{TSnapshot}"/> snapshots.
/// </summary>
public sealed class HungryPawnTickCacheModule : IPatchModule {
  public const string ModuleId = "OPT-TPS-10c";

  private static readonly ConditionalWeakTable<Map, SnapshotSlot<Thing[]>>
    BabyCache = new();
  private static readonly ConditionalWeakTable<Map, SnapshotSlot<Thing[]>>
    PatientCache = new();
  private static bool _active;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableHungryPawnTickCache);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableHungryPawnTickCache;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    int count = 0;
    MethodInfo? baby = AccessTools.Method(
      typeof(WorkGiver_FeedBabyManually),
      nameof(WorkGiver_FeedBabyManually.PotentialWorkThingsGlobal),
      new[] { typeof(Pawn) });
    if (baby != null) {
      harmony.Patch(
        baby,
        prefix: new HarmonyMethod(
          typeof(HungryPawnTickCacheModule), nameof(PrefixBaby)),
        postfix: new HarmonyMethod(
          typeof(HungryPawnTickCacheModule), nameof(PostfixBaby)));
      count++;
    }
    MethodInfo? patient = AccessTools.Method(
      typeof(WorkGiver_FeedPatient),
      nameof(WorkGiver_FeedPatient.PotentialWorkThingsGlobal),
      new[] { typeof(Pawn) });
    if (patient != null) {
      harmony.Patch(
        patient,
        prefix: new HarmonyMethod(
          typeof(HungryPawnTickCacheModule), nameof(PrefixPatient)),
        postfix: new HarmonyMethod(
          typeof(HungryPawnTickCacheModule), nameof(PostfixPatient)));
      count++;
    }
    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    BabyCache.Clear();
    PatientCache.Clear();
  }

  private static bool PrefixBaby(
    Pawn pawn,
    ref IEnumerable<Thing>? __result,
    ref bool __state) =>
    TryGetCached(BabyCache, pawn, ref __result, ref __state);

  private static void PostfixBaby(
    Pawn pawn,
    ref IEnumerable<Thing>? __result,
    bool __state) =>
    StoreCached(BabyCache, pawn, ref __result, __state);

  private static bool PrefixPatient(
    Pawn pawn,
    ref IEnumerable<Thing>? __result,
    ref bool __state) =>
    TryGetCached(PatientCache, pawn, ref __result, ref __state);

  private static void PostfixPatient(
    Pawn pawn,
    ref IEnumerable<Thing>? __result,
    bool __state) =>
    StoreCached(PatientCache, pawn, ref __result, __state);

  private static bool TryGetCached(
    ConditionalWeakTable<Map, SnapshotSlot<Thing[]>> table,
    Pawn pawn,
    ref IEnumerable<Thing>? result,
    ref bool shouldStore) {
    Map? map = pawn?.Map;
    if (!_active || map == null) {
      shouldStore = false;
      return true;
    }
    int tick = Find.TickManager?.TicksGame ?? 0;
    SnapshotSlot<Thing[]> slot = table.GetOrCreateValue(map);
    if (slot.TryGet(tick, out Thing[]? snap) && snap != null) {
      result = snap;
      shouldStore = false;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    shouldStore = true;
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }

  private static void StoreCached(
    ConditionalWeakTable<Map, SnapshotSlot<Thing[]>> table,
    Pawn pawn,
    ref IEnumerable<Thing>? result,
    bool shouldStore) {
    if (!shouldStore || pawn?.Map == null || result == null) {
      return;
    }
    var list = new List<Thing>();
    foreach (Thing t in result) {
      list.Add(t);
    }
    Thing[] snap = list.Count == 0 ? Array.Empty<Thing>() : list.ToArray();
    int tick = Find.TickManager?.TicksGame ?? 0;
    table.GetOrCreateValue(pawn.Map).Set(tick, snap);
    result = snap;
  }
}

/// <summary>
/// OPT-TPS-10d: Placeholder module honoring the independent setting toggle
/// for container pawn caching; awaiting safe holder-ownership hooks in a
/// follow-up release.
/// </summary>
public sealed class ContainerPawnCacheModule : IPatchModule {
  public const string ModuleId = "OPT-TPS-10d";

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableContainerPawnCache);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableContainerPawnCache;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _ = harmony;
    return PatchApplyResult.Succeeded(
      this,
      new CompatDecision(
        CompatStatus.Active,
        "Reserved hook: no risky patches injected in this phase."),
      0);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
  }
}

/// <summary>
/// OPT-TPS-10e: Placeholder module honoring the independent setting toggle
/// for faction animal/mech sub-lists; awaiting safe faction lifecycle hooks.
/// </summary>
public sealed class FactionPawnTypeCacheModule : IPatchModule {
  public const string ModuleId = "OPT-TPS-10e";

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableFactionPawnTypeCache);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableFactionPawnTypeCache;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _ = harmony;
    return PatchApplyResult.Succeeded(
      this,
      new CompatDecision(
        CompatStatus.Active,
        "Reserved hook: no risky patches injected in this phase."),
      0);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
  }
}

/// <summary>
/// OPT-TPS-10f: Audited hot-path diagnostic formatting in
/// <see cref="TickList.Tick"/>. In RimWorld 1.7.5041 those handlers reside
/// inside exception blocks, so no high-frequency Prefix overhead is added.
/// </summary>
public sealed class HotPathDiagnosticGuardsModule : IPatchModule {
  public const string ModuleId = "OPT-TPS-10f";

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableHotPathDiagnosticGuards);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableHotPathDiagnosticGuards;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _ = harmony;
    return PatchApplyResult.Succeeded(
      this,
      new CompatDecision(
        CompatStatus.Active,
        "Audited: 1.7.5041 TickList formatting is exception-guarded."),
      0);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
  }
}
