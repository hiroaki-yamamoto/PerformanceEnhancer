using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Caches;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Settings;
using RimWorld;
using Verse;
using Verse.AI;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// OPT-TPS-01: Maintains a lock-free, target-keyed bucket index alongside
/// <see cref="ReservationManager"/>'s vanilla reservation list so read
/// queries execute in O(1) amortized time instead of O(R) linear scans.
/// </summary>
public sealed class ReservationIndexModule : IPatchModule {
  public const string ModuleId = "OPT-TPS-01";

  private sealed class ManagerState {
    public readonly ReservationBucketIndex<ReservationManager.Reservation>
      Index = new();
    public int SyncedCount = -1;
  }

  private static readonly ConditionalWeakTable<ReservationManager,
    ManagerState> States = new();

  private static AccessTools.FieldRef<ReservationManager,
    List<ReservationManager.Reservation>>? _reservationsRef;

  private static AccessTools.FieldRef<ReservationManager, Map>? _mapRef;

  private static bool _active;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableReservationIndex);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableReservationIndex;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _reservationsRef = AccessTools.FieldRefAccess<ReservationManager,
      List<ReservationManager.Reservation>>("reservations");
    _mapRef = AccessTools.FieldRefAccess<ReservationManager, Map>("map");

    int count = 0;

    // Mutation sync hooks
    count += Patch(
      harmony,
      typeof(ReservationManager),
      nameof(ReservationManager.Reserve),
      null,
      postfix: nameof(SyncAfterReserve));
    count += Patch(
      harmony,
      typeof(ReservationManager),
      nameof(ReservationManager.Release),
      null,
      postfix: nameof(SyncInvalidate));
    count += Patch(
      harmony,
      typeof(ReservationManager),
      nameof(ReservationManager.ReleaseAllForTarget),
      null,
      postfix: nameof(SyncAfterReleaseTarget));
    count += Patch(
      harmony,
      typeof(ReservationManager),
      nameof(ReservationManager.ReleaseClaimedBy),
      null,
      postfix: nameof(SyncInvalidate));
    count += Patch(
      harmony,
      typeof(ReservationManager),
      nameof(ReservationManager.ReleaseAllClaimedBy),
      null,
      postfix: nameof(SyncInvalidate));
    count += Patch(
      harmony,
      typeof(ReservationManager),
      nameof(ReservationManager.ExposeData),
      null,
      postfix: nameof(SyncInvalidate));

    // O(1) lookup prefixes
    count += Patch(
      harmony,
      typeof(ReservationManager),
      nameof(ReservationManager.IsReserved),
      new[] { typeof(LocalTargetInfo) },
      prefix: nameof(PrefixIsReserved));
    count += Patch(
      harmony,
      typeof(ReservationManager),
      nameof(ReservationManager.ReserversOf),
      new[] { typeof(LocalTargetInfo), typeof(HashSet<Pawn>) },
      prefix: nameof(PrefixReserversOf));
    count += Patch(
      harmony,
      typeof(ReservationManager),
      nameof(ReservationManager.IsReservedByAnyoneOf),
      new[] { typeof(LocalTargetInfo), typeof(Faction) },
      prefix: nameof(PrefixIsReservedByAnyoneOf));
    count += Patch(
      harmony,
      typeof(ReservationManager),
      nameof(ReservationManager.TryGetReserver),
      new[] {
        typeof(LocalTargetInfo),
        typeof(Faction),
        typeof(Pawn).MakeByRefType()
      },
      prefix: nameof(PrefixTryGetReserver));
    count += Patch(
      harmony,
      typeof(ReservationManager),
      nameof(ReservationManager.CanReserve),
      new[] {
        typeof(Pawn),
        typeof(LocalTargetInfo),
        typeof(int),
        typeof(int),
        typeof(ReservationLayerDef),
        typeof(bool)
      },
      prefix: nameof(PrefixCanReserveFastExit));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    States.Clear();
  }

  private static int Patch(
    Harmony harmony,
    Type targetType,
    string methodName,
    Type[]? parameters,
    string? prefix = null,
    string? postfix = null) {
    MethodInfo? method = parameters == null
      ? AccessTools.Method(targetType, methodName)
      : AccessTools.Method(targetType, methodName, parameters);
    if (method == null) {
      throw new MissingMethodException(targetType.FullName, methodName);
    }
    var pre = prefix != null
      ? new HarmonyMethod(typeof(ReservationIndexModule), prefix)
      : null;
    var post = postfix != null
      ? new HarmonyMethod(typeof(ReservationIndexModule), postfix)
      : null;
    harmony.Patch(method, prefix: pre, postfix: post);
    return 1;
  }

  private static TargetKey MakeKey(LocalTargetInfo target) {
    if (target.HasThing && target.Thing != null) {
      return TargetKey.ForThing(target.Thing.thingIDNumber);
    }
    IntVec3 cell = target.Cell;
    int packed = ((cell.z & 0xFFFF) << 16) | (cell.x & 0xFFFF);
    return TargetKey.ForCell(packed);
  }

  private static ReservationManager.Reservation[] GetBucket(
    ReservationManager manager,
    LocalTargetInfo target) {
    ManagerState state = States.GetOrCreateValue(manager);
    List<ReservationManager.Reservation> list = _reservationsRef!(manager);
    int listCount = list.Count;
    if (state.SyncedCount != listCount) {
      Rebuild(state, list);
    }
    return state.Index.GetSnapshot(MakeKey(target));
  }

  private static void Rebuild(
    ManagerState state,
    List<ReservationManager.Reservation> list) {
    state.Index.Clear();
    int count = list.Count;
    for (int i = 0; i < count; i++) {
      ReservationManager.Reservation r = list[i];
      state.Index.Add(MakeKey(r.Target), r);
    }
    state.SyncedCount = count;
  }

  private static void SyncAfterReserve(
    ReservationManager __instance,
    bool __result) {
    if (!_active || !__result) {
      return;
    }
    ManagerState state = States.GetOrCreateValue(__instance);
    List<ReservationManager.Reservation> list = _reservationsRef!(__instance);
    if (list.Count > 0) {
      ReservationManager.Reservation added = list[list.Count - 1];
      if (state.SyncedCount == list.Count - 1) {
        state.Index.Add(MakeKey(added.Target), added);
        state.SyncedCount = list.Count;
        return;
      }
    }
    state.SyncedCount = -1;
  }

  private static void SyncAfterReleaseTarget(
    ReservationManager __instance,
    Thing t) {
    if (!_active || t == null) {
      return;
    }
    ManagerState state = States.GetOrCreateValue(__instance);
    state.Index.RemoveAllForTarget(TargetKey.ForThing(t.thingIDNumber));
    state.SyncedCount = _reservationsRef!(__instance).Count;
  }

  private static void SyncInvalidate(ReservationManager __instance) {
    if (!_active) {
      return;
    }
    if (States.TryGetValue(__instance, out ManagerState? state)) {
      state.SyncedCount = -1;
    }
  }

  private static bool PrefixIsReserved(
    ReservationManager __instance,
    LocalTargetInfo target,
    ref bool __result) {
    if (!_active) {
      return true;
    }
    ReservationManager.Reservation[] bucket = GetBucket(__instance, target);
    ModuleDiagnostics.RecordHit(ModuleId);
    __result = bucket.Length > 0;
    return false;
  }

  private static bool PrefixReserversOf(
    ReservationManager __instance,
    LocalTargetInfo target,
    HashSet<Pawn> reserversOut) {
    if (!_active) {
      return true;
    }
    reserversOut.Clear();
    ReservationManager.Reservation[] bucket = GetBucket(__instance, target);
    for (int i = 0; i < bucket.Length; i++) {
      Pawn? claimant = bucket[i].Claimant;
      if (claimant != null) {
        reserversOut.Add(claimant);
      }
    }
    ModuleDiagnostics.RecordHit(ModuleId);
    return false;
  }

  private static bool PrefixIsReservedByAnyoneOf(
    ReservationManager __instance,
    LocalTargetInfo target,
    Faction faction,
    ref bool __result) {
    if (!_active) {
      return true;
    }
    ReservationManager.Reservation[] bucket = GetBucket(__instance, target);
    for (int i = 0; i < bucket.Length; i++) {
      if (bucket[i].Faction == faction) {
        __result = true;
        ModuleDiagnostics.RecordHit(ModuleId);
        return false;
      }
    }
    __result = false;
    ModuleDiagnostics.RecordHit(ModuleId);
    return false;
  }

  private static bool PrefixTryGetReserver(
    ReservationManager __instance,
    LocalTargetInfo target,
    Faction faction,
    ref Pawn? reserver,
    ref bool __result) {
    if (!_active) {
      return true;
    }
    ReservationManager.Reservation[] bucket = GetBucket(__instance, target);
    for (int i = 0; i < bucket.Length; i++) {
      ReservationManager.Reservation r = bucket[i];
      if (r.Faction == faction) {
        reserver = r.Claimant;
        __result = true;
        ModuleDiagnostics.RecordHit(ModuleId);
        return false;
      }
    }
    reserver = null;
    __result = false;
    ModuleDiagnostics.RecordHit(ModuleId);
    return false;
  }

  private static bool PrefixCanReserveFastExit(
    ReservationManager __instance,
    Pawn claimant,
    LocalTargetInfo target,
    int maxPawns,
    int stackCount,
    ReservationLayerDef? layer,
    bool ignoreOtherReservations,
    ref bool __result) {
    if (!_active || ignoreOtherReservations || claimant == null) {
      return true;
    }
    if (!target.IsValid || claimant.Destroyed) {
      return true;
    }
    Map? map = _mapRef!(__instance);
    if (map == null || (target.HasThing && target.Thing.Destroyed)) {
      return true;
    }
    ReservationManager.Reservation[] bucket = GetBucket(__instance, target);
    if (bucket.Length == 0) {
      // No active reservations on this target: fast-exit without scanning
      // the full map reservation list once vanilla stack/spawn sanity holds.
      if (target.HasThing) {
        Thing t = target.Thing;
        if (!t.Spawned || t.MapHeld != map) {
          return true;
        }
        int needed = stackCount == ReservationManager.StackCount_All
          ? t.stackCount
          : stackCount;
        if (needed > t.stackCount || needed <= 0) {
          return true;
        }
      }
      if (maxPawns >= 1) {
        __result = true;
        ModuleDiagnostics.RecordHit(ModuleId);
        return false;
      }
    }
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }
}
