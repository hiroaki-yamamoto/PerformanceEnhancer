using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using PerformanceEnhancer.Core.Pools;
using RimWorld;
using Verse;
using Verse.AI;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Fine-grained reader-writer locks and lock-free snapshot fast paths for
/// search and combat subsystems:
/// <see cref="AttackTargetsCache"/>, <see cref="DesignationManager"/>,
/// <see cref="PawnDestinationReservationManager"/>,
/// <see cref="EnrouteManager"/>, <see cref="EntityCodex"/>, and remaining
/// <see cref="Room"/> read paths.
/// </summary>
internal static partial class ParallelHazardGuards {
  private sealed class AttackTargetsSnapshot {
    public static readonly AttackTargetsSnapshot Empty = new(
      null,
      Array.Empty<Pawn>(),
      Array.Empty<Pawn>());

    public readonly Dictionary<Faction, IAttackTarget[]>? HostileByFaction;
    public readonly Pawn[] PawnsInAggroMentalState;
    public readonly Pawn[] FactionlessHumanlikes;

    public AttackTargetsSnapshot(
      Dictionary<Faction, IAttackTarget[]>? hostileByFaction,
      Pawn[] pawnsInAggroMentalState,
      Pawn[] factionlessHumanlikes) {
      HostileByFaction = hostileByFaction;
      PawnsInAggroMentalState = pawnsInAggroMentalState;
      FactionlessHumanlikes = factionlessHumanlikes;
    }
  }

  private sealed class RoomBorderCellsSnapshot {
    public readonly long Tick;
    public readonly List<IntVec3> Cells;

    public RoomBorderCellsSnapshot(long tick, List<IntVec3> cells) {
      Tick = tick;
      Cells = cells;
    }
  }

  private static readonly List<IAttackTarget> WorkerEmptyAttackTargetList =
    new(0);
  private static readonly List<Designation> WorkerEmptyDesignationList =
    new(0);
  private static readonly List<Region> WorkerEmptyRegionList = new(0);
  private static readonly List<IntVec3> WorkerEmptyIntVec3List = new(0);

  // Level 2f pure-leaf RW lock (sibling of HiddenItemsLock; never nested
  // with HiddenItemsLock).
  private static readonly ReaderWriterLockSlim EntityCodexLock =
    new(LockRecursionPolicy.SupportsRecursion);

  // Level 3 pure-leaf RW locks (never acquire Level 1, Level 2, or another
  // Level 3 lock; writers that trigger callbacks acquire Level 1 first).
  private static readonly ReaderWriterLockSlim AttackTargetsLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim DesignationLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim PawnDestReservationLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim EnrouteLock =
    new(LockRecursionPolicy.SupportsRecursion);

  // Per-instance lock-free-read snapshot slots.
  private static readonly ConditionalWeakTable<
    AttackTargetsCache,
    VersionedSnapshotSlot<AttackTargetsSnapshot>> AttackTargetsSnapshots =
    new();
  private static readonly ConditionalWeakTable<
    Room,
    VersionedSnapshotSlot<RoomBorderCellsSnapshot>> RoomBorderSnapshots =
    new();

  // Startup-bound FieldRefs (zero hot-path reflection).
  private static AccessTools.FieldRef<AttackTargetsCache, Map>?
    _atcMapRef;
  private static AccessTools.FieldRef<
    AttackTargetsCache, Dictionary<Faction, HashSet<IAttackTarget>>>?
    _atcHostileRef;
  private static AccessTools.FieldRef<
    AttackTargetsCache, HashSet<Pawn>>? _atcAggroRef;
  private static AccessTools.FieldRef<
    AttackTargetsCache, HashSet<Pawn>>? _atcFactionlessRef;

  private static AccessTools.FieldRef<
    DesignationManager, List<Designation>[]?>? _desAtCellRef;
  private static AccessTools.FieldRef<
    DesignationManager, Dictionary<Thing, List<Designation>>>?
    _desThingDictRef;

  private static Func<PawnDestinationReservationManager, object?>?
    _destDictGetter;
  private static Func<object, int>? _destCount;
  private static TryGetDestSetDelegate? _tryGetDestSet;
  private static GetAllDestSetsDelegate? _getAllDestSets;

  private delegate bool TryGetDestSetDelegate(
    object dict,
    Faction faction,
    out List<PawnDestinationReservationManager.PawnDestinationReservation>?
      list);

  private delegate void GetAllDestSetsDelegate(
    object dict,
    List<List<PawnDestinationReservationManager.PawnDestinationReservation>>
      output);

  private static AccessTools.FieldRef<Room, List<District>>?
    _roomDistrictsRef;
  private static AccessTools.FieldRef<Room, int>? _roomCachedOpenRoofRef;
  private static AccessTools.FieldRef<Room, int>? _roomCachedExposedRef;
  private static AccessTools.FieldRef<Room, int>?
    _roomCachedExposedThresholdRef;
  private static AccessTools.FieldRef<Room, long>? _roomCachedBorderTickRef;
  private static AccessTools.FieldRef<Room, List<IntVec3>>?
    _roomCachedBorderCellsRef;
  private static AccessTools.FieldRef<Room, float>? _roomVacuumRef;
  private static bool _roomExtraFastPathsBound;

  // Per-worker TLS scratch collections for lock-free deduplication / reads.
  [ThreadStatic]
  private static List<Designation>? _workerDesTmp;
  [ThreadStatic]
  private static HashSet<Thing>? _workerRoomThingsSet;
  [ThreadStatic]
  private static List<List<
    PawnDestinationReservationManager.PawnDestinationReservation>>?
    _workerDestSetsTmp;

  private static void ClearSearchAndCombatCaches() {
    AttackTargetsSnapshots.Clear();
    RoomBorderSnapshots.Clear();
  }

  private static void ClearWorkerSearchAndCombatBuffers() {
    ClearList(_workerDesTmp);
    ClearHashSet(_workerRoomThingsSet);
    ClearList(_workerDestSetsTmp);
  }

  // ---- AttackTargetsCache (lock-free snapshot read + Level 3 write) ----

  private static int PatchAttackTargetsConcurrentSafety(Harmony harmony) {
    Type atc = typeof(AttackTargetsCache);
    int count = 0;

    bool bound =
      AccessTools.Field(atc, "map") != null &&
      AccessTools.Field(atc, "targetsHostileToFaction") != null &&
      AccessTools.Field(atc, "pawnsInAggroMentalState") != null &&
      AccessTools.Field(atc, "factionlessHumanlikes") != null;
    if (bound) {
      _atcMapRef = AccessTools.FieldRefAccess<AttackTargetsCache, Map>("map");
      _atcHostileRef = AccessTools.FieldRefAccess<
        AttackTargetsCache, Dictionary<Faction, HashSet<IAttackTarget>>>(
        "targetsHostileToFaction");
      _atcAggroRef = AccessTools.FieldRefAccess<
        AttackTargetsCache, HashSet<Pawn>>(
        "pawnsInAggroMentalState");
      _atcFactionlessRef = AccessTools.FieldRefAccess<
        AttackTargetsCache, HashSet<Pawn>>(
        "factionlessHumanlikes");
    }

    MethodInfo? getPotential = AccessTools.Method(
      atc,
      nameof(AttackTargetsCache.GetPotentialTargetsFor),
      new[] { typeof(IAttackTargetSearcher) });
    if (getPotential != null) {
      if (bound && !HarmonyPatchHelper.HasForeignPatches(getPotential)) {
        count += HarmonyPatchHelper.PatchOptional(
          harmony, atc, nameof(AttackTargetsCache.GetPotentialTargetsFor),
          new[] { typeof(IAttackTargetSearcher) },
          typeof(ParallelHazardGuards),
          prefix: nameof(PrefixAttackTargetsGetPotential),
          prefixPriority: Priority.First);
      } else {
        count += PatchWrappedSimulationLockWithPostfix(
          harmony, atc, nameof(AttackTargetsCache.GetPotentialTargetsFor),
          new[] { typeof(IAttackTargetSearcher) },
          nameof(SnapshotAttackTargetListPostfix));
      }
    }

    count += PatchWrappedGuardByName(
      harmony, atc, "RegisterTarget", new[] { typeof(IAttackTarget) },
      nameof(EnterSimAndAttackTargetsWrite),
      nameof(ExitSimAndAttackTargetsWrite));
    count += PatchWrappedGuardByName(
      harmony, atc, "DeregisterTarget", new[] { typeof(IAttackTarget) },
      nameof(EnterSimAndAttackTargetsWrite),
      nameof(ExitSimAndAttackTargetsWrite));
    count += PatchWrappedGuardByName(
      harmony, atc, nameof(AttackTargetsCache.UpdateTarget),
      new[] { typeof(IAttackTarget) },
      nameof(EnterSimAndAttackTargetsWrite),
      nameof(ExitSimAndAttackTargetsWrite));
    count += PatchWrappedGuardByName(
      harmony, atc, nameof(AttackTargetsCache.Notify_FactionHostilityChanged),
      new[] { typeof(Faction), typeof(Faction) },
      nameof(EnterSimAndAttackTargetsWrite),
      nameof(ExitSimAndAttackTargetsWrite));
    count += PatchWrappedGuardByName(
      harmony, atc, "Notify_FactionAdded", new[] { typeof(Faction) },
      nameof(EnterSimAndAttackTargetsWrite),
      nameof(ExitSimAndAttackTargetsWrite));
    count += PatchWrappedGuardByName(
      harmony, atc, "Notify_FactionRemoved", new[] { typeof(Faction) },
      nameof(EnterSimAndAttackTargetsWrite),
      nameof(ExitSimAndAttackTargetsWrite));

    return count;
  }

  private static void EnterSimAndAttackTargetsWrite(
    AttackTargetsCache __instance,
    out bool __state) {
    EnterLevel1AndWrite(AttackTargetsLock, out __state);
    if (__state &&
        __instance != null &&
        AttackTargetsSnapshots.TryGetValue(
          __instance, out var slot)) {
      slot.BeginWrite();
    }
  }

  private static void ExitSimAndAttackTargetsWrite(
    AttackTargetsCache __instance,
    bool __state) {
    try {
      if (__instance != null &&
          AttackTargetsSnapshots.TryGetValue(
            __instance, out var slot)) {
        // Match main-thread invalidation without touching _activeWriters.
        if (__state) {
          slot.EndWrite();
        } else {
          slot.Invalidate();
        }
      }
    } finally {
      ExitLevel1AndWrite(AttackTargetsLock, __state);
    }
  }

  private static AttackTargetsSnapshot GetAttackTargetsSnapshot(
    AttackTargetsCache cache) {
    VersionedSnapshotSlot<AttackTargetsSnapshot> slot =
      AttackTargetsSnapshots.GetOrCreateValue(cache);

    // Wait-free fast path: single volatile load, zero locks.
    AttackTargetsSnapshot? existing = slot.Current;
    if (existing != null) {
      return existing;
    }

    // Cache miss: copy raw target arrays under pure Level 3 read lock with
    // zero external callbacks, then release before filtering.
    AttackTargetsSnapshot built;
    long version;
    AttackTargetsLock.EnterReadLock();
    try {
      existing = slot.Current;
      if (existing != null) {
        return existing;
      }
      version = slot.CaptureVersion();
      built = BuildAttackTargetsSnapshotUnlocked(cache);
      slot.TryPublish(version, built);
      return built;
    } finally {
      AttackTargetsLock.ExitReadLock();
    }
  }

  private static AttackTargetsSnapshot BuildAttackTargetsSnapshotUnlocked(
    AttackTargetsCache cache) {
    Dictionary<Faction, HashSet<IAttackTarget>> hostile =
      _atcHostileRef!(cache);
    HashSet<Pawn> aggro = _atcAggroRef!(cache);
    HashSet<Pawn> factionless = _atcFactionlessRef!(cache);

    Dictionary<Faction, IAttackTarget[]>? hostileCopy = null;
    if (hostile != null && hostile.Count > 0) {
      hostileCopy = new Dictionary<Faction, IAttackTarget[]>(hostile.Count);
      foreach (var pair in hostile) {
        HashSet<IAttackTarget> set = pair.Value;
        hostileCopy[pair.Key] = set == null || set.Count == 0
          ? Array.Empty<IAttackTarget>()
          : CopySetToArray(set);
      }
    }

    Pawn[] aggroCopy = aggro == null || aggro.Count == 0
      ? Array.Empty<Pawn>()
      : CopySetToArray(aggro);
    Pawn[] factionlessCopy =
      factionless == null || factionless.Count == 0
        ? Array.Empty<Pawn>()
        : CopySetToArray(factionless);

    if (hostileCopy == null &&
        aggroCopy.Length == 0 &&
        factionlessCopy.Length == 0) {
      return AttackTargetsSnapshot.Empty;
    }
    return new AttackTargetsSnapshot(hostileCopy, aggroCopy, factionlessCopy);
  }

  private static T[] CopySetToArray<T>(HashSet<T> set) {
    var arr = new T[set.Count];
    set.CopyTo(arr);
    return arr;
  }

  private static bool PrefixAttackTargetsGetPotential(
    AttackTargetsCache __instance,
    IAttackTargetSearcher th,
    ref List<IAttackTarget> __result) {
    if (!ParallelTickContext.IsWorkerThread ||
        __instance == null ||
        th == null) {
      return true;
    }

    Thing? searcherThing = th.Thing;
    if (searcherThing == null) {
      __result = WorkerEmptyAttackTargetList;
      return false;
    }

    // Grab immutable target arrays with zero lock held across GenHostility
    // or MapPawns.SpawnedPawnsInFaction calls.
    AttackTargetsSnapshot snapshot = GetAttackTargetsSnapshot(__instance);
    List<IAttackTarget>? results = null;

    Faction? searcherFaction = searcherThing.Faction;
    if (searcherFaction != null &&
        snapshot.HostileByFaction != null &&
        snapshot.HostileByFaction.TryGetValue(
          searcherFaction, out IAttackTarget[]? hostileTargets)) {
      for (int i = 0; i < hostileTargets.Length; i++) {
        IAttackTarget target = hostileTargets[i];
        Thing? targetThing = target?.Thing;
        if (targetThing != null &&
            GenHostility.HostileTo(searcherThing, targetThing)) {
          (results ??= new List<IAttackTarget>()).Add(target!);
        }
      }
    }

    Pawn[] aggro = snapshot.PawnsInAggroMentalState;
    for (int i = 0; i < aggro.Length; i++) {
      Pawn target = aggro[i];
      if (target != null && GenHostility.HostileTo(searcherThing, target)) {
        (results ??= new List<IAttackTarget>()).Add(target);
      }
    }

    Pawn[] factionless = snapshot.FactionlessHumanlikes;
    for (int i = 0; i < factionless.Length; i++) {
      Pawn target = factionless[i];
      if (target != null && GenHostility.HostileTo(searcherThing, target)) {
        (results ??= new List<IAttackTarget>()).Add(target);
      }
    }

    if (th is Pawn pawn) {
      Map? map = _atcMapRef!(__instance);
      if (map?.mapPawns != null) {
        if (PrisonBreakUtility.IsPrisonBreaking(pawn) &&
            pawn.guest != null) {
          List<Pawn> wardens =
            map.mapPawns.SpawnedPawnsInFaction(pawn.guest.HostFaction);
          AppendHostilePawns(searcherThing, wardens, ref results);
        }
        if (ModsConfig.IdeologyActive &&
            SlaveRebellionUtility.IsRebelling(pawn)) {
          List<Pawn> masters =
            map.mapPawns.SpawnedPawnsInFaction(pawn.Faction);
          AppendHostilePawns(searcherThing, masters, ref results);
        }
      }
    }

    __result = results ?? WorkerEmptyAttackTargetList;
    return false;
  }

  private static void AppendHostilePawns(
    Thing searcherThing,
    List<Pawn>? candidates,
    ref List<IAttackTarget>? results) {
    if (candidates == null) {
      return;
    }
    int count = candidates.Count;
    for (int i = 0; i < count; i++) {
      Pawn p = candidates[i];
      if (p != null && GenHostility.HostileTo(searcherThing, p)) {
        (results ??= new List<IAttackTarget>()).Add(p);
      }
    }
  }

  // ---- DesignationManager (pure Level 3 leaf RW + TLS buffer) ----

  private static int PatchDesignationConcurrentSafety(Harmony harmony) {
    Type des = typeof(DesignationManager);
    int count = 0;

    bool bound =
      AccessTools.Field(des, "designationsAtCell") != null &&
      AccessTools.Field(des, "thingDesignations") != null;
    if (bound) {
      _desAtCellRef = AccessTools.FieldRefAccess<
        DesignationManager, List<Designation>[]?>("designationsAtCell");
      _desThingDictRef = AccessTools.FieldRefAccess<
        DesignationManager, Dictionary<Thing, List<Designation>>>(
        "thingDesignations");
    }

    count += PatchWrappedGuardByName(
      harmony, des, nameof(DesignationManager.AddDesignation),
      new[] { typeof(Designation) },
      nameof(EnterSimAndDesignationWrite),
      nameof(ExitSimAndDesignationWrite));
    count += PatchWrappedGuardByName(
      harmony, des, nameof(DesignationManager.RemoveDesignation),
      new[] { typeof(Designation) },
      nameof(EnterSimAndDesignationWrite),
      nameof(ExitSimAndDesignationWrite));
    count += PatchWrappedGuardByName(
      harmony, des, nameof(DesignationManager.TryRemoveDesignation),
      new[] { typeof(IntVec3), typeof(DesignationDef) },
      nameof(EnterSimAndDesignationWrite),
      nameof(ExitSimAndDesignationWrite));
    count += PatchWrappedGuardByName(
      harmony, des, nameof(DesignationManager.RemoveAllDesignationsOn),
      new[] { typeof(Thing), typeof(bool) },
      nameof(EnterSimAndDesignationWrite),
      nameof(ExitSimAndDesignationWrite));
    count += PatchWrappedGuardByName(
      harmony, des, nameof(DesignationManager.TryRemoveDesignationOn),
      new[] { typeof(Thing), typeof(DesignationDef) },
      nameof(EnterSimAndDesignationWrite),
      nameof(ExitSimAndDesignationWrite));
    count += PatchWrappedGuardByName(
      harmony, des, nameof(DesignationManager.RemoveAllDesignationsOfDef),
      new[] { typeof(DesignationDef) },
      nameof(EnterSimAndDesignationWrite),
      nameof(ExitSimAndDesignationWrite));

    MethodInfo? allAt = AccessTools.Method(
      des, nameof(DesignationManager.AllDesignationsAt),
      new[] { typeof(IntVec3) });
    if (allAt != null) {
      if (bound && !HarmonyPatchHelper.HasForeignPatches(allAt)) {
        count += HarmonyPatchHelper.PatchOptional(
          harmony, des, nameof(DesignationManager.AllDesignationsAt),
          new[] { typeof(IntVec3) },
          typeof(ParallelHazardGuards),
          prefix: nameof(PrefixDesignationAllAt),
          prefixPriority: Priority.First);
      } else {
        count += PatchWrappedSimulationLock(
          harmony, des, nameof(DesignationManager.AllDesignationsAt),
          new[] { typeof(IntVec3) });
      }
    }

    return count;
  }

  private static void EnterSimAndDesignationWrite(out bool __state) =>
    EnterLevel1AndWrite(DesignationLock, out __state);

  private static void ExitSimAndDesignationWrite(bool __state) =>
    ExitLevel1AndWrite(DesignationLock, __state);

  private static bool PrefixDesignationAllAt(
    DesignationManager __instance,
    IntVec3 c,
    ref List<Designation> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }

    Map? map = __instance.map;
    if (map == null) {
      __result = WorkerEmptyDesignationList;
      return false;
    }

    // Read ThingGrid snapshot OUTSIDE DesignationLock so DesignationLock
    // remains a pure Level 3 leaf lock with zero nested lock acquisitions.
    List<Thing>? things = map.thingGrid?.ThingsListAt(c);
    List<Designation> buffer = _workerDesTmp ??= new List<Designation>(4);
    buffer.Clear();

    int cellIdx = map.cellIndices.CellToIndex(c);
    DesignationLock.EnterReadLock();
    try {
      List<Designation>[]? cellTable = _desAtCellRef!(__instance);
      if (cellTable != null && (uint)cellIdx < (uint)cellTable.Length) {
        List<Designation>? cellList = cellTable[cellIdx];
        if (cellList != null && cellList.Count > 0) {
          buffer.AddRange(cellList);
        }
      }

      if (things != null && things.Count > 0) {
        Dictionary<Thing, List<Designation>> thingDict =
          _desThingDictRef!(__instance);
        if (thingDict != null && thingDict.Count > 0) {
          int thingCount = things.Count;
          for (int i = 0; i < thingCount; i++) {
            Thing t = things[i];
            if (t != null &&
                thingDict.TryGetValue(t, out List<Designation>? list) &&
                list != null &&
                list.Count > 0) {
              buffer.AddRange(list);
            }
          }
        }
      }
    } finally {
      DesignationLock.ExitReadLock();
    }

    __result = buffer;
    return false;
  }

  // ---- PawnDestinationReservationManager (pure Level 3 leaf RW) ----

  private static int PatchPawnDestReservationConcurrentSafety(
    Harmony harmony) {
    Type pdrm = typeof(PawnDestinationReservationManager);
    int count = 0;

    bool bound = TryBindPawnDestReservationFields(pdrm);

    // Reserve calls Pawn_JobTracker.EndCurrentJob and GenHostility.HostileTo,
    // so it must acquire Level 1 -> Level 3 write in strict order.
    count += PatchWrappedGuardByName(
      harmony, pdrm, nameof(PawnDestinationReservationManager.Reserve),
      null,
      nameof(EnterSimAndPawnDestWrite),
      nameof(ExitSimAndPawnDestWrite));

    // Pure dictionary/list mutators with zero external callbacks.
    count += PatchMethodsWrappedGuard(
      harmony,
      pdrm,
      nameof(EnterPawnDestWrite),
      nameof(ExitPawnDestWrite),
      nameof(PawnDestinationReservationManager.ReleaseAllObsoleteClaimedBy),
      nameof(PawnDestinationReservationManager.ReleaseAllClaimedBy),
      nameof(PawnDestinationReservationManager.ReleaseClaimedBy),
      nameof(PawnDestinationReservationManager.Notify_FactionRemoved),
      nameof(PawnDestinationReservationManager.ObsoleteAllClaimedBy));

    // Non-mutating read fast paths replace GetPawnDestinationSetFor's lazy
    // dictionary insertion with TryGetValue under Level 3 read lock.
    count += PatchPawnDestRead(
      harmony, pdrm,
      nameof(PawnDestinationReservationManager.MostRecentReservationFor),
      new[] { typeof(Pawn) },
      bound, nameof(PrefixPawnDestMostRecent));
    count += PatchPawnDestRead(
      harmony, pdrm,
      nameof(PawnDestinationReservationManager.FirstObsoleteReservationFor),
      new[] { typeof(Pawn) },
      bound, nameof(PrefixPawnDestFirstObsoleteCell));
    count += PatchPawnDestRead(
      harmony, pdrm,
      nameof(PawnDestinationReservationManager.FirstObsoleteReservationJobFor),
      new[] { typeof(Pawn) },
      bound, nameof(PrefixPawnDestFirstObsoleteJob));
    count += PatchPawnDestRead(
      harmony, pdrm,
      nameof(PawnDestinationReservationManager.IsReserved),
      new[] { typeof(IntVec3) },
      bound, nameof(PrefixPawnDestIsReservedCell));
    count += PatchPawnDestRead(
      harmony, pdrm,
      nameof(PawnDestinationReservationManager.IsReserved),
      new[] { typeof(IntVec3), typeof(Pawn).MakeByRefType() },
      bound, nameof(PrefixPawnDestIsReservedOut));
    count += PatchPawnDestRead(
      harmony, pdrm,
      nameof(PawnDestinationReservationManager.CanReserve),
      new[] { typeof(IntVec3), typeof(Pawn), typeof(bool) },
      bound, nameof(PrefixPawnDestCanReserve));
    count += PatchPawnDestRead(
      harmony, pdrm,
      nameof(PawnDestinationReservationManager.FirstReserverOf),
      new[] { typeof(IntVec3), typeof(Faction) },
      bound, nameof(PrefixPawnDestFirstReserverOf));

    return count;
  }

  private static bool TryBindPawnDestReservationFields(Type pdrm) {
    FieldInfo? dictField = AccessTools.Field(pdrm, "reservedDestinations");
    Type? setType = pdrm.GetNestedType(
      "PawnDestinationSet", BindingFlags.Public | BindingFlags.NonPublic);
    if (dictField == null || setType == null) {
      return false;
    }

    FieldInfo? listField = AccessTools.Field(setType, "list");
    if (listField == null) {
      return false;
    }

    Type dictType = dictField.FieldType;
    MethodInfo? countGetter = AccessTools.PropertyGetter(dictType, "Count");
    MethodInfo? tryGet = AccessTools.Method(
      dictType, "TryGetValue",
      new[] { typeof(Faction), setType.MakeByRefType() });
    PropertyInfo? valuesProp = AccessTools.Property(dictType, "Values");
    if (countGetter == null || tryGet == null || valuesProp == null) {
      return false;
    }

    _destDictGetter =
      CreateFieldGetter<PawnDestinationReservationManager, object?>(dictField);
    _destCount = CreatePropertyIntGetter(dictType, countGetter);
    _tryGetDestSet = CreateTryGetDestSetDelegate(dictType, setType, tryGet,
      listField);
    _getAllDestSets = CreateGetAllDestSetsDelegate(
      dictType, setType, valuesProp.GetGetMethod()!, listField);
    return true;
  }

  private static Func<object, int> CreatePropertyIntGetter(
    Type ownerType,
    MethodInfo getter) {
    var dm = new System.Reflection.Emit.DynamicMethod(
      $"PE_GetInt_{ownerType.Name}_{getter.Name}",
      typeof(int),
      new[] { typeof(object) },
      typeof(ParallelHazardGuards).Module,
      skipVisibility: true);
    var il = dm.GetILGenerator();
    il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
    il.Emit(System.Reflection.Emit.OpCodes.Castclass, ownerType);
    il.Emit(System.Reflection.Emit.OpCodes.Callvirt, getter);
    il.Emit(System.Reflection.Emit.OpCodes.Ret);
    return dm.CreateDelegate<Func<object, int>>();
  }

  private static TryGetDestSetDelegate CreateTryGetDestSetDelegate(
    Type dictType,
    Type setType,
    MethodInfo tryGet,
    FieldInfo listField) {
    var dm = new System.Reflection.Emit.DynamicMethod(
      "PE_TryGetDestSetList",
      typeof(bool),
      new[] {
        typeof(object),
        typeof(Faction),
        typeof(List<
          PawnDestinationReservationManager.PawnDestinationReservation>)
          .MakeByRefType()
      },
      typeof(ParallelHazardGuards).Module,
      skipVisibility: true);
    var il = dm.GetILGenerator();
    var setLoc = il.DeclareLocal(setType);
    var missLabel = il.DefineLabel();

    il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
    il.Emit(System.Reflection.Emit.OpCodes.Castclass, dictType);
    il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
    il.Emit(System.Reflection.Emit.OpCodes.Ldloca, setLoc);
    il.Emit(System.Reflection.Emit.OpCodes.Callvirt, tryGet);
    il.Emit(System.Reflection.Emit.OpCodes.Brfalse, missLabel);

    il.Emit(System.Reflection.Emit.OpCodes.Ldloc, setLoc);
    il.Emit(System.Reflection.Emit.OpCodes.Brfalse, missLabel);

    il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
    il.Emit(System.Reflection.Emit.OpCodes.Ldloc, setLoc);
    il.Emit(System.Reflection.Emit.OpCodes.Ldfld, listField);
    il.Emit(System.Reflection.Emit.OpCodes.Stind_Ref);
    il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_1);
    il.Emit(System.Reflection.Emit.OpCodes.Ret);

    il.MarkLabel(missLabel);
    il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
    il.Emit(System.Reflection.Emit.OpCodes.Ldnull);
    il.Emit(System.Reflection.Emit.OpCodes.Stind_Ref);
    il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_0);
    il.Emit(System.Reflection.Emit.OpCodes.Ret);

    return dm.CreateDelegate<TryGetDestSetDelegate>();
  }

  private static GetAllDestSetsDelegate CreateGetAllDestSetsDelegate(
    Type dictType,
    Type setType,
    MethodInfo valuesGetter,
    FieldInfo listField) {
    Type enumerableType = typeof(IEnumerable<>).MakeGenericType(setType);
    Type enumeratorType = typeof(IEnumerator<>).MakeGenericType(setType);
    MethodInfo getEnum = enumerableType.GetMethod("GetEnumerator")!;
    MethodInfo getCurrent = enumeratorType.GetProperty("Current")!
      .GetGetMethod()!;
    MethodInfo moveNext = typeof(System.Collections.IEnumerator)
      .GetMethod("MoveNext")!;
    MethodInfo dispose = typeof(IDisposable).GetMethod("Dispose")!;
    MethodInfo listAdd = typeof(List<List<
      PawnDestinationReservationManager.PawnDestinationReservation>>)
      .GetMethod("Add")!;

    var dm = new System.Reflection.Emit.DynamicMethod(
      "PE_GetAllDestSetLists",
      typeof(void),
      new[] {
        typeof(object),
        typeof(List<List<
          PawnDestinationReservationManager.PawnDestinationReservation>>)
      },
      typeof(ParallelHazardGuards).Module,
      skipVisibility: true);
    var il = dm.GetILGenerator();
    var enumLoc = il.DeclareLocal(enumeratorType);
    var setLoc = il.DeclareLocal(setType);
    var loopCheck = il.DefineLabel();
    var loopBody = il.DefineLabel();
    var doneLabel = il.DefineLabel();

    il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
    il.Emit(System.Reflection.Emit.OpCodes.Castclass, dictType);
    il.Emit(System.Reflection.Emit.OpCodes.Callvirt, valuesGetter);
    il.Emit(System.Reflection.Emit.OpCodes.Callvirt, getEnum);
    il.Emit(System.Reflection.Emit.OpCodes.Stloc, enumLoc);

    il.BeginExceptionBlock();
    il.Emit(System.Reflection.Emit.OpCodes.Br, loopCheck);

    il.MarkLabel(loopBody);
    il.Emit(System.Reflection.Emit.OpCodes.Ldloc, enumLoc);
    il.Emit(System.Reflection.Emit.OpCodes.Callvirt, getCurrent);
    il.Emit(System.Reflection.Emit.OpCodes.Stloc, setLoc);
    il.Emit(System.Reflection.Emit.OpCodes.Ldloc, setLoc);
    il.Emit(System.Reflection.Emit.OpCodes.Brfalse, loopCheck);
    il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
    il.Emit(System.Reflection.Emit.OpCodes.Ldloc, setLoc);
    il.Emit(System.Reflection.Emit.OpCodes.Ldfld, listField);
    il.Emit(System.Reflection.Emit.OpCodes.Callvirt, listAdd);

    il.MarkLabel(loopCheck);
    il.Emit(System.Reflection.Emit.OpCodes.Ldloc, enumLoc);
    il.Emit(System.Reflection.Emit.OpCodes.Callvirt, moveNext);
    il.Emit(System.Reflection.Emit.OpCodes.Brtrue, loopBody);
    il.Emit(System.Reflection.Emit.OpCodes.Leave, doneLabel);

    il.BeginFinallyBlock();
    var skipDispose = il.DefineLabel();
    il.Emit(System.Reflection.Emit.OpCodes.Ldloc, enumLoc);
    il.Emit(System.Reflection.Emit.OpCodes.Brfalse, skipDispose);
    il.Emit(System.Reflection.Emit.OpCodes.Ldloc, enumLoc);
    il.Emit(System.Reflection.Emit.OpCodes.Callvirt, dispose);
    il.MarkLabel(skipDispose);
    il.EndExceptionBlock();

    il.MarkLabel(doneLabel);
    il.Emit(System.Reflection.Emit.OpCodes.Ret);

    return dm.CreateDelegate<GetAllDestSetsDelegate>();
  }

  private static int PatchPawnDestRead(
    Harmony harmony,
    Type pdrm,
    string name,
    Type[] args,
    bool bound,
    string prefixName) {
    MethodInfo? m = AccessTools.Method(pdrm, name, args);
    if (m == null) {
      return 0;
    }
    if (bound && !HarmonyPatchHelper.HasForeignPatches(m)) {
      return HarmonyPatchHelper.PatchOptional(
        harmony, pdrm, name, args,
        typeof(ParallelHazardGuards),
        prefix: prefixName,
        prefixPriority: Priority.First);
    }
    return PatchWrappedSimulationLock(harmony, pdrm, name, args);
  }

  private static void EnterSimAndPawnDestWrite(out bool __state) =>
    EnterLevel1AndWrite(PawnDestReservationLock, out __state);

  private static void ExitSimAndPawnDestWrite(bool __state) =>
    ExitLevel1AndWrite(PawnDestReservationLock, __state);

  private static void EnterPawnDestWrite(out bool __state) =>
    EnterWrite(PawnDestReservationLock, out __state);

  private static void ExitPawnDestWrite(bool __state) =>
    ExitWrite(PawnDestReservationLock, __state);

  private static bool PrefixPawnDestMostRecent(
    PawnDestinationReservationManager __instance,
    Pawn p,
    ref PawnDestinationReservationManager.PawnDestinationReservation?
      __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    Faction? faction = p?.Faction;
    if (faction == null) {
      __result = null;
      return false;
    }
    PawnDestReservationLock.EnterReadLock();
    try {
      object? dict = _destDictGetter!(__instance);
      if (dict != null &&
          _tryGetDestSet!(dict, faction, out var list) &&
          list != null) {
        for (int i = 0; i < list.Count; i++) {
          var res = list[i];
          if (res.claimant == p && !res.obsolete) {
            __result = res;
            return false;
          }
        }
      }
      __result = null;
      return false;
    } finally {
      PawnDestReservationLock.ExitReadLock();
    }
  }

  private static bool PrefixPawnDestFirstObsoleteCell(
    PawnDestinationReservationManager __instance,
    Pawn p,
    ref IntVec3 __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    Faction? faction = p?.Faction;
    if (faction == null) {
      __result = IntVec3.Invalid;
      return false;
    }
    PawnDestReservationLock.EnterReadLock();
    try {
      object? dict = _destDictGetter!(__instance);
      if (dict != null &&
          _tryGetDestSet!(dict, faction, out var list) &&
          list != null) {
        for (int i = 0; i < list.Count; i++) {
          var res = list[i];
          if (res.claimant == p && res.obsolete) {
            __result = res.target;
            return false;
          }
        }
      }
      __result = IntVec3.Invalid;
      return false;
    } finally {
      PawnDestReservationLock.ExitReadLock();
    }
  }

  private static bool PrefixPawnDestFirstObsoleteJob(
    PawnDestinationReservationManager __instance,
    Pawn p,
    ref Job? __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    Faction? faction = p?.Faction;
    if (faction == null) {
      __result = null;
      return false;
    }
    PawnDestReservationLock.EnterReadLock();
    try {
      object? dict = _destDictGetter!(__instance);
      if (dict != null &&
          _tryGetDestSet!(dict, faction, out var list) &&
          list != null) {
        for (int i = 0; i < list.Count; i++) {
          var res = list[i];
          if (res.claimant == p && res.obsolete) {
            __result = res.job;
            return false;
          }
        }
      }
      __result = null;
      return false;
    } finally {
      PawnDestReservationLock.ExitReadLock();
    }
  }

  private static bool PrefixPawnDestIsReservedCell(
    PawnDestinationReservationManager __instance,
    IntVec3 loc,
    ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = IsDestReservedUnlocked(__instance, loc, out _);
    return false;
  }

  private static bool PrefixPawnDestIsReservedOut(
    PawnDestinationReservationManager __instance,
    IntVec3 loc,
    out Pawn? claimant,
    ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      claimant = null;
      return true;
    }
    __result = IsDestReservedUnlocked(__instance, loc, out claimant);
    return false;
  }

  private static bool IsDestReservedUnlocked(
    PawnDestinationReservationManager manager,
    IntVec3 loc,
    out Pawn? claimant) {
    PawnDestReservationLock.EnterReadLock();
    try {
      object? dict = _destDictGetter!(manager);
      if (dict == null || _destCount!(dict) == 0) {
        claimant = null;
        return false;
      }
      var sets = _workerDestSetsTmp ??= new List<List<
        PawnDestinationReservationManager.PawnDestinationReservation>>(8);
      sets.Clear();
      try {
        _getAllDestSets!(dict, sets);
        for (int s = 0; s < sets.Count; s++) {
          var list = sets[s];
          if (list == null) {
            continue;
          }
          for (int i = 0; i < list.Count; i++) {
            var res = list[i];
            if (res.target == loc) {
              claimant = res.claimant;
              return true;
            }
          }
        }
      } finally {
        sets.Clear();
      }
      claimant = null;
      return false;
    } finally {
      PawnDestReservationLock.ExitReadLock();
    }
  }

  private static bool CanReserveDestUnlocked(
    object dict,
    IntVec3 c,
    Faction? faction,
    Pawn? searcher,
    bool draftedOnly) {
    if (faction == null) {
      return true;
    }
    if (!_tryGetDestSet!(dict, faction, out var list) || list == null) {
      return true;
    }
    for (int i = 0; i < list.Count; i++) {
      var res = list[i];
      if (res.target == c &&
          (searcher == null || res.claimant != searcher) &&
          (!draftedOnly || res.claimant.Drafted)) {
        return false;
      }
    }
    return true;
  }

  private static bool PrefixPawnDestCanReserve(
    PawnDestinationReservationManager __instance,
    IntVec3 c,
    Pawn searcher,
    bool draftedOnly,
    ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    Faction? searcherFaction = searcher?.Faction;
    if (searcherFaction == null) {
      __result = true;
      return false;
    }

    if (searcherFaction != Faction.OfPlayer) {
      PawnDestReservationLock.EnterReadLock();
      try {
        object? dict = _destDictGetter!(__instance);
        __result = dict == null ||
          _destCount!(dict) == 0 ||
          CanReserveDestUnlocked(
            dict, c, searcherFaction, searcher, draftedOnly);
        return false;
      } finally {
        PawnDestReservationLock.ExitReadLock();
      }
    }

    // Filter non-hostile factions outside Level 3 PawnDestReservationLock so
    // any foreign Faction.HostileTo patch can never invert lock order.
    List<Faction> nonHostile = ThreadStaticLists<Faction>.Rent();
    try {
      List<Faction> factions = Find.FactionManager.AllFactionsListForReading;
      for (int i = 0; i < factions.Count; i++) {
        Faction f = factions[i];
        if (!f.HostileTo(searcherFaction)) {
          nonHostile.Add(f);
        }
      }

      PawnDestReservationLock.EnterReadLock();
      try {
        object? dict = _destDictGetter!(__instance);
        if (dict == null || _destCount!(dict) == 0) {
          __result = true;
          return false;
        }
        for (int i = 0; i < nonHostile.Count; i++) {
          if (!CanReserveDestUnlocked(
              dict, c, nonHostile[i], searcher, draftedOnly)) {
            __result = false;
            return false;
          }
        }
        __result = true;
        return false;
      } finally {
        PawnDestReservationLock.ExitReadLock();
      }
    } finally {
      ThreadStaticLists<Faction>.Return(nonHostile);
    }
  }

  private static bool PrefixPawnDestFirstReserverOf(
    PawnDestinationReservationManager __instance,
    IntVec3 c,
    Faction faction,
    ref Pawn? __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    if (faction == null) {
      __result = null;
      return false;
    }
    PawnDestReservationLock.EnterReadLock();
    try {
      object? dict = _destDictGetter!(__instance);
      if (dict != null &&
          _tryGetDestSet!(dict, faction, out var list) &&
          list != null) {
        for (int i = 0; i < list.Count; i++) {
          var res = list[i];
          if (res.target == c) {
            __result = res.claimant;
            return false;
          }
        }
      }
      __result = null;
      return false;
    } finally {
      PawnDestReservationLock.ExitReadLock();
    }
  }

  // ---- EnrouteManager (pure Level 3 leaf RW) ----

  private static int PatchEnrouteConcurrentSafety(Harmony harmony) {
    Type em = typeof(EnrouteManager);
    int count = 0;

    // Writers invoking MapEvents or interrupting pawns hold Level 1 ->
    // Level 3 write in strict order.
    count += PatchMethodsWrappedGuard(
      harmony,
      em,
      nameof(EnterSimAndEnrouteWrite),
      nameof(ExitSimAndEnrouteWrite),
      nameof(EnrouteManager.AddEnroute),
      nameof(EnrouteManager.ReleaseFor),
      nameof(EnrouteManager.ReleaseAllClaimedBy),
      nameof(EnrouteManager.InterruptEnroutePawns));

    // Pure dictionary/tracker writers with zero callbacks.
    count += PatchMethodsWrappedGuard(
      harmony,
      em,
      nameof(EnterEnrouteWrite),
      nameof(ExitEnrouteWrite),
      nameof(EnrouteManager.Notify_ContainerDespawned),
      nameof(EnrouteManager.SendReservations));

    // Pure read-only queries.
    count += PatchMethodsWrappedGuard(
      harmony,
      em,
      nameof(EnterEnrouteRead),
      nameof(ExitEnrouteRead),
      nameof(EnrouteManager.GetEnroute),
      nameof(EnrouteManager.AnyEnrouteTo));

    return count;
  }

  private static void EnterSimAndEnrouteWrite(out bool __state) =>
    EnterLevel1AndWrite(EnrouteLock, out __state);

  private static void ExitSimAndEnrouteWrite(bool __state) =>
    ExitLevel1AndWrite(EnrouteLock, __state);

  private static void EnterEnrouteWrite(out bool __state) =>
    EnterWrite(EnrouteLock, out __state);

  private static void ExitEnrouteWrite(bool __state) =>
    ExitWrite(EnrouteLock, __state);

  private static void EnterEnrouteRead(out bool __state) =>
    EnterRead(EnrouteLock, out __state);

  private static void ExitEnrouteRead(bool __state) =>
    ExitRead(EnrouteLock, __state);

  // ---- EntityCodex (Level 2f pure-leaf RW; sibling of HiddenItemsLock) ----

  private static int PatchEntityCodexConcurrentSafety(Harmony harmony) {
    Type ec = typeof(EntityCodex);
    int count = 0;

    // SetDiscovered(List<...>, ...) calls both EntityCodex.SetDiscovered and
    // HiddenItemsManager.SetDiscovered; keep it on Level 1 SimulationLock
    // only so EntityCodexLock and HiddenItemsLock never nest.
    count += PatchWrappedSimulationLock(
      harmony,
      ec,
      nameof(EntityCodex.SetDiscovered),
      new[] {
        typeof(List<EntityCodexEntryDef>),
        typeof(ThingDef),
        typeof(Thing)
      });

    // Single-entry SetDiscovered sends signals/messages/letters; acquire
    // Level 1 -> Level 2f write in strict order.
    count += PatchWrappedGuardByName(
      harmony,
      ec,
      nameof(EntityCodex.SetDiscovered),
      new[] { typeof(EntityCodexEntryDef), typeof(ThingDef), typeof(Thing) },
      nameof(EnterSimAndEntityCodexWrite),
      nameof(ExitSimAndEntityCodexWrite));

    // Pure dictionary/set readers (no HiddenItemsLock or SimulationLock).
    count += PatchAllWrappedGuard(
      harmony,
      ec,
      nameof(EntityCodex.Discovered),
      nameof(EnterEntityCodexRead),
      nameof(ExitEntityCodexRead));
    count += PatchAllWrappedGuard(
      harmony,
      ec,
      nameof(EntityCodex.Hidden),
      nameof(EnterEntityCodexRead),
      nameof(ExitEntityCodexRead));

    return count;
  }

  private static void EnterSimAndEntityCodexWrite(out bool __state) =>
    EnterLevel1AndWrite(EntityCodexLock, out __state);

  private static void ExitSimAndEntityCodexWrite(bool __state) =>
    ExitLevel1AndWrite(EntityCodexLock, __state);

  private static void EnterEntityCodexRead(out bool __state) =>
    EnterRead(EntityCodexLock, out __state);

  private static void ExitEntityCodexRead(bool __state) =>
    ExitRead(EntityCodexLock, __state);

  // ---- Room remaining read paths (Level 2 RoomStatsLock + snapshots) ----

  private static bool TryBindRoomExtraFastPaths() {
    Type room = typeof(Room);
    if (AccessTools.Field(room, "districts") == null ||
        AccessTools.Field(room, "cachedOpenRoofCount") == null ||
        AccessTools.Field(room, "cachedExposedCount") == null ||
        AccessTools.Field(room, "cachedExposedThreshold") == null ||
        AccessTools.Field(room, "cachedBorderCellsTick") == null ||
        AccessTools.Field(room, "cachedBorderCells") == null ||
        AccessTools.Field(room, "vacuum") == null) {
      return false;
    }

    _roomDistrictsRef =
      AccessTools.FieldRefAccess<Room, List<District>>("districts");
    _roomCachedOpenRoofRef =
      AccessTools.FieldRefAccess<Room, int>("cachedOpenRoofCount");
    _roomCachedExposedRef =
      AccessTools.FieldRefAccess<Room, int>("cachedExposedCount");
    _roomCachedExposedThresholdRef =
      AccessTools.FieldRefAccess<Room, int>("cachedExposedThreshold");
    _roomCachedBorderTickRef =
      AccessTools.FieldRefAccess<Room, long>("cachedBorderCellsTick");
    _roomCachedBorderCellsRef =
      AccessTools.FieldRefAccess<Room, List<IntVec3>>("cachedBorderCells");
    _roomVacuumRef = AccessTools.FieldRefAccess<Room, float>("vacuum");
    return true;
  }

  private static void InvalidateRoomBorderSnapshot(Room? room) {
    if (room != null &&
        RoomBorderSnapshots.TryGetValue(room, out var slot)) {
      slot.Invalidate();
    }
  }

  private static List<Region> BuildRoomRegionsSnapshot(Room room) {
    RoomStatsLock.EnterReadLock();
    try {
      List<District> districts = _roomDistrictsRef!(room);
      if (districts == null || districts.Count == 0) {
        return WorkerEmptyRegionList;
      }
      List<Region>? result = null;
      int dCount = districts.Count;
      for (int i = 0; i < dCount; i++) {
        List<Region> regions = districts[i].Regions;
        if (regions == null) {
          continue;
        }
        int rCount = regions.Count;
        for (int j = 0; j < rCount; j++) {
          (result ??= new List<Region>()).Add(regions[j]);
        }
      }
      return result ?? WorkerEmptyRegionList;
    } finally {
      RoomStatsLock.ExitReadLock();
    }
  }

  private static bool PrefixRoomGetRegions(
    Room __instance,
    ref List<Region> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = BuildRoomRegionsSnapshot(__instance);
    return false;
  }

  private static bool PrefixRoomGetContainedAndAdjacentThings(
    Room __instance,
    ref List<Thing> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }

    // Release RoomStatsLock before reading Region.ListerThings (Level 3b).
    List<Region> regions = BuildRoomRegionsSnapshot(__instance);
    if (regions.Count == 0) {
      __result = WorkerEmptyThingList;
      return false;
    }

    HashSet<Thing> seen = _workerRoomThingsSet ??= new HashSet<Thing>();
    seen.Clear();
    List<Thing>? result = null;
    try {
      int rCount = regions.Count;
      for (int i = 0; i < rCount; i++) {
        List<Thing>? allThings = regions[i]?.ListerThings?.AllThings;
        if (allThings == null) {
          continue;
        }
        int tCount = allThings.Count;
        for (int j = 0; j < tCount; j++) {
          Thing t = allThings[j];
          if (seen.Add(t)) {
            (result ??= new List<Thing>()).Add(t);
          }
        }
      }
    } finally {
      seen.Clear();
    }

    __result = result ?? WorkerEmptyThingList;
    return false;
  }

  private static bool PrefixRoomGetBorderCellsCached(
    Room __instance,
    ref IEnumerable<IntVec3> __result,
    out bool __state) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      __state = false;
      return true;
    }

    long now = GenTicks.TicksGame;
    var slot = RoomBorderSnapshots.GetOrCreateValue(__instance);
    RoomBorderCellsSnapshot? existing = slot.Current;
    if (existing != null && now - existing.Tick <= 120L) {
      __result = existing.Cells;
      __state = false;
      return false;
    }

    // Check vanilla cachedBorderCells under RoomStatsLock read before
    // escalating to Level 1 -> Level 2 write on a genuine 120-tick rebuild.
    RoomStatsLock.EnterReadLock();
    try {
      long version = slot.CaptureVersion();
      long cachedTick = _roomCachedBorderTickRef!(__instance);
      if (now - cachedTick <= 120L) {
        List<IntVec3> live = _roomCachedBorderCellsRef!(__instance);
        List<IntVec3> copy = live == null || live.Count == 0
          ? WorkerEmptyIntVec3List
          : new List<IntVec3>(live);
        slot.TryPublish(
          version, new RoomBorderCellsSnapshot(cachedTick, copy));
        __result = copy;
        __state = false;
        return false;
      }
    } finally {
      RoomStatsLock.ExitReadLock();
    }

    EnterLevel1AndWrite(RoomStatsLock, out __state);
    if (__state) {
      slot.BeginWrite();
    }
    return true;
  }

  private static void PostfixRoomGetBorderCellsCached(
    Room __instance,
    bool __state,
    ref IEnumerable<IntVec3>? __result) {
    if (!__state || __instance == null || __result == null) {
      return;
    }
    if (__result is List<IntVec3> list) {
      __result = list.Count == 0
        ? WorkerEmptyIntVec3List
        : new List<IntVec3>(list);
      return;
    }
    var copy = new List<IntVec3>(__result);
    __result = copy.Count == 0 ? WorkerEmptyIntVec3List : copy;
  }

  private static void ExitRoomBorderCellsWrite(
    Room __instance,
    bool __state) {
    try {
      if (__state &&
          __instance != null &&
          RoomBorderSnapshots.TryGetValue(__instance, out var slot)) {
        slot.EndWrite();
      }
    } finally {
      ExitLevel1AndWrite(RoomStatsLock, __state);
    }
  }

  private static bool PrefixRoomGetVacuum(
    Room __instance,
    ref float __result,
    out bool __state) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      __state = false;
      return true;
    }

    // Biome is immutable per map; short-circuit non-vacuum maps before
    // acquiring RoomStatsLock.
    Map? map = __instance.Map;
    if (map?.Biome == null || !map.Biome.inVacuum) {
      __result = 0f;
      __state = false;
      return false;
    }

    RoomStatsLock.EnterReadLock();
    try {
      // Fast path for non-doorway, non-space-exposed rooms with a clean
      // exposed-count cache (avoids mutating cachedExposed* or vacuum).
      if (!__instance.IsDoorway && !__instance.TouchesMapEdge) {
        int threshold = _roomCachedExposedThresholdRef!(__instance);
        if (threshold > 0 &&
            threshold <= 1 &&
            _roomCachedExposedRef!(__instance) == 0) {
          float vac = _roomVacuumRef!(__instance);
          __result = vac > 0.01f ? vac : 0f;
          __state = false;
          return false;
        }
      }
    } finally {
      RoomStatsLock.ExitReadLock();
    }

    EnterLevel1AndWrite(RoomStatsLock, out __state);
    return true;
  }

  private static bool PrefixRoomOpenRoofCountStopAt(
    Room __instance,
    ref int __result,
    out bool __state) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      __state = false;
      return true;
    }

    RoomStatsLock.EnterReadLock();
    try {
      int cached = _roomCachedOpenRoofRef!(__instance);
      if (cached != -1) {
        __result = cached;
        __state = false;
        return false;
      }
    } finally {
      RoomStatsLock.ExitReadLock();
    }

    EnterLevel1AndWrite(RoomStatsLock, out __state);
    return true;
  }

  private static bool PrefixRoomExposedCountStopAt(
    Room __instance,
    int threshold,
    ref int __result,
    out bool __state) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      __state = false;
      return true;
    }

    RoomStatsLock.EnterReadLock();
    try {
      int cachedThreshold = _roomCachedExposedThresholdRef!(__instance);
      if (cachedThreshold > 0 && cachedThreshold <= threshold) {
        __result = _roomCachedExposedRef!(__instance);
        __state = false;
        return false;
      }
    } finally {
      RoomStatsLock.ExitReadLock();
    }

    EnterLevel1AndWrite(RoomStatsLock, out __state);
    return true;
  }

  private static void EnterSimAndRoomStatsWriteWithBorderInvalidate(
    Room __instance,
    out bool __state) {
    InvalidateRoomBorderSnapshot(__instance);
    EnterLevel1AndWrite(RoomStatsLock, out __state);
    InvalidateRoomBorderSnapshot(__instance);
  }

  private static void ExitRoomStatsWriteWithBorderInvalidate(
    Room __instance,
    bool __state) {
    try {
      InvalidateRoomBorderSnapshot(__instance);
    } finally {
      ExitLevel1AndWrite(RoomStatsLock, __state);
    }
  }
}
