using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using RimWorld;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Thread-safety guards for RimWorld's mechanitor bandwidth tracking,
/// <see cref="ListerBuildings"/> colonist queries,
/// <see cref="Hediff_BandNode"/> recaching, and
/// <see cref="Pawn_RelationsTracker"/> direct-relation reads so friendly
/// mechanoids never lose or flicker their overseer state during parallel
/// combat ticks.
///
/// Concurrency design (aligned with the 3-level lock DAG):
/// - <see cref="ListerBuildings"/>: Level 2 RW lock with cached immutable
///   <see cref="ListSnapshotCache{T}"/> snapshots for colonist building lists;
///   queries release the lock before filtering into fresh/empty lists instead
///   of mutating shared static result buffers.
/// - <see cref="Hediff_BandNode.RecacheBandNodes"/>: counts powered tuned band
///   nodes in a local variable and publishes count + stage atomically via
///   <see cref="Volatile.Write"/> so concurrent readers never observe a
///   transient zero bandwidth count.
/// - <see cref="Pawn_MechanitorTracker"/> &amp;
///   <see cref="MechanitorUtility"/>:
///   per-instance Level 2 <c>MechanitorSyncState</c> with optimistic versioned
///   copy-on-write swaps for <c>controlledPawns</c> (lock-free wait-free
///   reads via <see cref="Volatile.Read"/>); all stat evaluation and
///   <c>Notify_DisconnectedFromOverseer</c> calls run outside the lock to
///   prevent lock-order inversions.
/// - <see cref="Pawn_RelationsTracker.directRelations"/>: copy-on-write list
///   replacement under Level 1 <c>SimulationLock</c> when unpatched by foreign
///   mods, keeping <c>GetOverseer()</c> / <c>GetFirstDirectRelationPawn()</c>
///   wait-free and immune to mid-iteration mutation.
/// </summary>
internal static partial class ParallelHazardGuards {
  private sealed class MechanitorSyncState {
    public readonly Lock Gate = new();
    public int Version;
  }

  private static readonly List<Building> WorkerEmptyBuildingList = new(0);
  private static readonly List<Pawn> WorkerEmptyPawnResult = new(0);
  private static readonly List<Bill_Mech> WorkerEmptyMechBillList = new(0);

  // Level 2 RW lock protecting ListerBuildings colonist list mutations.
  private static readonly ReaderWriterLockSlim ListerBuildingsLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ConditionalWeakTable<
    ListerBuildings,
    ListSnapshotCache<Building>> ListerBuildingsSnapshots = new();

  // Per-mechanitor Level 2 lock + optimistic COW version counter.
  private static readonly ConditionalWeakTable<
    Pawn_MechanitorTracker,
    MechanitorSyncState> MechanitorStates = new();

  // Startup-bound FieldRefs (zero hot-path reflection).
  private static AccessTools.FieldRef<ListerBuildings, List<Building>>?
    _lbColonistRef;

  private static AccessTools.FieldRef<Hediff_BandNode, int>?
    _bandNodeCachedCountRef;
  private static AccessTools.FieldRef<Hediff_BandNode, HediffStage?>?
    _bandNodeCurStageRef;
  private static AccessTools.FieldRef<Hediff, Pawn?>? _hediffPawnRef;

  private static AccessTools.FieldRef<Pawn_MechanitorTracker, Pawn>?
    _mechPawnRef;
  private static AccessTools.FieldRef<Pawn_MechanitorTracker, List<Pawn>>?
    _mechControlledPawnsRef;
  private static AccessTools.FieldRef<
    Pawn_MechanitorTracker, List<MechanitorControlGroup>>?
    _mechControlGroupsRef;

  private static AccessTools.FieldRef<
    MechanitorControlGroup, Pawn_MechanitorTracker>? _cgTrackerRef;
  private static AccessTools.FieldRef<
    MechanitorControlGroup, List<AssignedMech>>? _cgAssignedMechsRef;

  private static AccessTools.FieldRef<
    Pawn_RelationsTracker, Pawn>? _relPawnRef;
  private static AccessTools.FieldRef<
    Pawn_RelationsTracker, List<DirectPawnRelation>>? _relDirectRef;
  private static AccessTools.FieldRef<
    Pawn_RelationsTracker, HashSet<Pawn>>? _relPawnsWithMeRef;
  private static AccessTools.FieldRef<
    Pawn_RelationsTracker, List<VirtualPawnRelation>>? _relVirtualRef;
  private static Action<Pawn_RelationsTracker>? _relGainedOrLost;

  private static bool _listerBuildingsFastPath;
  private static bool _bandNodeFastPath;
  private static bool _mechanitorFastPath;
  private static bool _relationsCowFastPath;

  // Per-worker thread-local scratch buffers (zero contention).
  [ThreadStatic]
  private static List<AssignedMech>? _workerAssignedMechs;
  [ThreadStatic]
  private static List<Pawn>? _workerMechOrderedPawns;

  private static void ClearMechanitorAndBuildingCaches() {
    ListerBuildingsSnapshots.Clear();
    MechanitorStates.Clear();
  }

  private static void ClearWorkerMechanitorBuffers() {
    ClearList(_workerAssignedMechs);
    ClearList(_workerMechOrderedPawns);
  }

  private static int PatchMechanitorAndRelationsSafety(Harmony harmony) {
    int count = 0;
    count += PatchListerBuildingsConcurrentSafety(harmony);
    count += PatchBandNodeSafety(harmony);
    count += PatchMechanitorConcurrentSafety(harmony);
    count += PatchRelationsDirectCowSafety(harmony);
    return count;
  }

  // ---- ListerBuildings (Level 2 RW + cached colonist snapshot) ----

  private static int PatchListerBuildingsConcurrentSafety(Harmony harmony) {
    Type lb = typeof(ListerBuildings);
    int count = 0;

    count += PatchWrappedGuardByName(
      harmony, lb, nameof(ListerBuildings.Add), new[] { typeof(Building) },
      nameof(EnterSimAndListerBuildingsWrite),
      nameof(ExitSimAndListerBuildingsWrite));
    count += PatchWrappedGuardByName(
      harmony, lb, nameof(ListerBuildings.Remove), new[] { typeof(Building) },
      nameof(EnterSimAndListerBuildingsWrite),
      nameof(ExitSimAndListerBuildingsWrite));
    count += PatchWrappedGuardByName(
      harmony, lb, nameof(ListerBuildings.Notify_FactionRemoved),
      new[] { typeof(Faction) },
      nameof(EnterSimAndListerBuildingsWrite),
      nameof(ExitSimAndListerBuildingsWrite));

    MethodInfo? byDef = AccessTools.Method(
      lb, nameof(ListerBuildings.AllBuildingsColonistOfDef),
      new[] { typeof(ThingDef) });
    MethodInfo? byGroup = AccessTools.Method(
      lb, nameof(ListerBuildings.AllBuildingsColonistOfGroup),
      new[] { typeof(ThingRequestGroup) });

    if (AccessTools.Field(lb, "allBuildingsColonist") != null &&
        byDef != null &&
        byGroup != null &&
        !HarmonyPatchHelper.HasForeignPatches(byDef) &&
        !HarmonyPatchHelper.HasForeignPatches(byGroup)) {
      _lbColonistRef = AccessTools.FieldRefAccess<
        ListerBuildings, List<Building>>("allBuildingsColonist");
      _listerBuildingsFastPath = true;
      count += HarmonyPatchHelper.PatchOptional(
        harmony, lb, nameof(ListerBuildings.AllBuildingsColonistOfDef),
        new[] { typeof(ThingDef) }, typeof(ParallelHazardGuards),
        prefix: nameof(PrefixAllBuildingsColonistOfDef),
        prefixPriority: Priority.First);
      count += HarmonyPatchHelper.PatchOptional(
        harmony, lb, nameof(ListerBuildings.AllBuildingsColonistOfGroup),
        new[] { typeof(ThingRequestGroup) }, typeof(ParallelHazardGuards),
        prefix: nameof(PrefixAllBuildingsColonistOfGroup),
        prefixPriority: Priority.First);
    } else {
      _listerBuildingsFastPath = false;
      count += PatchWrappedSimulationLock(
        harmony, lb, nameof(ListerBuildings.AllBuildingsColonistOfDef),
        new[] { typeof(ThingDef) });
      count += PatchWrappedSimulationLock(
        harmony, lb, nameof(ListerBuildings.AllBuildingsColonistOfGroup),
        new[] { typeof(ThingRequestGroup) });
    }

    return count;
  }

  private static void EnterSimAndListerBuildingsWrite(
    ListerBuildings __instance,
    out bool __state) {
    EnterLevel1AndWrite(ListerBuildingsLock, out __state);
    InvalidateSnapshot(ListerBuildingsSnapshots, __instance);
  }

  private static void ExitSimAndListerBuildingsWrite(
    ListerBuildings __instance,
    bool __state) {
    try {
      InvalidateSnapshot(ListerBuildingsSnapshots, __instance);
    } finally {
      ExitLevel1AndWrite(ListerBuildingsLock, __state);
    }
  }

  private static List<Building> GetColonistBuildingsSnapshot(
    ListerBuildings lb) {
    ListerBuildingsLock.EnterReadLock();
    try {
      List<Building> live = _lbColonistRef!(lb);
      return ListerBuildingsSnapshots
        .GetOrCreateValue(lb)
        .GetOrCreate(live);
    } finally {
      ListerBuildingsLock.ExitReadLock();
    }
  }

  private static bool PrefixAllBuildingsColonistOfDef(
    ListerBuildings __instance,
    ThingDef __0,
    ref List<Building> __result) {
    if (!_listerBuildingsFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      return true;
    }

    List<Building> snapshot = GetColonistBuildingsSnapshot(__instance);
    List<Building>? matches = null;
    for (int i = 0; i < snapshot.Count; i++) {
      Building b = snapshot[i];
      if (b != null && b.def == __0) {
        (matches ??= new List<Building>()).Add(b);
      }
    }
    __result = matches ?? WorkerEmptyBuildingList;
    return false;
  }

  private static bool PrefixAllBuildingsColonistOfGroup(
    ListerBuildings __instance,
    ThingRequestGroup __0,
    ref List<Building> __result) {
    if (!_listerBuildingsFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      return true;
    }

    List<Building> snapshot = GetColonistBuildingsSnapshot(__instance);
    List<Building>? matches = null;
    for (int i = 0; i < snapshot.Count; i++) {
      Building b = snapshot[i];
      if (b != null && __0.Includes(b.def)) {
        (matches ??= new List<Building>()).Add(b);
      }
    }
    __result = matches ?? WorkerEmptyBuildingList;
    return false;
  }

  // ---- Hediff_BandNode.RecacheBandNodes (atomic publish) ----

  private static int PatchBandNodeSafety(Harmony harmony) {
    Type bn = typeof(Hediff_BandNode);
    MethodInfo? recache = AccessTools.Method(
      bn, nameof(Hediff_BandNode.RecacheBandNodes), Type.EmptyTypes);
    if (recache == null) {
      return 0;
    }

    if (AccessTools.Field(bn, "cachedTunedBandNodesCount") != null &&
        AccessTools.Field(bn, "curStage") != null &&
        AccessTools.Field(typeof(Hediff), "pawn") != null &&
        !HarmonyPatchHelper.HasForeignPatches(recache)) {
      _bandNodeCachedCountRef =
        AccessTools.FieldRefAccess<Hediff_BandNode, int>(
          "cachedTunedBandNodesCount");
      _bandNodeCurStageRef =
        AccessTools.FieldRefAccess<Hediff_BandNode, HediffStage?>("curStage");
      _hediffPawnRef = AccessTools.FieldRefAccess<Hediff, Pawn?>("pawn");
      _bandNodeFastPath = true;

      return HarmonyPatchHelper.PatchOptional(
        harmony, bn, nameof(Hediff_BandNode.RecacheBandNodes),
        Type.EmptyTypes, typeof(ParallelHazardGuards),
        prefix: nameof(PrefixBandNodeRecache),
        prefixPriority: Priority.First);
    }

    _bandNodeFastPath = false;
    return PatchWrappedSimulationLock(
      harmony, bn, nameof(Hediff_BandNode.RecacheBandNodes),
      Type.EmptyTypes);
  }

  private static bool PrefixBandNodeRecache(Hediff_BandNode __instance) {
    if (!_bandNodeFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      return true;
    }

    Pawn? pawn = _hediffPawnRef!(__instance);
    int prev = Volatile.Read(ref _bandNodeCachedCountRef!(__instance));
    int count = 0;

    List<Map>? maps = Find.Maps;
    if (maps != null && pawn != null) {
      ThingDef bandNodeDef = ThingDefOf.BandNode;
      for (int m = 0; m < maps.Count; m++) {
        Map? map = maps[m];
        if (map?.listerBuildings == null) {
          continue;
        }
        List<Building> nodes =
          map.listerBuildings.AllBuildingsColonistOfDef(bandNodeDef);
        for (int i = 0; i < nodes.Count; i++) {
          Building node = nodes[i];
          if (node == null || node.Destroyed) {
            continue;
          }
          CompBandNode? compBand = node.TryGetComp<CompBandNode>();
          if (compBand == null || compBand.tunedTo != pawn) {
            continue;
          }
          CompPowerTrader? power = node.TryGetComp<CompPowerTrader>();
          if (power != null && power.PowerOn) {
            count++;
          }
        }
      }
    }

    if (prev != count) {
      HediffStage? nextStage = count > 0 ? BuildBandNodeStage(count) : null;
      Volatile.Write(ref _bandNodeCachedCountRef(__instance), count);
      Volatile.Write(ref _bandNodeCurStageRef!(__instance), nextStage);
      pawn?.mechanitor?.Notify_BandwidthChanged();
    }
    return false;
  }

  private static HediffStage BuildBandNodeStage(int count) {
    var mod = new StatModifier {
      stat = StatDefOf.MechBandwidth,
      value = count
    };
    return new HediffStage {
      statOffsets = new List<StatModifier>(1) { mod }
    };
  }

  // ---- Pawn_MechanitorTracker & MechanitorUtility ----

  private static int PatchMechanitorConcurrentSafety(Harmony harmony) {
    Type mt = typeof(Pawn_MechanitorTracker);
    Type cg = typeof(MechanitorControlGroup);
    Type mu = typeof(MechanitorUtility);
    int count = 0;

    bool fieldsBound =
      AccessTools.Field(mt, "pawn") != null &&
      AccessTools.Field(mt, "controlledPawns") != null &&
      AccessTools.Field(mt, "controlGroups") != null &&
      AccessTools.Field(cg, "tracker") != null &&
      AccessTools.Field(cg, "assignedMechs") != null;

    if (fieldsBound) {
      _mechPawnRef =
        AccessTools.FieldRefAccess<Pawn_MechanitorTracker, Pawn>("pawn");
      _mechControlledPawnsRef = AccessTools.FieldRefAccess<
        Pawn_MechanitorTracker, List<Pawn>>("controlledPawns");
      _mechControlGroupsRef = AccessTools.FieldRefAccess<
        Pawn_MechanitorTracker, List<MechanitorControlGroup>>("controlGroups");
      _cgTrackerRef = AccessTools.FieldRefAccess<
        MechanitorControlGroup, Pawn_MechanitorTracker>("tracker");
      _cgAssignedMechsRef = AccessTools.FieldRefAccess<
        MechanitorControlGroup, List<AssignedMech>>("assignedMechs");
    }

    MethodInfo? notifyBw = AccessTools.Method(
      mt, nameof(Pawn_MechanitorTracker.Notify_BandwidthChanged),
      Type.EmptyTypes);
    MethodInfo? getControlled = AccessTools.Method(
      mt, "get_ControlledPawns", Type.EmptyTypes);
    MethodInfo? getOverseen = AccessTools.Method(
      mt, "get_OverseenPawns", Type.EmptyTypes);
    MethodInfo? getActiveBills = AccessTools.Method(
      mt, "get_ActiveMechBills", Type.EmptyTypes);
    MethodInfo? undraftAll = AccessTools.Method(
      mt, nameof(Pawn_MechanitorTracker.UndraftAllMechs), Type.EmptyTypes);
    MethodInfo? getMechsOrder = AccessTools.Method(
      mu, nameof(MechanitorUtility.GetMechsInAssignedOrder),
      new[] { typeof(Pawn), typeof(List<Pawn>).MakeByRefType() });
    MethodInfo? getMechsForReading = AccessTools.Method(
      cg, "get_MechsForReading", Type.EmptyTypes);

    bool canFastPath = fieldsBound &&
      notifyBw != null && !HarmonyPatchHelper.HasForeignPatches(notifyBw) &&
      getControlled != null &&
      !HarmonyPatchHelper.HasForeignPatches(getControlled) &&
      getOverseen != null &&
      !HarmonyPatchHelper.HasForeignPatches(getOverseen) &&
      getActiveBills != null &&
      !HarmonyPatchHelper.HasForeignPatches(getActiveBills) &&
      undraftAll != null &&
      !HarmonyPatchHelper.HasForeignPatches(undraftAll) &&
      getMechsOrder != null &&
      !HarmonyPatchHelper.HasForeignPatches(getMechsOrder) &&
      getMechsForReading != null &&
      !HarmonyPatchHelper.HasForeignPatches(getMechsForReading);

    if (canFastPath) {
      _mechanitorFastPath = true;

      count += HarmonyPatchHelper.PatchOptional(
        harmony, mt, nameof(Pawn_MechanitorTracker.Notify_BandwidthChanged),
        Type.EmptyTypes, typeof(ParallelHazardGuards),
        prefix: nameof(PrefixMechNotifyBandwidthChanged),
        prefixPriority: Priority.First);
      count += HarmonyPatchHelper.PatchOptional(
        harmony, mt, "get_ControlledPawns", Type.EmptyTypes,
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixMechGetControlledPawns),
        prefixPriority: Priority.First);
      count += HarmonyPatchHelper.PatchOptional(
        harmony, mt, "get_OverseenPawns", Type.EmptyTypes,
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixMechGetOverseenPawns),
        prefixPriority: Priority.First);
      count += HarmonyPatchHelper.PatchOptional(
        harmony, mt, "get_ActiveMechBills", Type.EmptyTypes,
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixMechGetActiveMechBills),
        prefixPriority: Priority.First);
      count += HarmonyPatchHelper.PatchOptional(
        harmony, mt, nameof(Pawn_MechanitorTracker.UndraftAllMechs),
        Type.EmptyTypes, typeof(ParallelHazardGuards),
        prefix: nameof(PrefixMechUndraftAllMechs),
        prefixPriority: Priority.First);
      count += HarmonyPatchHelper.PatchOptional(
        harmony, mu, nameof(MechanitorUtility.GetMechsInAssignedOrder),
        new[] { typeof(Pawn), typeof(List<Pawn>).MakeByRefType() },
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixGetMechsInAssignedOrder),
        prefixPriority: Priority.First);
      count += HarmonyPatchHelper.PatchOptional(
        harmony, cg, "get_MechsForReading", Type.EmptyTypes,
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixControlGroupMechsForReading),
        prefixPriority: Priority.First);

      // Control group mutators lock only their owning mechanitor's Level 2
      // state.Gate (AssignPawnControlGroup may call SetWorkMode -> Level 1,
      // so wrap it at Level 1 instead).
      count += PatchWrappedSimulationLock(
        harmony, mt, nameof(Pawn_MechanitorTracker.AssignPawnControlGroup),
        new[] { typeof(Pawn), typeof(MechWorkModeDef) });
      count += PatchWrappedGuardByName(
        harmony, mt,
        nameof(Pawn_MechanitorTracker.UnassignPawnFromAnyControlGroup),
        new[] { typeof(Pawn) },
        nameof(EnterMechanitorLock), nameof(ExitMechanitorLock));
      count += PatchWrappedGuardByName(
        harmony, mt,
        "Notify_ControlGroupAmountMayChanged",
        Type.EmptyTypes,
        nameof(EnterSimAndMechanitorLock),
        nameof(ExitSimAndMechanitorLock));
      count += PatchWrappedGuardByName(
        harmony, cg, nameof(MechanitorControlGroup.Assign),
        new[] { typeof(Pawn) },
        nameof(EnterControlGroupMechanitorLock),
        nameof(ExitMechanitorLock));
      count += PatchWrappedGuardByName(
        harmony, cg, nameof(MechanitorControlGroup.TryUnassign),
        new[] { typeof(Pawn) },
        nameof(EnterControlGroupMechanitorLock),
        nameof(ExitMechanitorLock));
    } else {
      _mechanitorFastPath = false;
      count += PatchMethodsWrappedSimulationLock(
        harmony, mt,
        nameof(Pawn_MechanitorTracker.Notify_BandwidthChanged),
        "get_ControlledPawns",
        "get_OverseenPawns",
        "get_ActiveMechBills",
        nameof(Pawn_MechanitorTracker.UndraftAllMechs),
        nameof(Pawn_MechanitorTracker.AssignPawnControlGroup),
        nameof(Pawn_MechanitorTracker.UnassignPawnFromAnyControlGroup),
        "Notify_ControlGroupAmountMayChanged");
      count += PatchMethodsWrappedSimulationLock(
        harmony, mu,
        nameof(MechanitorUtility.GetMechsInAssignedOrder));
      count += PatchMethodsWrappedSimulationLock(
        harmony, cg,
        "get_MechsForReading",
        nameof(MechanitorControlGroup.Assign),
        nameof(MechanitorControlGroup.TryUnassign));
    }

    // TryGetMechsLostFromBandwidthReduction uses static tmpMechs.
    count += PatchWrappedSimulationLock(
      harmony, mu,
      nameof(MechanitorUtility.TryGetMechsLostFromBandwidthReduction),
      new[] {
        typeof(Pawn),
        typeof(int),
        typeof(List<Pawn>).MakeByRefType()
      });

    return count;
  }

  private static void EnterMechanitorLock(
    Pawn_MechanitorTracker? __instance,
    out MechanitorSyncState? __state) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      __state = null;
      return;
    }
    MechanitorSyncState state = MechanitorStates.GetOrCreateValue(__instance);
    state.Gate.Enter();
    state.Version++;
    __state = state;
  }

  private static void EnterControlGroupMechanitorLock(
    MechanitorControlGroup? __instance,
    out MechanitorSyncState? __state) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      __state = null;
      return;
    }
    Pawn_MechanitorTracker? tracker = _cgTrackerRef!(__instance);
    if (tracker == null) {
      __state = null;
      return;
    }
    MechanitorSyncState state = MechanitorStates.GetOrCreateValue(tracker);
    state.Gate.Enter();
    state.Version++;
    __state = state;
  }

  private static void ExitMechanitorLock(MechanitorSyncState? __state) {
    __state?.Gate.Exit();
  }

  private static void EnterSimAndMechanitorLock(
    Pawn_MechanitorTracker? __instance,
    out MechanitorSyncState? __state) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      __state = null;
      return;
    }
    MechanitorSyncState state = MechanitorStates.GetOrCreateValue(__instance);
    SimulationLock.Enter();
    try {
      state.Gate.Enter();
    } catch {
      SimulationLock.Exit();
      throw;
    }
    state.Version++;
    __state = state;
  }

  private static void ExitSimAndMechanitorLock(MechanitorSyncState? __state) {
    if (__state == null) {
      return;
    }
    try {
      __state.Gate.Exit();
    } finally {
      SimulationLock.Exit();
    }
  }

  private static bool PrefixMechGetControlledPawns(
    Pawn_MechanitorTracker? __instance,
    ref List<Pawn> __result) {
    if (!_mechanitorFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      return true;
    }
    __result = Volatile.Read(ref _mechControlledPawnsRef!(__instance));
    return false;
  }

  private static bool PrefixMechGetOverseenPawns(
    Pawn_MechanitorTracker? __instance,
    ref List<Pawn> __result) {
    if (!_mechanitorFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      return true;
    }
    __result = BuildOverseenPawnsSnapshot(__instance);
    return false;
  }

  private static List<Pawn> BuildOverseenPawnsSnapshot(
    Pawn_MechanitorTracker tracker) {
    Pawn? pawn = _mechPawnRef!(tracker);
    Pawn_RelationsTracker? relations = pawn?.relations;
    if (relations == null) {
      return WorkerEmptyPawnResult;
    }
    List<DirectPawnRelation> direct = GetDirectRelationsReadSafe(relations);
    List<Pawn>? result = null;
    PawnRelationDef overseerDef = PawnRelationDefOf.Overseer;
    for (int i = 0; i < direct.Count; i++) {
      DirectPawnRelation rel = direct[i];
      if (rel != null && rel.def == overseerDef && rel.otherPawn != null) {
        (result ??= new List<Pawn>()).Add(rel.otherPawn);
      }
    }
    return result ?? WorkerEmptyPawnResult;
  }

  private static bool PrefixMechGetActiveMechBills(
    Pawn_MechanitorTracker? __instance,
    ref List<Bill_Mech> __result) {
    if (!_mechanitorFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      return true;
    }
    __result = BuildActiveMechBillsSnapshot(__instance);
    return false;
  }

  private static List<Bill_Mech> BuildActiveMechBillsSnapshot(
    Pawn_MechanitorTracker tracker) {
    Pawn? pawn = _mechPawnRef!(tracker);
    List<Map>? maps = Find.Maps;
    if (pawn == null || maps == null) {
      return WorkerEmptyMechBillList;
    }

    List<Bill_Mech>? bills = null;
    for (int m = 0; m < maps.Count; m++) {
      Map? map = maps[m];
      if (map?.listerThings == null) {
        continue;
      }
      List<Thing> gestators =
        map.listerThings.ThingsInGroup(ThingRequestGroup.MechGestator);
      for (int i = 0; i < gestators.Count; i++) {
        if (gestators[i] is Building_MechGestator gestator &&
            gestator.ActiveMechBill is { } bill &&
            bill.BoundPawn == pawn) {
          (bills ??= new List<Bill_Mech>()).Add(bill);
        }
      }
    }

    if (bills == null) {
      return WorkerEmptyMechBillList;
    }
    if (bills.Count > 1) {
      bills.Sort(static (a, b) => a.StartedTick.CompareTo(b.StartedTick));
    }
    return bills;
  }

  private static bool PrefixControlGroupMechsForReading(
    MechanitorControlGroup? __instance,
    ref List<Pawn> __result) {
    if (!_mechanitorFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      return true;
    }

    Pawn_MechanitorTracker? tracker = _cgTrackerRef!(__instance);
    List<AssignedMech> assignedCopy =
      _workerAssignedMechs ??= new List<AssignedMech>(16);
    assignedCopy.Clear();
    try {
      if (tracker != null) {
        MechanitorSyncState state =
          MechanitorStates.GetOrCreateValue(tracker);
        state.Gate.Enter();
        try {
          assignedCopy.AddRange(_cgAssignedMechsRef!(__instance));
        } finally {
          state.Gate.Exit();
        }
      } else {
        assignedCopy.AddRange(_cgAssignedMechsRef!(__instance));
      }

      List<Pawn>? result = null;
      for (int i = 0; i < assignedCopy.Count; i++) {
        Pawn? p = assignedCopy[i].pawn;
        if (p != null && !p.IsGestating()) {
          (result ??= new List<Pawn>()).Add(p);
        }
      }
      __result = result ?? WorkerEmptyPawnResult;
      return false;
    } finally {
      assignedCopy.Clear();
    }
  }

  private static void SnapshotAssignedMechsUnlocked(
    Pawn_MechanitorTracker tracker,
    List<AssignedMech> outAssigned) {
    outAssigned.Clear();
    List<MechanitorControlGroup> groups = _mechControlGroupsRef!(tracker);
    for (int i = 0; i < groups.Count; i++) {
      MechanitorControlGroup? group = groups[i];
      if (group != null) {
        outAssigned.AddRange(_cgAssignedMechsRef!(group));
      }
    }
  }

  private static void FillMechsInAssignedOrder(
    Pawn_MechanitorTracker tracker,
    List<AssignedMech> scratch,
    List<Pawn> outList) {
    MechanitorSyncState state = MechanitorStates.GetOrCreateValue(tracker);
    state.Gate.Enter();
    try {
      SnapshotAssignedMechsUnlocked(tracker, scratch);
    } finally {
      state.Gate.Exit();
    }

    if (scratch.Count > 1) {
      scratch.Sort(static (a, b) =>
        b.tickAssigned.CompareTo(a.tickAssigned));
    }
    for (int i = 0; i < scratch.Count; i++) {
      Pawn? p = scratch[i].pawn;
      if (p != null) {
        outList.Add(p);
      }
    }
  }

  private static bool PrefixGetMechsInAssignedOrder(
    Pawn __0,
    ref List<Pawn> __1) {
    if (!_mechanitorFastPath || !ParallelTickContext.IsWorkerThread) {
      return true;
    }
    Pawn_MechanitorTracker? tracker = __0?.mechanitor;
    if (tracker == null || __1 == null) {
      return false;
    }
    List<AssignedMech> scratch =
      _workerAssignedMechs ??= new List<AssignedMech>(16);
    try {
      FillMechsInAssignedOrder(tracker, scratch, __1);
      return false;
    } finally {
      scratch.Clear();
    }
  }

  private static bool PrefixMechUndraftAllMechs(
    Pawn_MechanitorTracker? __instance) {
    if (!_mechanitorFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      return true;
    }
    List<AssignedMech> assigned =
      _workerAssignedMechs ??= new List<AssignedMech>(16);
    List<Pawn> ordered = _workerMechOrderedPawns ??= new List<Pawn>(16);
    ordered.Clear();
    try {
      FillMechsInAssignedOrder(__instance, assigned, ordered);
      for (int i = 0; i < ordered.Count; i++) {
        Pawn p = ordered[i];
        if (p.Drafted && p.drafter != null) {
          p.drafter.Drafted = false;
        }
      }
      return false;
    } finally {
      assigned.Clear();
      ordered.Clear();
    }
  }

  private static bool PrefixMechNotifyBandwidthChanged(
    Pawn_MechanitorTracker? __instance) {
    if (!_mechanitorFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      return true;
    }

    // 1. Update bill suspension using local snapshots so neither
    //    activeMechBills nor overseenPawns is mutated in-place.
    CheckAvailableBandwidthForBillsSafe(__instance);

    MechanitorSyncState state = MechanitorStates.GetOrCreateValue(__instance);
    List<AssignedMech> assigned =
      _workerAssignedMechs ??= new List<AssignedMech>(16);
    List<Pawn>? disconnected = null;

    try {
      for (int attempt = 0; attempt < 4; attempt++) {
        int startVer;
        List<Pawn> prevControlled;
        state.Gate.Enter();
        try {
          startVer = state.Version;
          prevControlled = Volatile.Read(
            ref _mechControlledPawnsRef!(__instance));
          SnapshotAssignedMechsUnlocked(__instance, assigned);
        } finally {
          state.Gate.Exit();
        }

        // Evaluate stats and sort strictly outside state.Gate to avoid any
        // Level 2 -> Level 1 lock inversion.
        if (assigned.Count > 1) {
          assigned.Sort(static (a, b) =>
            b.tickAssigned.CompareTo(a.tickAssigned));
        }

        float totalBandwidth = __instance.TotalBandwidth;
        float used = 0f;
        var nextControlled = new List<Pawn>(assigned.Count);
        disconnected = null;

        for (int i = assigned.Count - 1; i >= 0; i--) {
          Pawn? mech = assigned[i].pawn;
          if (mech == null) {
            continue;
          }
          used += mech.GetStatValue(StatDefOf.BandwidthCost);
          if (used <= totalBandwidth) {
            nextControlled.Add(mech);
          } else if (prevControlled.Contains(mech)) {
            (disconnected ??= new List<Pawn>(4)).Add(mech);
          }
        }

        bool committed = false;
        state.Gate.Enter();
        try {
          if (state.Version == startVer || attempt == 3) {
            state.Version++;
            Volatile.Write(
              ref _mechControlledPawnsRef!(__instance), nextControlled);
            committed = true;
          }
        } finally {
          state.Gate.Exit();
        }

        if (committed) {
          assigned.Clear();
          // Notify disconnected mechs AFTER releasing state.Gate and
          // publishing the new controlledPawns snapshot (using a local list
          // so nested Notify_BandwidthChanged calls are re-entrancy-safe).
          if (disconnected != null) {
            for (int i = 0; i < disconnected.Count; i++) {
              disconnected[i]
                .OverseerSubject?.Notify_DisconnectedFromOverseer();
            }
          }
          return false;
        }
      }
      return false;
    } finally {
      assigned.Clear();
    }
  }

  private static void CheckAvailableBandwidthForBillsSafe(
    Pawn_MechanitorTracker tracker) {
    List<Bill_Mech> bills = BuildActiveMechBillsSnapshot(tracker);
    if (bills.Count == 0) {
      return;
    }
    int totalBandwidth = tracker.TotalBandwidth;
    List<Pawn> overseen = BuildOverseenPawnsSnapshot(tracker);
    int usedFromSubjects = 0;
    for (int i = 0; i < overseen.Count; i++) {
      Pawn mech = overseen[i];
      if (!mech.IsGestating()) {
        usedFromSubjects += (int)mech.GetStatValue(StatDefOf.BandwidthCost);
      }
    }
    // Mirror vanilla HasBandwidthForBill semantics in O(B) without
    // repeated ListerThings scans per bill.
    int running = usedFromSubjects;
    bool exceeded = false;
    for (int i = 0; i < bills.Count; i++) {
      Bill_Mech bill = bills[i];
      int cost = (int)bill.BandwidthCost;
      bool canFit = !exceeded &&
        (usedFromSubjects + bill.BandwidthCost) <= totalBandwidth &&
        (running + cost) <= totalBandwidth;
      bill.suspended = !canFit;
      running += cost;
      if (running >= totalBandwidth) {
        exceeded = true;
      }
    }
  }

  // ---- Pawn_RelationsTracker.directRelations wait-free COW ----

  private static int PatchRelationsDirectCowSafety(Harmony harmony) {
    Type prt = typeof(Pawn_RelationsTracker);
    MethodInfo? addRel = AccessTools.Method(
      prt, nameof(Pawn_RelationsTracker.AddDirectRelation),
      new[] { typeof(PawnRelationDef), typeof(Pawn) });
    MethodInfo? removeRel = AccessTools.Method(
      prt, nameof(Pawn_RelationsTracker.TryRemoveDirectRelation),
      new[] { typeof(PawnRelationDef), typeof(Pawn) });
    MethodInfo? elevateRel = AccessTools.Method(
      prt, "ElevateToVirtualRelation",
      new[] { typeof(DirectPawnRelation) });

    MethodInfo? gainedOrLost = AccessTools.Method(
      prt, "GainedOrLostDirectRelation", Type.EmptyTypes);

    bool fieldsBound =
      gainedOrLost != null &&
      AccessTools.Field(prt, "pawn") != null &&
      AccessTools.Field(prt, "directRelations") != null &&
      AccessTools.Field(prt, "pawnsWithDirectRelationsWithMe") != null &&
      AccessTools.Field(prt, "virtualRelations") != null;

    bool canCow = fieldsBound &&
      addRel != null && !HarmonyPatchHelper.HasForeignPatches(addRel) &&
      removeRel != null && !HarmonyPatchHelper.HasForeignPatches(removeRel) &&
      elevateRel != null && !HarmonyPatchHelper.HasForeignPatches(elevateRel);

    int count = 0;
    if (canCow) {
      _relPawnRef =
        AccessTools.FieldRefAccess<Pawn_RelationsTracker, Pawn>("pawn");
      _relDirectRef = AccessTools.FieldRefAccess<
        Pawn_RelationsTracker, List<DirectPawnRelation>>("directRelations");
      _relPawnsWithMeRef = AccessTools.FieldRefAccess<
        Pawn_RelationsTracker, HashSet<Pawn>>(
          "pawnsWithDirectRelationsWithMe");
      _relVirtualRef = AccessTools.FieldRefAccess<
        Pawn_RelationsTracker, List<VirtualPawnRelation>>("virtualRelations");
      _relGainedOrLost =
        gainedOrLost!.CreateDelegate<Action<Pawn_RelationsTracker>>();
      _relationsCowFastPath = true;

      count += HarmonyPatchHelper.PatchOptional(
        harmony, prt, nameof(Pawn_RelationsTracker.AddDirectRelation),
        new[] { typeof(PawnRelationDef), typeof(Pawn) },
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixAddDirectRelationCow),
        finalizer: nameof(ExitSimulationLock),
        prefixPriority: Priority.First,
        finalizerPriority: Priority.Last);
      count += HarmonyPatchHelper.PatchOptional(
        harmony, prt, nameof(Pawn_RelationsTracker.TryRemoveDirectRelation),
        new[] { typeof(PawnRelationDef), typeof(Pawn) },
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixTryRemoveDirectRelationCow),
        finalizer: nameof(ExitSimulationLock),
        prefixPriority: Priority.First,
        finalizerPriority: Priority.Last);
      count += HarmonyPatchHelper.PatchOptional(
        harmony, prt, "ElevateToVirtualRelation",
        new[] { typeof(DirectPawnRelation) },
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixElevateToVirtualRelationCow),
        finalizer: nameof(ExitSimulationLock),
        prefixPriority: Priority.First,
        finalizerPriority: Priority.Last);
    } else {
      _relationsCowFastPath = false;
      count += PatchMethodsWrappedSimulationLock(
        harmony, prt,
        nameof(Pawn_RelationsTracker.AddDirectRelation),
        nameof(Pawn_RelationsTracker.TryRemoveDirectRelation),
        "ElevateToVirtualRelation",
        nameof(Pawn_RelationsTracker.GetFirstDirectRelationPawn),
        nameof(Pawn_RelationsTracker.GetDirectRelation),
        nameof(Pawn_RelationsTracker.DirectRelationExists),
        "get_DirectRelations");
    }
    return count;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static List<DirectPawnRelation> GetDirectRelationsReadSafe(
    Pawn_RelationsTracker tracker) =>
    _relationsCowFastPath
      ? Volatile.Read(ref _relDirectRef!(tracker))
      : tracker.DirectRelations;

  private static void CowAddDirectRelation(
    Pawn_RelationsTracker tracker,
    DirectPawnRelation relation) {
    List<DirectPawnRelation> current =
      Volatile.Read(ref _relDirectRef!(tracker));
    var next = new List<DirectPawnRelation>(current.Count + 1);
    next.AddRange(current);
    next.Add(relation);
    Volatile.Write(ref _relDirectRef(tracker), next);
  }

  private static bool CowRemoveDirectRelation(
    Pawn_RelationsTracker tracker,
    DirectPawnRelation target) {
    List<DirectPawnRelation> current =
      Volatile.Read(ref _relDirectRef!(tracker));
    int idx = current.IndexOf(target);
    if (idx < 0) {
      return false;
    }
    var next = new List<DirectPawnRelation>(
      current.Count > 1 ? current.Count - 1 : 0);
    for (int i = 0; i < current.Count; i++) {
      if (i != idx) {
        next.Add(current[i]);
      }
    }
    Volatile.Write(ref _relDirectRef(tracker), next);
    return true;
  }

  private static bool ContainsOtherPawn(
    List<DirectPawnRelation> list,
    Pawn otherPawn) {
    for (int i = 0; i < list.Count; i++) {
      if (list[i].otherPawn == otherPawn) {
        return true;
      }
    }
    return false;
  }

  private static void NotifyHediffsRelationAdded(
    Pawn target,
    Pawn otherPawn,
    PawnRelationDef def) {
    if (target.Dead || target.health?.hediffSet?.hediffs == null) {
      return;
    }
    List<Hediff> hediffs = target.health.hediffSet.hediffs;
    for (int i = hediffs.Count - 1; i >= 0; i--) {
      hediffs[i].Notify_RelationAdded(otherPawn, def);
    }
  }

  private static bool PrefixAddDirectRelationCow(
    Pawn_RelationsTracker? __instance,
    PawnRelationDef __0,
    Pawn __1,
    out bool __state) {
    if (!_relationsCowFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      __state = false;
      return true;
    }

    SimulationLock.Enter();
    __state = true;

    Pawn selfPawn = _relPawnRef!(__instance);
    if (__0.implied) {
      Log.Warning(
        $"Tried to directly add implied pawn relation {__0}, " +
        $"pawn={selfPawn}, otherPawn={__1}");
      return false;
    }
    if (__1 == selfPawn) {
      Log.Warning(
        $"Tried to add pawn relation {__0} with self, pawn={selfPawn}");
      return false;
    }
    if (__instance.DirectRelationExists(__0, __1)) {
      Log.Warning(
        $"Tried to add the same relation twice: {__0}, " +
        $"pawn={selfPawn}, otherPawn={__1}");
      return false;
    }

    int startTicks = Current.ProgramState == ProgramState.Playing
      ? Find.TickManager.TicksGame
      : 0;
    __0.Worker.OnRelationCreated(selfPawn, __1);

    CowAddDirectRelation(
      __instance, new DirectPawnRelation(__0, __1, startTicks));
    _relPawnsWithMeRef!(__1.relations).Add(selfPawn);

    if (__0.reflexive) {
      CowAddDirectRelation(
        __1.relations,
        new DirectPawnRelation(__0, selfPawn, startTicks));
      _relPawnsWithMeRef!(__instance).Add(__1);
    }

    _relGainedOrLost!(__instance);
    _relGainedOrLost(__1.relations);

    if (Current.ProgramState == ProgramState.Playing) {
      NotifyHediffsRelationAdded(selfPawn, __1, __0);
      NotifyHediffsRelationAdded(__1, selfPawn, __0);
    }
    return false;
  }

  private static bool PrefixTryRemoveDirectRelationCow(
    Pawn_RelationsTracker? __instance,
    PawnRelationDef __0,
    Pawn __1,
    ref bool __result,
    out bool __state) {
    if (!_relationsCowFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      __state = false;
      return true;
    }

    SimulationLock.Enter();
    __state = true;

    Pawn selfPawn = _relPawnRef!(__instance);
    if (__0.implied) {
      Log.Warning(
        $"Tried to remove implied pawn relation {__0}, " +
        $"pawn={selfPawn}, otherPawn={__1}");
      __result = false;
      return false;
    }

    List<DirectPawnRelation> list =
      Volatile.Read(ref _relDirectRef!(__instance));
    DirectPawnRelation? match = null;
    for (int i = 0; i < list.Count; i++) {
      DirectPawnRelation r = list[i];
      if (r.def == __0 && r.otherPawn == __1) {
        match = r;
        break;
      }
    }
    if (match == null) {
      __result = false;
      return false;
    }

    if (__0.reflexive) {
      List<DirectPawnRelation> otherList =
        Volatile.Read(ref _relDirectRef(__1.relations));
      DirectPawnRelation? reverseMatch = null;
      for (int i = 0; i < otherList.Count; i++) {
        DirectPawnRelation r = otherList[i];
        if (r.def == __0 && r.otherPawn == selfPawn) {
          reverseMatch = r;
          break;
        }
      }
      if (reverseMatch != null) {
        reverseMatch.def.Worker.OnRelationRemoved(__1, selfPawn);
        CowRemoveDirectRelation(__1.relations, reverseMatch);
        if (!ContainsOtherPawn(
            Volatile.Read(ref _relDirectRef(__1.relations)), selfPawn)) {
          _relPawnsWithMeRef!(__instance).Remove(__1);
        }
      }
    }

    match.def.Worker.OnRelationRemoved(selfPawn, __1);
    CowRemoveDirectRelation(__instance, match);
    if (!ContainsOtherPawn(
        Volatile.Read(ref _relDirectRef(__instance)), __1)) {
      _relPawnsWithMeRef!(__1.relations).Remove(selfPawn);
    }

    _relGainedOrLost!(__instance);
    _relGainedOrLost(__1.relations);
    __result = true;
    return false;
  }

  private static bool PrefixElevateToVirtualRelationCow(
    Pawn_RelationsTracker? __instance,
    DirectPawnRelation __0,
    out bool __state) {
    if (!_relationsCowFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      __state = false;
      return true;
    }

    SimulationLock.Enter();
    __state = true;

    RelationshipRecord record = Find.RelationshipRecords.GetOrCreateRecord(
      __0.otherPawn);
    _relVirtualRef!(__instance).Add(new VirtualPawnRelation(
      __0.def, record, __0.startTicks));
    record.AddReference(_relPawnRef!(__instance));
    CowRemoveDirectRelation(__instance, __0);
    return false;
  }
}
