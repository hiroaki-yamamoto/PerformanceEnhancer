using System;
using System.Collections.Generic;
using System.Reflection;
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
public sealed class BeautyCellCacheModule : IPatchModule {
  public const string ModuleId = "OPT-TPS-02";

  private readonly record struct CaptureState(
    bool ShouldStore,
    StampedFloatGrid? Grid,
    int CellIndex,
    int Tick,
    int CellVersion,
    int GlobalVersion);

  private static readonly ConditionalWeakTable<Map, StampedFloatGrid> Grids =
    new();

  private static AccessTools.FieldRef<TerrainGrid, Map>? _terrainMapRef;
  private static AccessTools.FieldRef<RoofGrid, Map>? _roofMapRef;
  private static AccessTools.FieldRef<PollutionGrid, Map>? _pollutionMapRef;
  private static AccessTools.FieldRef<HaulDestinationManager, Map>?
    _haulMapRef;

  private static bool _active;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableBeautyCellCache);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableBeautyCellCache;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) =>
    compat.ResolveSupersede(compat.BeautyPatchActive, "beauty patch");

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _terrainMapRef = AccessTools.FieldRefAccess<TerrainGrid, Map>("map");
    _roofMapRef = AccessTools.FieldRefAccess<RoofGrid, Map>("map");
    _pollutionMapRef = AccessTools.FieldRefAccess<PollutionGrid, Map>("map");
    _haulMapRef = AccessTools.FieldRefAccess<HaulDestinationManager, Map>(
      "map");

    int count = 0;

    MethodInfo cellBeauty = AccessTools.Method(
      typeof(BeautyUtility),
      nameof(BeautyUtility.CellBeauty),
      new[] { typeof(IntVec3), typeof(Map), typeof(HashSet<Thing>) })
      ?? throw new MissingMethodException(
        nameof(BeautyUtility), nameof(BeautyUtility.CellBeauty));

    harmony.Patch(
      cellBeauty,
      prefix: new HarmonyMethod(
        typeof(BeautyCellCacheModule), nameof(PrefixCellBeauty)),
      postfix: new HarmonyMethod(
        typeof(BeautyCellCacheModule), nameof(PostfixCellBeauty)));
    count++;

    count += Postfix(
      harmony, typeof(Thing), nameof(Thing.SpawnSetup),
      new[] { typeof(Map), typeof(bool) }, nameof(OnThingSpawned));
    count += Postfix(
      harmony, typeof(Thing), nameof(Thing.DeSpawn),
      new[] { typeof(DestroyMode) }, nameof(OnThingDeSpawning),
      asPrefix: true);
    count += Postfix(
      harmony, typeof(TerrainGrid), "DoTerrainChangedEffects",
      new[] {
        typeof(IntVec3),
        typeof(TerrainDef),
        typeof(TerrainDef),
        typeof(TerrainDef)
      },
      nameof(OnTerrainChanged));
    count += Postfix(
      harmony, typeof(TerrainGrid), nameof(TerrainGrid.ResetGrids),
      Type.EmptyTypes, nameof(OnTerrainReset));
    count += Postfix(
      harmony, typeof(RoofGrid), nameof(RoofGrid.SetRoof),
      new[] { typeof(IntVec3), typeof(RoofDef) }, nameof(OnRoofChanged));
    count += Postfix(
      harmony, typeof(RoofGrid), nameof(RoofGrid.RemoveRoofUnsafe),
      new[] { typeof(int) }, nameof(OnRoofRemovedIndex));
    count += Postfix(
      harmony, typeof(PollutionGrid), nameof(PollutionGrid.SetPolluted),
      new[] { typeof(IntVec3), typeof(bool), typeof(bool) },
      nameof(OnPollutionChanged));
    count += Postfix(
      harmony, typeof(HaulDestinationManager),
      nameof(HaulDestinationManager.SetCellFor),
      new[] { typeof(IntVec3), typeof(SlotGroup) }, nameof(OnSlotChanged));
    count += Postfix(
      harmony, typeof(HaulDestinationManager),
      nameof(HaulDestinationManager.ClearCellFor),
      new[] { typeof(IntVec3), typeof(SlotGroup) }, nameof(OnSlotChanged));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    Grids.Clear();
  }

  private static int Postfix(
    Harmony harmony,
    Type type,
    string name,
    Type[] args,
    string handler,
    bool asPrefix = false) {
    MethodInfo? method = AccessTools.Method(type, name, args);
    if (method == null) {
      throw new MissingMethodException(type.FullName, name);
    }
    var hm = new HarmonyMethod(typeof(BeautyCellCacheModule), handler);
    harmony.Patch(
      method, prefix: asPrefix ? hm : null, postfix: asPrefix ? null : hm);
    return 1;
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

  private static void InvalidateThingCells(Thing thing, Map? map) {
    if (!_active || map == null || thing?.def == null) {
      return;
    }
    if (!Grids.TryGetValue(map, out StampedFloatGrid? grid)) {
      return;
    }
    if (!BeautyUtility.BeautyRelevant(thing.def.category)) {
      return;
    }
    IntVec2 size = thing.def.size;
    if (size.x <= 1 && size.z <= 1) {
      IntVec3 pos = thing.Position;
      if (pos.InBounds(map)) {
        grid.InvalidateCell(map.cellIndices.CellToIndex(pos));
      }
      return;
    }
    CellRect rect = GenAdj.OccupiedRect(thing.Position, thing.Rotation, size);
    foreach (IntVec3 cell in rect) {
      if (cell.InBounds(map)) {
        grid.InvalidateCell(map.cellIndices.CellToIndex(cell));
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

  private static void OnThingSpawned(Thing __instance, Map map) =>
    InvalidateThingCells(__instance, map);

  private static void OnThingDeSpawning(Thing __instance) =>
    InvalidateThingCells(__instance, __instance.Map);

  private static void OnTerrainChanged(TerrainGrid __instance, IntVec3 c) =>
    InvalidateCell(_terrainMapRef!(__instance), c);

  private static void OnTerrainReset(TerrainGrid __instance) {
    Map? map = _terrainMapRef!(__instance);
    if (_active && map != null &&
        Grids.TryGetValue(map, out StampedFloatGrid? grid)) {
      grid.InvalidateAll();
    }
  }

  private static void OnRoofChanged(RoofGrid __instance, IntVec3 c) =>
    InvalidateCell(_roofMapRef!(__instance), c);

  private static void OnRoofRemovedIndex(RoofGrid __instance, int index) {
    Map? map = _roofMapRef!(__instance);
    if (_active && map != null &&
        Grids.TryGetValue(map, out StampedFloatGrid? grid)) {
      grid.InvalidateCell(index);
    }
  }

  private static void OnPollutionChanged(
    PollutionGrid __instance, IntVec3 c) =>
    InvalidateCell(_pollutionMapRef!(__instance), c);

  private static void OnSlotChanged(
    HaulDestinationManager __instance, IntVec3 c) =>
    InvalidateCell(_haulMapRef!(__instance), c);
}
