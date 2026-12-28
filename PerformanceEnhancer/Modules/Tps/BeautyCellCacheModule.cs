using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Caches;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Core.Settings;
using PerformanceEnhancer.Settings;
using RimWorld;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// OPT-TPS-02: Caches exact per-cell beauty values in a lock-free seqlock
/// flat grid invalidated on thing, terrain, roof, pollution, and slot group
/// mutations with a bounded safety TTL. Supersedes Missile Girl's reduced
/// beauty sampling.
/// </summary>
public sealed class BeautyCellCacheModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-02";

  private readonly record struct CaptureState(
    bool ShouldStore,
    StampedFloatGrid? Grid,
    int CellIndex,
    int Tick,
    int CellVersion,
    int GlobalVersion);

  private readonly record struct DeSpawnState(
    bool ShouldInvalidate,
    Map? Map,
    IntVec3 Position,
    Rot4 Rotation,
    IntVec2 Size);

  private static readonly ConditionalWeakTable<Map, StampedFloatGrid> Grids =
    new();

  private static AccessTools.FieldRef<TerrainGrid, Map>? _terrainMapRef;
  private static AccessTools.FieldRef<RoofGrid, Map>? _roofMapRef;
  private static AccessTools.FieldRef<PollutionGrid, Map>? _pollutionMapRef;
  private static AccessTools.FieldRef<HaulDestinationManager, Map>?
    _haulMapRef;

  private static volatile bool _active;

  /// <summary>Initializes the OPT-TPS-02 module descriptor.</summary>
  public BeautyCellCacheModule()
    : base(ModuleId, nameof(OptimizationSettings.EnableBeautyCellCache)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableBeautyCellCache;

  /// <inheritdoc />
  public override CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) =>
    compat.ResolveSupersede(compat.BeautyPatchActive, "beauty patch");

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _terrainMapRef = AccessTools.FieldRefAccess<TerrainGrid, Map>("map");
    _roofMapRef = AccessTools.FieldRefAccess<RoofGrid, Map>("map");
    _pollutionMapRef = AccessTools.FieldRefAccess<PollutionGrid, Map>("map");
    _haulMapRef = AccessTools.FieldRefAccess<HaulDestinationManager, Map>(
      "map");

    Type patch = typeof(BeautyCellCacheModule);
    int count = 0;

    count += HarmonyPatchHelper.PatchRequired(
      harmony,
      typeof(BeautyUtility),
      nameof(BeautyUtility.CellBeauty),
      new[] { typeof(IntVec3), typeof(Map), typeof(HashSet<Thing>) },
      patch,
      prefix: nameof(PrefixCellBeauty),
      postfix: nameof(PostfixCellBeauty));

    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Thing), nameof(Thing.SpawnSetup),
      new[] { typeof(Map), typeof(bool) }, patch,
      postfix: nameof(OnThingSpawned));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Thing), nameof(Thing.DeSpawn),
      new[] { typeof(DestroyMode) }, patch,
      prefix: nameof(PrefixThingDeSpawn),
      finalizer: nameof(FinalizerThingDeSpawn));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(TerrainGrid), "DoTerrainChangedEffects",
      new[] {
        typeof(IntVec3),
        typeof(TerrainDef),
        typeof(TerrainDef),
        typeof(TerrainDef)
      },
      patch,
      postfix: nameof(OnTerrainChanged));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(TerrainGrid), nameof(TerrainGrid.ResetGrids),
      Type.EmptyTypes, patch, postfix: nameof(OnTerrainReset));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(RoofGrid), nameof(RoofGrid.SetRoof),
      new[] { typeof(IntVec3), typeof(RoofDef) }, patch,
      postfix: nameof(OnRoofChanged));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(RoofGrid), nameof(RoofGrid.RemoveRoofUnsafe),
      new[] { typeof(int) }, patch, postfix: nameof(OnRoofRemovedIndex));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(PollutionGrid), nameof(PollutionGrid.SetPolluted),
      new[] { typeof(IntVec3), typeof(bool), typeof(bool) }, patch,
      postfix: nameof(OnPollutionChanged));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(HaulDestinationManager),
      nameof(HaulDestinationManager.SetCellFor),
      new[] { typeof(IntVec3), typeof(SlotGroup) }, patch,
      postfix: nameof(OnSlotChanged));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(HaulDestinationManager),
      nameof(HaulDestinationManager.ClearCellFor),
      new[] { typeof(IntVec3), typeof(SlotGroup) }, patch,
      postfix: nameof(OnSlotChanged));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public override void OnWorldOrMapReset() {
    Grids.Clear();
  }

  private static StampedFloatGrid GetOrCreateGrid(Map map) {
    return Grids.GetValue(
      map, static m => new StampedFloatGrid(m.cellIndices.NumGridCells));
  }

  private static bool PrefixCellBeauty(
    IntVec3 c,
    Map map,
    HashSet<Thing>? countedThings,
    ref float __result,
    ref CaptureState __state) {
    if (!_active || map == null || !c.InBounds(map)) {
      __state = default;
      return true;
    }

    // When a caller provides countedThings to deduplicate multi-tile things,
    // bypass the cache for cells that actually hold a multi-tile thing.
    if (countedThings != null && CellHasMultiTileThing(c, map)) {
      __state = default;
      ModuleDiagnostics.RecordMiss(ModuleId);
      return true;
    }

    StampedFloatGrid grid = GetOrCreateGrid(map);
    int idx = map.cellIndices.CellToIndex(c);
    int tick = Find.TickManager?.TicksGame ?? 0;

    if (grid.TryGet(
        idx,
        tick,
        SettingsDefaults.BeautyCacheMaxAgeTicks,
        out float cached)) {
      __result = cached;
      __state = default;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }

    if (grid.TryCaptureVersion(idx, out int cellVer, out int globalVer)) {
      __state = new CaptureState(true, grid, idx, tick, cellVer, globalVer);
    } else {
      __state = default;
    }
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }

  private static void PostfixCellBeauty(
    float __result,
    CaptureState __state) {
    if (!__state.ShouldStore || __state.Grid == null) {
      return;
    }
    __state.Grid.SetIfCurrent(
      __state.CellIndex,
      __result,
      __state.Tick,
      __state.CellVersion,
      __state.GlobalVersion);
  }

  private static bool CellHasMultiTileThing(IntVec3 c, Map map) {
    List<Thing> things = map.thingGrid.ThingsListAtFast(c);
    for (int i = 0; i < things.Count; i++) {
      IntVec2 size = things[i].def.size;
      if (size.x > 1 || size.z > 1) {
        return true;
      }
    }
    return false;
  }

  private static void InvalidateThingCells(
    Map? map,
    IntVec3 position,
    Rot4 rotation,
    IntVec2 size) {
    if (!_active || map == null) {
      return;
    }
    if (!Grids.TryGetValue(map, out StampedFloatGrid? grid)) {
      return;
    }
    if (size.x <= 1 && size.z <= 1) {
      if (position.InBounds(map)) {
        grid.InvalidateCell(map.cellIndices.CellToIndex(position));
      }
      return;
    }
    CellRect rect = GenAdj.OccupiedRect(position, rotation, size);
    int minX = Math.Max(0, rect.minX);
    int maxX = Math.Min(map.Size.x - 1, rect.maxX);
    int minZ = Math.Max(0, rect.minZ);
    int maxZ = Math.Min(map.Size.z - 1, rect.maxZ);
    CellIndices indices = map.cellIndices;
    for (int z = minZ; z <= maxZ; z++) {
      for (int x = minX; x <= maxX; x++) {
        grid.InvalidateCell(indices.CellToIndex(x, z));
      }
    }
  }

  private static void InvalidateCell(Map? map, IntVec3 c) {
    if (!_active || map == null) {
      return;
    }
    if (Grids.TryGetValue(map, out StampedFloatGrid? grid) &&
        c.InBounds(map)) {
      grid.InvalidateCell(map.cellIndices.CellToIndex(c));
    }
  }

  private static void OnThingSpawned(Thing __instance, Map map) {
    if (!_active || __instance?.def == null ||
        !BeautyUtility.BeautyRelevant(__instance.def.category)) {
      return;
    }
    InvalidateThingCells(
      map, __instance.Position, __instance.Rotation, __instance.def.size);
  }

  private static void PrefixThingDeSpawn(
    Thing __instance,
    out DeSpawnState __state) {
    if (!_active || __instance?.def == null || __instance.Map == null ||
        !BeautyUtility.BeautyRelevant(__instance.def.category)) {
      __state = default;
      return;
    }
    // Capture map/footprint before DeSpawn clears them, then invalidate in
    // the finalizer after removal from ThingGrid so concurrent readers
    // cannot observe the old thing under a post-invalidation stamp.
    __state = new DeSpawnState(
      true,
      __instance.Map,
      __instance.Position,
      __instance.Rotation,
      __instance.def.size);
  }

  private static void FinalizerThingDeSpawn(DeSpawnState __state) {
    if (!__state.ShouldInvalidate) {
      return;
    }
    InvalidateThingCells(
      __state.Map, __state.Position, __state.Rotation, __state.Size);
  }

  private static void OnTerrainChanged(TerrainGrid __instance, IntVec3 c) {
    if (!_active) {
      return;
    }
    InvalidateCell(_terrainMapRef!(__instance), c);
  }

  private static void OnTerrainReset(TerrainGrid __instance) {
    if (!_active) {
      return;
    }
    Map? map = _terrainMapRef!(__instance);
    if (map != null && Grids.TryGetValue(map, out StampedFloatGrid? grid)) {
      grid.InvalidateAll();
    }
  }

  private static void OnRoofChanged(RoofGrid __instance, IntVec3 c) {
    if (!_active) {
      return;
    }
    InvalidateCell(_roofMapRef!(__instance), c);
  }

  private static void OnRoofRemovedIndex(RoofGrid __instance, int index) {
    if (!_active) {
      return;
    }
    Map? map = _roofMapRef!(__instance);
    if (map != null && Grids.TryGetValue(map, out StampedFloatGrid? grid)) {
      grid.InvalidateCell(index);
    }
  }

  private static void OnPollutionChanged(
    PollutionGrid __instance, IntVec3 cell) {
    if (!_active) {
      return;
    }
    InvalidateCell(_pollutionMapRef!(__instance), cell);
  }

  private static void OnSlotChanged(
    HaulDestinationManager __instance, IntVec3 c) {
    if (!_active) {
      return;
    }
    InvalidateCell(_haulMapRef!(__instance), c);
  }
}
