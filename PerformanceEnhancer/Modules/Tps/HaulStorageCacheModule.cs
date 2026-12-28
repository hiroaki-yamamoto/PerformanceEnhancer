using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Caches;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Core.Settings;
using PerformanceEnhancer.Settings;
using RimWorld;
using Verse;
using Verse.AI;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// OPT-TPS-06: Maintains a per-map versioned negative cache for hauling
/// storage searches so items with no valid destination exit in O(1) until
/// storage contents, priorities, zones, or reservations change.
/// </summary>
public sealed class HaulStorageCacheModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-06";

  private readonly record struct SearchState(
    bool Track,
    VersionedNegativeCache? Cache,
    int ItemId,
    int FactionId,
    int CapturedVersion,
    int Tick);

  private static readonly ConditionalWeakTable<Map, VersionedNegativeCache>
    MapCaches = new();

  private static AccessTools.FieldRef<ReservationManager, Map>? _resMapRef;
  private static AccessTools.FieldRef<HaulDestinationManager, Map>?
    _haulMapRef;
  private static volatile bool _active;

  /// <summary>Initializes the OPT-TPS-06 module descriptor.</summary>
  public HaulStorageCacheModule()
    : base(ModuleId, nameof(OptimizationSettings.EnableHaulStorageCache)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableHaulStorageCache;

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _resMapRef = AccessTools.FieldRefAccess<ReservationManager, Map>("map");
    _haulMapRef = AccessTools.FieldRefAccess<HaulDestinationManager, Map>(
      "map");
    Type patch = typeof(HaulStorageCacheModule);
    int count = 0;

    count += HarmonyPatchHelper.PatchRequired(
      harmony,
      typeof(StoreUtility),
      nameof(StoreUtility.TryFindBestBetterStoreCellFor),
      new[] {
        typeof(Thing),
        typeof(Pawn),
        typeof(Map),
        typeof(StoragePriority),
        typeof(Faction),
        typeof(IntVec3).MakeByRefType(),
        typeof(bool)
      },
      patch,
      prefix: nameof(PrefixTryFindCell),
      postfix: nameof(PostfixTryFindCell));

    Type hdm = typeof(HaulDestinationManager);
    count += HarmonyPatchHelper.PatchRequired(
      harmony, hdm, nameof(HaulDestinationManager.AddHaulDestination),
      new[] { typeof(IHaulDestination) }, patch,
      postfix: nameof(InvalidateHaulMap));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, hdm, nameof(HaulDestinationManager.RemoveHaulDestination),
      new[] { typeof(IHaulDestination) }, patch,
      postfix: nameof(InvalidateHaulMap));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, hdm,
      nameof(HaulDestinationManager.Notify_HaulDestinationChangedPriority),
      Type.EmptyTypes, patch, postfix: nameof(InvalidateHaulMap));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, hdm, nameof(HaulDestinationManager.SetCellFor),
      new[] { typeof(IntVec3), typeof(SlotGroup) }, patch,
      postfix: nameof(InvalidateHaulMap));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, hdm, nameof(HaulDestinationManager.ClearCellFor),
      new[] { typeof(IntVec3), typeof(SlotGroup) }, patch,
      postfix: nameof(InvalidateHaulMap));

    Type storage = typeof(StorageSettings);
    count += HarmonyPatchHelper.PatchRequired(
      harmony, storage, $"set_{nameof(StorageSettings.Priority)}",
      new[] { typeof(StoragePriority) }, patch,
      postfix: nameof(InvalidateAllMaps));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, storage, nameof(StorageSettings.CopyFrom),
      new[] { typeof(StorageSettings) }, patch,
      postfix: nameof(InvalidateAllMaps));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, storage, nameof(StorageSettings.SetFromPreset),
      new[] { typeof(StorageSettingsPreset) }, patch,
      postfix: nameof(InvalidateAllMaps));

    Type res = typeof(ReservationManager);
    count += HarmonyPatchHelper.PatchRequired(
      harmony, res, nameof(ReservationManager.Release),
      new[] { typeof(LocalTargetInfo), typeof(Pawn), typeof(Job) }, patch,
      postfix: nameof(InvalidateReservationMap));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, res, nameof(ReservationManager.ReleaseAllForTarget),
      new[] { typeof(Thing) }, patch,
      postfix: nameof(InvalidateReservationMap));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, res, nameof(ReservationManager.ReleaseClaimedBy),
      new[] { typeof(Pawn), typeof(Job) }, patch,
      postfix: nameof(InvalidateReservationMap));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, res, nameof(ReservationManager.ReleaseAllClaimedBy),
      new[] { typeof(Pawn) }, patch,
      postfix: nameof(InvalidateReservationMap));

    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Thing), nameof(Thing.DeSpawn),
      new[] { typeof(DestroyMode) }, patch,
      prefix: nameof(PrefixThingDeSpawn),
      finalizer: nameof(FinalizerThingDeSpawn));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public override void OnWorldOrMapReset() {
    MapCaches.Clear();
  }

  private static bool PrefixTryFindCell(
    Thing t,
    Map map,
    StoragePriority currentPriority,
    Faction? faction,
    ref IntVec3 foundCell,
    ref bool __result,
    ref SearchState __state) {
    if (!_active || t == null || map == null ||
        t.thingIDNumber < 0 ||
        currentPriority != StoragePriority.Unstored) {
      __state = default;
      return true;
    }

    VersionedNegativeCache cache = MapCaches.GetValue(
      map, static _ => new VersionedNegativeCache());
    int factionId = faction?.loadID ?? -1;
    int tick = Find.TickManager?.TicksGame ?? 0;

    if (cache.IsMarkedInvalid(
        t.thingIDNumber,
        factionId,
        tick,
        SettingsDefaults.HaulNegativeCacheMaxAgeTicks)) {
      foundCell = IntVec3.Invalid;
      __result = false;
      __state = default;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }

    __state = new SearchState(
      true, cache, t.thingIDNumber, factionId, cache.CurrentVersion, tick);
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }

  private static void PostfixTryFindCell(
    bool __result,
    SearchState __state) {
    if (!__state.Track || __result || __state.Cache == null) {
      return;
    }
    __state.Cache.MarkInvalid(
      __state.ItemId,
      __state.FactionId,
      __state.CapturedVersion,
      __state.Tick);
  }

  private static void PrefixThingDeSpawn(
    Thing __instance,
    out Map? __state) {
    if (!_active || __instance?.def == null) {
      __state = null;
      return;
    }
    ThingCategory category = __instance.def.category;
    if (category is ThingCategory.Mote or ThingCategory.Projectile or
        ThingCategory.Filth or ThingCategory.Gas or
        ThingCategory.Ethereal or ThingCategory.Pawn) {
      __state = null;
      return;
    }
    // Capture map before DeSpawn clears it, then invalidate after removal so
    // concurrent searches cannot cache a stale failure for the freed cell.
    __state = __instance.Map;
  }

  private static void FinalizerThingDeSpawn(Map? __state) {
    if (_active && __state != null) {
      InvalidateMap(__state);
    }
  }

  private static void InvalidateHaulMap(HaulDestinationManager __instance) {
    if (!_active) {
      return;
    }
    InvalidateMap(_haulMapRef!(__instance));
  }

  private static void InvalidateReservationMap(ReservationManager __instance) {
    if (!_active) {
      return;
    }
    InvalidateMap(_resMapRef!(__instance));
  }

  private static void InvalidateMap(Map? map) {
    if (map != null &&
        MapCaches.TryGetValue(map, out VersionedNegativeCache? cache)) {
      cache.InvalidateAll();
    }
  }

  private static void InvalidateAllMaps() {
    if (!_active) {
      return;
    }
    foreach (KeyValuePair<Map, VersionedNegativeCache> kvp in MapCaches) {
      kvp.Value.InvalidateAll();
    }
  }
}
