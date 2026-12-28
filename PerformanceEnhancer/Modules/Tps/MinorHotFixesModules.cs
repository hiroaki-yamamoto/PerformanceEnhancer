using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Caches;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Core.Pools;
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
public sealed class RepairableEarlyExitModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-10a";

  private static volatile bool _active;

  /// <summary>Initializes the OPT-TPS-10a module descriptor.</summary>
  public RepairableEarlyExitModule()
    : base(
      ModuleId,
      nameof(OptimizationSettings.EnableRepairableEarlyExit)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableRepairableEarlyExit;

  /// <inheritdoc />
  public override CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) =>
    compat.ResolveSupersede(compat.RepairPatchActive, "repairable patch");

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    int count = HarmonyPatchHelper.PatchRequired(
      harmony,
      typeof(ListerBuildingsRepairable),
      "UpdateBuilding",
      new[] { typeof(Building) },
      typeof(RepairableEarlyExitModule),
      prefix: nameof(PrefixUpdateBuilding));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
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
public sealed class DeepDrillFastPathModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-10b";

  private static readonly ConditionalWeakTable<Map,
    ConcurrentDictionary<int, bool>> BaseResourceCache = new();
  private static AccessTools.FieldRef<CompDeepDrill, CompPowerTrader>?
    _powerRef;
  private static volatile bool _active;

  /// <summary>Initializes the OPT-TPS-10b module descriptor.</summary>
  public DeepDrillFastPathModule()
    : base(ModuleId, nameof(OptimizationSettings.EnableDeepDrillFastPath)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableDeepDrillFastPath;

  /// <inheritdoc />
  public override CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) =>
    compat.ResolveSupersede(compat.DeepDrillPatchActive, "deep drill patch");

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _powerRef = AccessTools.FieldRefAccess<CompDeepDrill, CompPowerTrader>(
      "powerComp");

    int count = HarmonyPatchHelper.PatchRequired(
      harmony,
      typeof(CompDeepDrill),
      nameof(CompDeepDrill.CanDrillNow),
      Type.EmptyTypes,
      typeof(DeepDrillFastPathModule),
      prefix: nameof(PrefixCanDrillNow));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public override void OnWorldOrMapReset() {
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
    if (!pos.InBounds(map)) {
      return true;
    }
    int idx = map.cellIndices.CellToIndex(pos);
    ConcurrentDictionary<int, bool> mapCache = BaseResourceCache.GetValue(
      map, static _ => new ConcurrentDictionary<int, bool>(2, 16));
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
public sealed class HungryPawnTickCacheModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-10c";

  private readonly record struct TickState(
    bool ShouldStore,
    SnapshotSlot<Thing[]>? Slot,
    int Tick);

  private static readonly ConditionalWeakTable<Map, SnapshotSlot<Thing[]>>
    BabyCache = new();
  private static readonly ConditionalWeakTable<Map, SnapshotSlot<Thing[]>>
    PatientCache = new();
  private static volatile bool _active;

  /// <summary>Initializes the OPT-TPS-10c module descriptor.</summary>
  public HungryPawnTickCacheModule()
    : base(
      ModuleId,
      nameof(OptimizationSettings.EnableHungryPawnTickCache)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableHungryPawnTickCache;

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    Type patch = typeof(HungryPawnTickCacheModule);
    Type[] args = { typeof(Pawn) };
    int count = 0;

    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(WorkGiver_FeedBabyManually),
      nameof(WorkGiver_FeedBabyManually.PotentialWorkThingsGlobal),
      args,
      patch,
      prefix: nameof(PrefixBaby),
      postfix: nameof(PostfixBaby));

    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(WorkGiver_FeedPatient),
      nameof(WorkGiver_FeedPatient.PotentialWorkThingsGlobal),
      args,
      patch,
      prefix: nameof(PrefixPatient),
      postfix: nameof(PostfixPatient));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public override void OnWorldOrMapReset() {
    BabyCache.Clear();
    PatientCache.Clear();
  }

  private static bool PrefixBaby(
    Pawn pawn,
    ref IEnumerable<Thing>? __result,
    ref TickState __state) =>
    TryGetCached(BabyCache, pawn, ref __result, ref __state);

  private static void PostfixBaby(
    ref IEnumerable<Thing>? __result,
    TickState __state) =>
    StoreCached(ref __result, __state);

  private static bool PrefixPatient(
    Pawn pawn,
    ref IEnumerable<Thing>? __result,
    ref TickState __state) =>
    TryGetCached(PatientCache, pawn, ref __result, ref __state);

  private static void PostfixPatient(
    ref IEnumerable<Thing>? __result,
    TickState __state) =>
    StoreCached(ref __result, __state);

  private static bool TryGetCached(
    ConditionalWeakTable<Map, SnapshotSlot<Thing[]>> table,
    Pawn pawn,
    ref IEnumerable<Thing>? result,
    ref TickState state) {
    Map? map = pawn?.Map;
    if (!_active || map == null) {
      state = default;
      return true;
    }
    int tick = Find.TickManager?.TicksGame ?? 0;
    SnapshotSlot<Thing[]> slot = table.GetOrCreateValue(map);
    if (slot.TryGet(tick, out Thing[]? snap) && snap != null) {
      result = snap;
      state = default;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    state = new TickState(true, slot, tick);
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }

  private static void StoreCached(
    ref IEnumerable<Thing>? result,
    TickState state) {
    if (!state.ShouldStore || state.Slot == null || result == null) {
      return;
    }
    Thing[] snap;
    if (result is List<Thing> rawList) {
      int count = rawList.Count;
      if (count == 0) {
        snap = Array.Empty<Thing>();
      } else {
        snap = new Thing[count];
        rawList.CopyTo(snap, 0);
      }
    } else if (result is IReadOnlyList<Thing> readOnlyList) {
      int count = readOnlyList.Count;
      if (count == 0) {
        snap = Array.Empty<Thing>();
      } else {
        snap = new Thing[count];
        for (int i = 0; i < count; i++) {
          snap[i] = readOnlyList[i];
        }
      }
    } else if (result is ICollection<Thing> collection &&
        collection.Count == 0) {
      snap = Array.Empty<Thing>();
    } else {
      List<Thing> list = ThreadStaticLists<Thing>.Rent();
      try {
        foreach (Thing t in result) {
          list.Add(t);
        }
        snap = list.Count == 0 ? Array.Empty<Thing>() : list.ToArray();
      } finally {
        ThreadStaticLists<Thing>.Return(list);
      }
    }
    state.Slot.Set(state.Tick, snap);
    result = snap;
  }
}

/// <summary>
/// OPT-TPS-10d: Placeholder module honoring the independent setting toggle
/// for container pawn caching; awaiting safe holder-ownership hooks in a
/// follow-up release.
/// </summary>
public sealed class ContainerPawnCacheModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-10d";

  /// <summary>Initializes the OPT-TPS-10d module descriptor.</summary>
  public ContainerPawnCacheModule()
    : base(
      ModuleId,
      nameof(OptimizationSettings.EnableContainerPawnCache)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableContainerPawnCache;

  /// <inheritdoc />
  public override PatchApplyResult Apply(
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
}

/// <summary>
/// OPT-TPS-10e: Placeholder module honoring the independent setting toggle
/// for faction animal/mech sub-lists; awaiting safe faction lifecycle hooks.
/// </summary>
public sealed class FactionPawnTypeCacheModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-10e";

  /// <summary>Initializes the OPT-TPS-10e module descriptor.</summary>
  public FactionPawnTypeCacheModule()
    : base(
      ModuleId,
      nameof(OptimizationSettings.EnableFactionPawnTypeCache)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableFactionPawnTypeCache;

  /// <inheritdoc />
  public override PatchApplyResult Apply(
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
}

/// <summary>
/// OPT-TPS-10f: Audited hot-path diagnostic formatting in
/// <see cref="TickList.Tick"/>. In RimWorld 1.7.5041 those handlers reside
/// inside exception blocks, so no high-frequency Prefix overhead is added.
/// </summary>
public sealed class HotPathDiagnosticGuardsModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-10f";

  /// <summary>Initializes the OPT-TPS-10f module descriptor.</summary>
  public HotPathDiagnosticGuardsModule()
    : base(
      ModuleId,
      nameof(OptimizationSettings.EnableHotPathDiagnosticGuards)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableHotPathDiagnosticGuards;

  /// <inheritdoc />
  public override PatchApplyResult Apply(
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
}
