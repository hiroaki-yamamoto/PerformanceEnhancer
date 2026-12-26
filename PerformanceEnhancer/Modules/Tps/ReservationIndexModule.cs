using System.Collections.ObjectModel;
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
public sealed class ReservationIndexModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-01";

  private sealed class ManagerState {
    public readonly Lock SyncGate = new();
    public readonly ReservationBucketIndex<ReservationManager.Reservation>
      Index = new();
    public int SyncedCount = -1;
    public int MutationVersion;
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

    // Mutation sync hooks (capture pre-call state so nested mutations inside
    // MapEvents or foreign patches never leave the index silently desynced).
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(ReservationManager.Reserve), null, patch,
      prefix: nameof(CaptureBeforeReserve),
      postfix: nameof(SyncAfterReserve));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(ReservationManager.Release), null, patch,
      postfix: nameof(SyncInvalidate));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(ReservationManager.ReleaseAllForTarget), null,
      patch,
      prefix: nameof(CaptureBeforeReleaseTarget),
      postfix: nameof(SyncAfterReleaseTarget));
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

    // Only short-circuit CanReserve when no foreign mod patches CanReserve
    // or Reserve, because returning false from a Prefix skips foreign
    // Harmony prefixes and transpilers (e.g., PUAHSharedStorage).
    Type[] canReserveArgs = {
      typeof(Pawn),
      typeof(LocalTargetInfo),
      typeof(int),
      typeof(int),
      typeof(ReservationLayerDef),
      typeof(bool)
    };
    MethodInfo canReserveMethod =
      HarmonyPatchHelper.RequireMethod(
        target, nameof(ReservationManager.CanReserve), canReserveArgs);
    MethodInfo reserveMethod =
      HarmonyPatchHelper.RequireMethod(
        target, nameof(ReservationManager.Reserve));
    if (!HasForeignPatches(canReserveMethod) &&
        !HasForeignPatches(reserveMethod)) {
      count += HarmonyPatchHelper.PatchRequired(
        harmony, target, nameof(ReservationManager.CanReserve),
        canReserveArgs, patch, prefix: nameof(PrefixCanReserveFastExit));
    }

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

  private readonly record struct MutationSnapshot(
    bool Tracked,
    int Version,
    int Count);

  private static bool HasForeignPatches(MethodBase method) {
    Patches? info = Harmony.GetPatchInfo(method);
    if (info == null) {
      return false;
    }
    string self = Bootstrap.PatchBootstrap.HarmonyId;
    return HasForeignOwner(info.Prefixes, self) ||
      HasForeignOwner(info.Postfixes, self) ||
      HasForeignOwner(info.Transpilers, self) ||
      HasForeignOwner(info.Finalizers, self);
  }

  private static bool HasForeignOwner(
    ReadOnlyCollection<Patch>? patches,
    string selfOwner) {
    if (patches == null) {
      return false;
    }
    for (int i = 0; i < patches.Count; i++) {
      if (!string.Equals(
          patches[i].owner, selfOwner, StringComparison.Ordinal)) {
        return true;
      }
    }
    return false;
  }

  private static void CaptureBeforeReserve(
    ReservationManager __instance,
    out MutationSnapshot __state) {
    if (!_active ||
        !States.TryGetValue(__instance, out ManagerState? state)) {
      __state = default;
      return;
    }
    lock (state.SyncGate) {
      __state = new MutationSnapshot(
        true, state.MutationVersion, state.SyncedCount);
    }
  }

  private static void SyncAfterReserve(
    ReservationManager __instance,
    bool __result,
    MutationSnapshot __state) {
    if (!_active || !__result) {
      return;
    }
    ManagerState state = States.GetOrCreateValue(__instance);
    List<ReservationManager.Reservation> list = _reservationsRef!(__instance);
    lock (state.SyncGate) {
      int count = list.Count;
      if (__state.Tracked &&
          __state.Version == state.MutationVersion &&
          __state.Count >= 0 &&
          count == __state.Count + 1 &&
          state.SyncedCount == __state.Count) {
        ReservationManager.Reservation added = list[count - 1];
        state.Index.Add(MakeKey(added.Target), added);
        state.MutationVersion++;
        Volatile.Write(ref state.SyncedCount, count);
        return;
      }
      state.MutationVersion++;
      // Any non-incremental mutation (replacement, nested release, or
      // foreign patch rewrite) must force a clean rebuild on next lookup.
      Volatile.Write(ref state.SyncedCount, -1);
    }
  }

  private static void CaptureBeforeReleaseTarget(
    ReservationManager __instance,
    out MutationSnapshot __state) {
    if (!_active ||
        !States.TryGetValue(__instance, out ManagerState? state)) {
      __state = default;
      return;
    }
    lock (state.SyncGate) {
      __state = new MutationSnapshot(
        true, state.MutationVersion, _reservationsRef!(__instance).Count);
    }
  }

  private static void SyncAfterReleaseTarget(
    ReservationManager __instance,
    Thing t,
    MutationSnapshot __state) {
    if (!_active || t == null) {
      return;
    }
    if (!States.TryGetValue(__instance, out ManagerState? state)) {
      return;
    }
    lock (state.SyncGate) {
      state.MutationVersion++;
      if (!__state.Tracked || state.SyncedCount < 0) {
        Volatile.Write(ref state.SyncedCount, -1);
        return;
      }
      int removed = state.Index.RemoveAllForTarget(
        TargetKey.ForThing(t.thingIDNumber));
      int afterCount = _reservationsRef!(__instance).Count;
      if (state.MutationVersion == __state.Version + 1 &&
          removed == __state.Count - afterCount) {
        Volatile.Write(ref state.SyncedCount, afterCount);
        return;
      }
      Volatile.Write(ref state.SyncedCount, -1);
    }
  }

  private static void SyncInvalidate(ReservationManager __instance) {
    if (!_active) {
      return;
    }
    if (States.TryGetValue(__instance, out ManagerState? state)) {
      lock (state.SyncGate) {
        state.MutationVersion++;
        Volatile.Write(ref state.SyncedCount, -1);
      }
    }
  }

  private static bool PrefixIsReserved(
    ReservationManager __instance,
    LocalTargetInfo target,
    ref bool __result) {
    if (!_active) {
      return true;
    }
    if (!target.IsValid) {
      __result = false;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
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
    Map? map = _mapRef!(__instance);
    if (map == null || reserversOut == null) {
      return true;
    }
    map.physicalInteractionReservationManager?.ReserversOf(
      target, reserversOut);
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
    if (!target.IsValid) {
      __result = false;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    ReservationManager.Reservation[] bucket = GetBucket(__instance, target);
    for (int i = 0; i < bucket.Length; i++) {
      Pawn? claimant = bucket[i].Claimant;
      if (claimant != null && claimant.Faction == faction) {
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
    if (!target.IsValid) {
      reserver = null;
      __result = false;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    ReservationManager.Reservation[] bucket = GetBucket(__instance, target);
    for (int i = 0; i < bucket.Length; i++) {
      Pawn? claimant = bucket[i].Claimant;
      if (claimant != null && claimant.Faction == faction) {
        reserver = claimant;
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
    bool ignoreOtherReservations,
    ref bool __result) {
    if (!_active || ignoreOtherReservations || claimant == null) {
      return true;
    }
    Map? map = _mapRef!(__instance);
    if (map == null || !claimant.Spawned || claimant.Map != map) {
      return true;
    }
    if (!target.IsValid || claimant.Destroyed) {
      return true;
    }
    if (target.HasThing) {
      Thing t = target.Thing;
      if (t == null || t.Destroyed || !t.Spawned || t.MapHeld != map) {
        return true;
      }
      // Buildings with interaction cells also validate the cell/edifice.
      if (t is Building b && b.def != null && b.def.hasInteractionCell) {
        return true;
      }
      int needed = stackCount == ReservationManager.StackCount_All
        ? t.stackCount
        : stackCount;
      if (needed > t.stackCount || needed <= 0) {
        return true;
      }
    } else if (stackCount != ReservationManager.StackCount_All &&
        stackCount <= 0) {
      return true;
    }
    PhysicalInteractionReservationManager phys =
      map.physicalInteractionReservationManager;
    if (phys != null &&
        phys.IsReserved(target) &&
        !phys.IsReservedBy(claimant, target)) {
      return true;
    }
    ReservationManager.Reservation[] bucket = GetBucket(__instance, target);
    if (bucket.Length == 0 && maxPawns >= 1) {
      __result = true;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }
}
