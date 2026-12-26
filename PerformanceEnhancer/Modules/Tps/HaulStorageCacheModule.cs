using System;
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
using Verse.AI;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// OPT-TPS-06: Maintains a per-map versioned negative cache for hauling
/// storage searches so items with no valid destination exit in O(1) until
/// storage contents, priorities, zones, or reservations change.
/// </summary>
public sealed class HaulStorageCacheModule : IPatchModule {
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
  private static bool _active;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableHaulStorageCache);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableHaulStorageCache;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _resMapRef = AccessTools.FieldRefAccess<ReservationManager, Map>("map");
    int count = 0;

    MethodInfo tryFindCell = AccessTools.Method(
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
      })
      ?? throw new MissingMethodException(
        nameof(StoreUtility),
        nameof(StoreUtility.TryFindBestBetterStoreCellFor));

    harmony.Patch(
      tryFindCell,
      prefix: new HarmonyMethod(
        typeof(HaulStorageCacheModule), nameof(PrefixTryFindCell)),
      postfix: new HarmonyMethod(
        typeof(HaulStorageCacheModule), nameof(PostfixTryFindCell)));
    count++;

    count += InvalidatePostfix(
      harmony, typeof(HaulDestinationManager),
      nameof(HaulDestinationManager.AddHaulDestination),
      new[] { typeof(IHaulDestination) });
    count += InvalidatePostfix(
      harmony, typeof(HaulDestinationManager),
      nameof(HaulDestinationManager.RemoveHaulDestination),
      new[] { typeof(IHaulDestination) });
    count += InvalidatePostfix(
      harmony, typeof(HaulDestinationManager),
      nameof(HaulDestinationManager.Notify_HaulDestinationChangedPriority),
      Type.EmptyTypes);
    count += InvalidatePostfix(
      harmony, typeof(HaulDestinationManager),
      nameof(HaulDestinationManager.SetCellFor),
      new[] { typeof(IntVec3), typeof(SlotGroup) });
    count += InvalidatePostfix(
      harmony, typeof(HaulDestinationManager),
      nameof(HaulDestinationManager.ClearCellFor),
      new[] { typeof(IntVec3), typeof(SlotGroup) });

    count += InvalidateAllPostfix(
      harmony, typeof(StorageSettings), "set_Priority",
      new[] { typeof(StoragePriority) });
    count += InvalidateAllPostfix(
      harmony, typeof(StorageSettings), nameof(StorageSettings.CopyFrom),
      new[] { typeof(StorageSettings) });
    count += InvalidateAllPostfix(
      harmony, typeof(StorageSettings), nameof(StorageSettings.SetFromPreset),
      new[] { typeof(StorageSettingsPreset) });

    count += InvalidateResPostfix(
      harmony, nameof(ReservationManager.Release),
      new[] { typeof(LocalTargetInfo), typeof(Pawn), typeof(Job) });
    count += InvalidateResPostfix(
      harmony, nameof(ReservationManager.ReleaseAllForTarget),
      new[] { typeof(Thing) });
    count += InvalidateResPostfix(
      harmony, nameof(ReservationManager.ReleaseClaimedBy),
      new[] { typeof(Pawn), typeof(Job) });
    count += InvalidateResPostfix(
      harmony, nameof(ReservationManager.ReleaseAllClaimedBy),
      new[] { typeof(Pawn) });

    MethodInfo despawn = AccessTools.Method(
      typeof(Thing), nameof(Thing.DeSpawn), new[] { typeof(DestroyMode) })
      ?? throw new MissingMethodException(
        nameof(Thing), nameof(Thing.DeSpawn));
    harmony.Patch(
      despawn,
      prefix: new HarmonyMethod(
        typeof(HaulStorageCacheModule), nameof(OnThingDeSpawning)));
    count++;

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    MapCaches.Clear();
  }

  private static int InvalidatePostfix(
    Harmony harmony,
    Type type,
    string name,
    Type[] args) {
    MethodInfo? method = AccessTools.Method(type, name, args);
    if (method == null) {
      throw new MissingMethodException(type.FullName, name);
    }
    harmony.Patch(
      method,
      postfix: new HarmonyMethod(
        typeof(HaulStorageCacheModule), nameof(InvalidateAllMaps)));
    return 1;
  }

  private static int InvalidateAllPostfix(
    Harmony harmony,
    Type type,
    string name,
    Type[] args) {
    MethodInfo? method = AccessTools.Method(type, name, args);
    if (method == null) {
      throw new MissingMethodException(type.FullName, name);
    }
    harmony.Patch(
      method,
      postfix: new HarmonyMethod(
        typeof(HaulStorageCacheModule), nameof(InvalidateAllMaps)));
    return 1;
  }

  private static int InvalidateResPostfix(
    Harmony harmony,
    string name,
    Type[] args) {
    MethodInfo? method = AccessTools.Method(
      typeof(ReservationManager), name, args);
    if (method == null) {
      throw new MissingMethodException(nameof(ReservationManager), name);
    }
    harmony.Patch(
      method,
      postfix: new HarmonyMethod(
        typeof(HaulStorageCacheModule), nameof(InvalidateReservationMap)));
    return 1;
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

  private static void OnThingDeSpawning(Thing __instance) {
    if (!_active || __instance == null) {
      return;
    }
    Map? map = __instance.Map;
    if (map != null &&
        MapCaches.TryGetValue(map, out VersionedNegativeCache? cache)) {
      cache.InvalidateAll();
    }
  }

  private static void InvalidateReservationMap(ReservationManager __instance) {
    if (!_active) {
      return;
    }
    Map? map = _resMapRef!(__instance);
    if (map != null &&
        MapCaches.TryGetValue(map, out VersionedNegativeCache? cache)) {
      cache.InvalidateAll();
    }
  }

  private static void InvalidateAllMaps() {
    if (!_active) {
      return;
    }
    foreach (var kvp in MapCaches) {
      kvp.Value.InvalidateAll();
    }
  }
}
