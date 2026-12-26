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
public sealed class ReservationIndexModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-01";

  private sealed class ManagerState {
    public readonly Lock SyncGate = new();
    public readonly ReservationBucketIndex<ReservationManager.Reservation>
      Index = new();
    public int SyncedCount = -1;
  }

  private static readonly ConditionalWeakTable<ReservationManager,
    ManagerState> States = new();

  private static AccessTools.FieldRef<ReservationManager,
    List<ReservationManager.Reservation>>? _reservationsRef;

  private static AccessTools.FieldRef<ReservationManager, Map>? _mapRef;

  private static volatile bool _active;

  /// <summary>Initializes the OPT-TPS-01 module descriptor.</summary>
  public ReservationIndexModule()
    : base(ModuleId, nameof(OptimizationSettings.EnableReservationIndex)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableReservationIndex;

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _reservationsRef = AccessTools.FieldRefAccess<ReservationManager,
      List<ReservationManager.Reservation>>("reservations");
    _mapRef = AccessTools.FieldRefAccess<ReservationManager, Map>("map");

    Type target = typeof(ReservationManager);
    Type patch = typeof(ReservationIndexModule);
    int count = 0;

    // Mutation sync hooks
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(ReservationManager.Reserve), null, patch,
      postfix: nameof(SyncAfterReserve));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(ReservationManager.Release), null, patch,
      postfix: nameof(SyncInvalidate));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(ReservationManager.ReleaseAllForTarget), null,
      patch, postfix: nameof(SyncAfterReleaseTarget));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(ReservationManager.ReleaseClaimedBy), null,
      patch, postfix: nameof(SyncInvalidate));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(ReservationManager.ReleaseAllClaimedBy), null,
      patch, postfix: nameof(SyncInvalidate));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(ReservationManager.ExposeData), null, patch,
      postfix: nameof(SyncInvalidate));

    // O(1) lookup prefixes
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(ReservationManager.IsReserved),
      new[] { typeof(LocalTargetInfo) }, patch,
      prefix: nameof(PrefixIsReserved));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(ReservationManager.ReserversOf),
      new[] { typeof(LocalTargetInfo), typeof(HashSet<Pawn>) }, patch,
      prefix: nameof(PrefixReserversOf));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(ReservationManager.IsReservedByAnyoneOf),
      new[] { typeof(LocalTargetInfo), typeof(Faction) }, patch,
      prefix: nameof(PrefixIsReservedByAnyoneOf));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(ReservationManager.TryGetReserver),
      new[] {
        typeof(LocalTargetInfo),
        typeof(Faction),
        typeof(Pawn).MakeByRefType()
      },
      patch,
      prefix: nameof(PrefixTryGetReserver));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(ReservationManager.CanReserve),
      new[] {
        typeof(Pawn),
        typeof(LocalTargetInfo),
        typeof(int),
        typeof(int),
        typeof(ReservationLayerDef),
        typeof(bool)
      },
      patch,
      prefix: nameof(PrefixCanReserveFastExit));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public override void OnWorldOrMapReset() {
    States.Clear();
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
    if (Volatile.Read(ref state.SyncedCount) != list.Count) {
      lock (state.SyncGate) {
        int currentCount = list.Count;
        if (Volatile.Read(ref state.SyncedCount) != currentCount) {
          state.Index.Rebuild(list, static r => MakeKey(r.Target));
          Volatile.Write(ref state.SyncedCount, currentCount);
        }
      }
    }
    return state.Index.GetSnapshot(MakeKey(target));
  }

  private static void SyncAfterReserve(
    ReservationManager __instance,
    bool __result) {
    if (!_active || !__result) {
      return;
    }
    ManagerState state = States.GetOrCreateValue(__instance);
    List<ReservationManager.Reservation> list = _reservationsRef!(__instance);
    lock (state.SyncGate) {
      int count = list.Count;
      if (count > 0 && state.SyncedCount == count - 1) {
        ReservationManager.Reservation added = list[count - 1];
        state.Index.Add(MakeKey(added.Target), added);
        Volatile.Write(ref state.SyncedCount, count);
        return;
      }
      Volatile.Write(ref state.SyncedCount, -1);
    }
  }

  private static void SyncAfterReleaseTarget(
    ReservationManager __instance,
    Thing t) {
    if (!_active || t == null) {
      return;
    }
    if (!States.TryGetValue(__instance, out ManagerState? state)) {
      return;
    }
    lock (state.SyncGate) {
      if (state.SyncedCount < 0) {
        return;
      }
      state.Index.RemoveAllForTarget(TargetKey.ForThing(t.thingIDNumber));
      Volatile.Write(
        ref state.SyncedCount, _reservationsRef!(__instance).Count);
    }
  }

  private static void SyncInvalidate(ReservationManager __instance) {
    if (!_active) {
      return;
    }
    if (States.TryGetValue(__instance, out ManagerState? state)) {
      Volatile.Write(ref state.SyncedCount, -1);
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
