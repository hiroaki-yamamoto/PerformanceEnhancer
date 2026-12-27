using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using RimWorld;
using Verse;
using Verse.AI;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Concurrent reader-writer guards, cached immutable list snapshots, and
/// simulation-lock-free fast paths for hot RimWorld subsystems
/// (<see cref="ThingGrid"/>, <see cref="ListerThings"/>,
/// <see cref="Pawn_PathFollower"/>, <see cref="PawnCapacitiesHandler"/>,
/// <see cref="Room"/>, <see cref="MapPawns"/>,
/// <see cref="ReservationManager"/>, sibling reservation managers,
/// <see cref="TaleManager"/>, <see cref="HiddenItemsManager"/>,
/// <see cref="ListerMergeables"/>, and <see cref="ResourceCounter"/>).
/// </summary>
internal static partial class ParallelHazardGuards {
  private const int PatherNeedNewPathIntervalTicks = 30;

  private delegate bool TryReadCachedCapacityDelegate(
    PawnCapacitiesHandler handler,
    PawnCapacityDef capacity,
    out float value);

  // Per-instance snapshot caches (invalidated on every write, even on main
  // thread, and cleared on world/map reset).
  private static readonly ConditionalWeakTable<ListerThings,
    ListSnapshotCache<Thing>> ListerThingsSnapshots = new();
  private static readonly ConditionalWeakTable<MapPawns,
    ListSnapshotCache<Pawn>> MapPawnsSpawnedSnapshots = new();
  private static readonly ConditionalWeakTable<ListerMergeables,
    ListSnapshotCache<Thing>> ListerMergeablesSnapshots = new();
  private static readonly ConditionalWeakTable<ReservationManager,
    ListSnapshotCache<ReservationManager.Reservation>> ReservationSnapshots =
      new();

  // Per-Pawn_PathFollower Level 2a locks.
  private static readonly ConditionalWeakTable<Pawn_PathFollower, Lock>
    PatherLocks = new();

  // Startup-bound FieldRefs and fast-path delegates (no hot-path reflection).
  private static AccessTools.FieldRef<Pawn_PathFollower, Pawn>?
    _patherPawnRef;
  private static AccessTools.FieldRef<Pawn_PathFollower, bool>?
    _patherMovingRef;
  private static AccessTools.FieldRef<Pawn_PathFollower, int>?
    _patherLastMovedTickRef;
  private static AccessTools.FieldRef<Pawn_PathFollower, bool>?
    _patherCachedWillCollideRef;
  private static AccessTools.FieldRef<Pawn_PathFollower, Pawn?>?
    _patherLastBlockerRef;
  private static Action<Pawn_PathFollower>? _patherTrySetMovePercent;
  private static Func<Pawn_PathFollower, IntVec3, bool, bool, bool>?
    _patherWillCollideAt;
  private static Func<Pawn_PathFollower, bool>? _patherAtDestination;
  private static Func<Pawn_PathFollower, float>? _patherCostToPayThisTick;
  private static bool _patherFastPathEnabled;

  private static TryReadCachedCapacityDelegate? _tryReadCachedCapacity;

  private static AccessTools.FieldRef<Room, bool>? _roomStatsDirtyRef;
  private static AccessTools.FieldRef<Room, RoomRoleDef>? _roomRoleRef;
  private static AccessTools.FieldRef<Room, DefMap<RoomStatDef, float>?>?
    _roomStatsRef;

  private static AccessTools.FieldRef<MapPawns, List<Pawn>>?
    _mapPawnsSpawnedRef;
  private static AccessTools.FieldRef<ThingGrid, Map>? _thingGridMapRef;
  private static AccessTools.FieldRef<
    ReservationManager, List<ReservationManager.Reservation>>?
    _reservationsListRef;

  private static void ClearConcurrentSnapshotCaches() {
    ListerThingsSnapshots.Clear();
    MapPawnsSpawnedSnapshots.Clear();
    ListerMergeablesSnapshots.Clear();
    ReservationSnapshots.Clear();
    PatherLocks.Clear();
  }

  // ---- Level 3a: ThingGrid concurrent reads ----

  private static int PatchThingGridConcurrentSafety(Harmony harmony) {
    Type tg = typeof(ThingGrid);
    int count = 0;

    count += PatchWrappedGuardByName(
      harmony, tg, nameof(ThingGrid.Register), new[] { typeof(Thing) },
      nameof(EnterSimAndThingGridWrite), nameof(ExitSimAndThingGridWrite));
    count += PatchWrappedGuardByName(
      harmony, tg, "RegisterInCell",
      new[] { typeof(Thing), typeof(IntVec3) },
      nameof(EnterSimAndThingGridWrite), nameof(ExitSimAndThingGridWrite));
    count += PatchWrappedGuardByName(
      harmony, tg, nameof(ThingGrid.Deregister),
      new[] { typeof(Thing), typeof(bool) },
      nameof(EnterSimAndThingGridWrite), nameof(ExitSimAndThingGridWrite));
    count += PatchWrappedGuardByName(
      harmony, tg, "DeregisterInCell",
      new[] { typeof(Thing), typeof(IntVec3) },
      nameof(EnterSimAndThingGridWrite), nameof(ExitSimAndThingGridWrite));

    count += PatchWrappedGuardByName(
      harmony, tg, nameof(ThingGrid.ThingsListAt), new[] { typeof(IntVec3) },
      nameof(EnterThingGridRead), nameof(ExitThingGridRead),
      postfix: nameof(SnapshotCellThingListPostfix));
    count += PatchWrappedGuardByName(
      harmony, tg, nameof(ThingGrid.ThingsListAtFast),
      new[] { typeof(IntVec3) },
      nameof(EnterThingGridRead), nameof(ExitThingGridRead),
      postfix: nameof(SnapshotCellThingListPostfix));
    count += PatchWrappedGuardByName(
      harmony, tg, nameof(ThingGrid.ThingsListAtFast), new[] { typeof(int) },
      nameof(EnterThingGridRead), nameof(ExitThingGridRead),
      postfix: nameof(SnapshotCellThingListPostfix));
    count += PatchWrappedGuardByName(
      harmony, tg, nameof(ThingGrid.ThingAt),
      new[] { typeof(IntVec3), typeof(ThingCategory) },
      nameof(EnterThingGridRead), nameof(ExitThingGridRead));
    count += PatchWrappedGuardByName(
      harmony, tg, nameof(ThingGrid.ThingAt),
      new[] { typeof(IntVec3), typeof(ThingDef) },
      nameof(EnterThingGridRead), nameof(ExitThingGridRead));

    if (AccessTools.Field(tg, "map") != null) {
      _thingGridMapRef = AccessTools.FieldRefAccess<ThingGrid, Map>("map");
      MethodInfo? thingsAt = AccessTools.Method(
        tg, nameof(ThingGrid.ThingsAt), new[] { typeof(IntVec3) });
      if (thingsAt != null &&
          !HarmonyPatchHelper.HasForeignPatches(thingsAt)) {
        count += HarmonyPatchHelper.PatchOptional(
          harmony, tg, nameof(ThingGrid.ThingsAt),
          new[] { typeof(IntVec3) }, typeof(ParallelHazardGuards),
          prefix: nameof(PrefixThingGridThingsAt),
          prefixPriority: Priority.First);
      }
    }

    return count;
  }

  private static bool PrefixThingGridThingsAt(
    ThingGrid __instance,
    IntVec3 c,
    ref IEnumerable<Thing> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    Map? map = _thingGridMapRef!(__instance);
    if (map == null || !c.InBounds(map)) {
      __result = WorkerEmptyThingList;
      return false;
    }
    __result = __instance.ThingsListAtFast(c);
    return false;
  }

  private static void EnterSimAndThingGridWrite(out bool __state) =>
    EnterLevel1AndWrite(ThingGridLock, out __state);

  private static void ExitSimAndThingGridWrite(bool __state) =>
    ExitLevel1AndWrite(ThingGridLock, __state);

  private static void EnterThingGridRead(out bool __state) =>
    EnterRead(ThingGridLock, out __state);

  private static void ExitThingGridRead(bool __state) =>
    ExitRead(ThingGridLock, __state);

  // ---- Level 3b: ListerThings concurrent reads + cached snapshots ----

  private static int PatchListerThingsConcurrentSafety(Harmony harmony) {
    Type lt = typeof(ListerThings);
    int count = 0;

    count += PatchWrappedGuardByName(
      harmony, lt, nameof(ListerThings.Add), new[] { typeof(Thing) },
      nameof(EnterSimAndListerThingsWrite),
      nameof(ExitSimAndListerThingsWrite));
    count += PatchWrappedGuardByName(
      harmony, lt, nameof(ListerThings.Remove), new[] { typeof(Thing) },
      nameof(EnterSimAndListerThingsWrite),
      nameof(ExitSimAndListerThingsWrite));
    count += PatchWrappedGuardByName(
      harmony, lt, nameof(ListerThings.Clear), Type.EmptyTypes,
      nameof(EnterSimAndListerThingsWrite),
      nameof(ExitSimAndListerThingsWrite));
    count += PatchWrappedGuardByName(
      harmony, lt, nameof(ListerThings.ThingsMatching),
      new[] { typeof(ThingRequest) },
      nameof(EnterListerThingsRead), nameof(ExitListerThingsRead),
      postfix: nameof(SnapshotListerThingListPostfix));
    count += PatchWrappedGuardByName(
      harmony, lt, "get_AllThings", Type.EmptyTypes,
      nameof(EnterListerThingsRead), nameof(ExitListerThingsRead),
      postfix: nameof(SnapshotListerThingListPostfix));
    count += PatchWrappedGuardByName(
      harmony, lt, nameof(ListerThings.AnyThingWithDef),
      new[] { typeof(ThingDef) },
      nameof(EnterListerThingsRead), nameof(ExitListerThingsRead));
    count += PatchWrappedGuardByName(
      harmony, lt, nameof(ListerThings.Contains),
      new[] { typeof(Thing) },
      nameof(EnterListerThingsRead), nameof(ExitListerThingsRead));
    // GetAllThings invokes caller Predicate<Thing> validators which may
    // acquire Level 1 SimulationLock, so guard it at Level 1.
    count += PatchAllWrappedSimulationLock(
      harmony, lt, nameof(ListerThings.GetAllThings));

    return count;
  }

  private static void EnterSimAndListerThingsWrite(
    ListerThings __instance,
    out bool __state) {
    EnterLevel1AndWrite(ListerThingsLock, out __state);
    if (__instance != null &&
        ListerThingsSnapshots.TryGetValue(
          __instance, out ListSnapshotCache<Thing>? cache)) {
      cache.Invalidate();
    }
  }

  private static void ExitSimAndListerThingsWrite(
    ListerThings __instance,
    bool __state) {
    try {
      if (__instance != null &&
          ListerThingsSnapshots.TryGetValue(
            __instance, out ListSnapshotCache<Thing>? cache)) {
        cache.Invalidate();
      }
    } finally {
      ExitLevel1AndWrite(ListerThingsLock, __state);
    }
  }

  private static void EnterListerThingsRead(out bool __state) =>
    EnterRead(ListerThingsLock, out __state);

  private static void ExitListerThingsRead(bool __state) =>
    ExitRead(ListerThingsLock, __state);

  private static void SnapshotListerThingListPostfix(
    ListerThings __instance,
    ref List<Thing>? __result) {
    if (!ParallelTickContext.IsWorkerThread || __result == null) {
      return;
    }
    if (__result.Count == 0) {
      __result = WorkerEmptyThingList;
      return;
    }
    __result = ListerThingsSnapshots
      .GetOrCreateValue(__instance)
      .GetOrCreate(__result);
  }

  // ---- Level 2a: Pawn_PathFollower per-instance lock & PatherTick fast ----

  private static int PatchPathFollowerConcurrentSafety(Harmony harmony) {
    Type pf = typeof(Pawn_PathFollower);
    int count = 0;

    // Bind pawn ref unconditionally (even when foreign patches disable the
    // fast path) so PrefixPatherTick can skip pawns killed or despawned
    // between Pawn.Tick's Spawned check and acquiring SimulationLock.
    _patherPawnRef = AccessTools.Field(pf, "pawn") != null
      ? AccessTools.FieldRefAccess<Pawn_PathFollower, Pawn>("pawn")
      : null;

    _patherFastPathEnabled = TryBindPathFollowerFastPath(pf);

    count += PatchWrappedGuardByName(
      harmony, pf, nameof(Pawn_PathFollower.PatherTick), Type.EmptyTypes,
      nameof(PrefixPatherTick), nameof(ExitPatherTick));

    count += PatchMethodsWrappedGuard(
      harmony,
      pf,
      nameof(EnterSimAndPatherLock),
      nameof(ExitSimAndPatherLock),
      nameof(Pawn_PathFollower.StartPath),
      nameof(Pawn_PathFollower.StopDead),
      nameof(Pawn_PathFollower.ResetToCurrentPosition),
      "SetNewPathRequest",
      "DisposeAndClearCurPathRequest",
      "DisposeAndClearCurPath");

    return count;
  }

  private static bool TryBindPathFollowerFastPath(Type pf) {
    MethodInfo? tickMethod = AccessTools.Method(
      pf, nameof(Pawn_PathFollower.PatherTick), Type.EmptyTypes);
    if (tickMethod == null ||
        HarmonyPatchHelper.HasForeignPatches(tickMethod)) {
      return false;
    }
    if (_patherPawnRef == null ||
        AccessTools.Field(pf, "moving") == null ||
        AccessTools.Field(pf, "lastMovedTick") == null ||
        AccessTools.Field(pf, "cachedWillCollideNextCell") == null ||
        AccessTools.Field(pf, "lastBlocker") == null) {
      return false;
    }

    MethodInfo? trySetMove = AccessTools.Method(
      pf, "TrySetMovePercent", Type.EmptyTypes);
    MethodInfo? willCollide = AccessTools.Method(
      pf, "WillCollideWithPawnAt",
      new[] { typeof(IntVec3), typeof(bool), typeof(bool) });
    MethodInfo? atDest = AccessTools.Method(
      pf, "AtDestinationPosition", Type.EmptyTypes);
    MethodInfo? costThisTick = AccessTools.Method(
      pf, "CostToPayThisTick", Type.EmptyTypes);
    if (trySetMove == null ||
        willCollide == null ||
        atDest == null ||
        costThisTick == null) {
      return false;
    }

    _patherMovingRef = AccessTools.FieldRefAccess<Pawn_PathFollower, bool>(
      "moving");
    _patherLastMovedTickRef =
      AccessTools.FieldRefAccess<Pawn_PathFollower, int>("lastMovedTick");
    _patherCachedWillCollideRef =
      AccessTools.FieldRefAccess<Pawn_PathFollower, bool>(
        "cachedWillCollideNextCell");
    _patherLastBlockerRef =
      AccessTools.FieldRefAccess<Pawn_PathFollower, Pawn?>("lastBlocker");

    _patherTrySetMovePercent =
      AccessTools.MethodDelegate<Action<Pawn_PathFollower>>(trySetMove);
    _patherWillCollideAt =
      AccessTools.MethodDelegate<
        Func<Pawn_PathFollower, IntVec3, bool, bool, bool>>(willCollide);
    _patherAtDestination =
      AccessTools.MethodDelegate<Func<Pawn_PathFollower, bool>>(atDest);
    _patherCostToPayThisTick =
      AccessTools.MethodDelegate<Func<Pawn_PathFollower, float>>(costThisTick);
    return true;
  }

  private static void EnterSimAndPatherLock(
    Pawn_PathFollower __instance,
    out Lock? __state) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      __state = null;
      return;
    }
    Lock patherLock = PatherLocks.GetOrCreateValue(__instance);
    SimulationLock.Enter();
    try {
      patherLock.Enter();
    } catch {
      SimulationLock.Exit();
      throw;
    }
    __state = patherLock;
  }

  private static void ExitSimAndPatherLock(Lock? __state) {
    if (__state == null) {
      return;
    }
    try {
      __state.Exit();
    } finally {
      SimulationLock.Exit();
    }
  }

  private static bool PrefixPatherTick(
    Pawn_PathFollower __instance,
    out Lock? __state) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      __state = null;
      return true;
    }

    Lock patherLock = PatherLocks.GetOrCreateValue(__instance);

    if (_patherFastPathEnabled) {
      // Acquire ONLY the per-pawn Level 2a lock first; handles idle pawns
      // and mid-cell walking ticks completely concurrently across all cores
      // without ever touching SimulationLock.
      patherLock.Enter();
      try {
        if (TryRunPatherTickFastPath(__instance)) {
          __state = null;
          return false;
        }
      } finally {
        patherLock.Exit();
      }
    }

    // Slow path (cell transition, arrival, path request, collision, or
    // 30-tick NeedNewPath check): acquire Level 1 -> Level 2a in strict order.
    SimulationLock.Enter();
    try {
      patherLock.Enter();
    } catch {
      SimulationLock.Exit();
      throw;
    }
    __state = patherLock;
    return IsPatherPawnValid(__instance);
  }

  private static bool IsPatherPawnValid(Pawn_PathFollower pather) {
    if (_patherPawnRef == null) {
      return true;
    }
    Pawn? pawn = _patherPawnRef(pather);
    return pawn != null &&
      !pawn.Destroyed &&
      !pawn.Dead &&
      pawn.Spawned &&
      pawn.Map != null &&
      pawn.stances != null;
  }

  private static void ExitPatherTick(Lock? __state) {
    if (__state == null) {
      return;
    }
    try {
      __state.Exit();
    } finally {
      SimulationLock.Exit();
    }
  }

  private static bool TryRunPatherTickFastPath(Pawn_PathFollower pather) {
    Pawn? pawn = _patherPawnRef!(pather);
    if (pawn == null ||
        pawn.Destroyed ||
        pawn.Dead ||
        !pawn.Spawned ||
        pawn.Map == null ||
        pawn.stances == null) {
      return false;
    }
    if (pawn.RaceProps.doesntMove || pather.debugDisabled) {
      return true;
    }

    // Check current-cell collision before mutating any state; if colliding,
    // bail cleanly to the slow path under SimulationLock.
    if (_patherWillCollideAt!(pather, pawn.Position, true, true)) {
      return false;
    }

    Pawn_StanceTracker? stances = pawn.stances;
    if (stances != null && stances.FullBodyBusy) {
      _patherTrySetMovePercent!(pather);
      return true;
    }

    bool moving = _patherMovingRef!(pather);
    PawnPath? curPath = pather.curPath;

    // Standing / working / sleeping pawn with no active movement.
    if (!moving && curPath == null) {
      _patherTrySetMovePercent!(pather);
      return true;
    }

    if (moving) {
      if (pather.curPathRequest != null ||
          curPath == null ||
          _patherAtDestination!(pather) ||
          pawn.IsHashIntervalTick(PatherNeedNewPathIntervalTicks)) {
        return false;
      }
    }

    // Check next-cell collision (Level 3a ThingGrid read only).
    bool willCollideNext = _patherWillCollideAt!(
      pather, pather.nextCell, false, false);
    if (moving && willCollideNext) {
      return false;
    }

    if (curPath == null) {
      _patherCachedWillCollideRef!(pather) = willCollideNext;
      _patherLastBlockerRef!(pather) = null;
      _patherTrySetMovePercent!(pather);
      return true;
    }

    float costLeft = pather.nextCellCostLeft;
    if (costLeft <= 0f) {
      if (!moving) {
        _patherCachedWillCollideRef!(pather) = willCollideNext;
        _patherLastBlockerRef!(pather) = null;
        _patherTrySetMovePercent!(pather);
        return true;
      }
      return false;
    }

    float costThisTick = _patherCostToPayThisTick!(pather);
    float remaining = costLeft - costThisTick;
    if (remaining <= 0f) {
      // Crossing into the next cell requires TryEnterNextPathCell under
      // SimulationLock; bail out without having mutated any pather field.
      return false;
    }

    // Pure mid-cell walking step: update per-pawn pather fields only.
    _patherCachedWillCollideRef!(pather) = willCollideNext;
    _patherLastBlockerRef!(pather) = null;
    pather.curPathJobIsStale = false;
    pather.nextCellCostLeft = remaining;
    _patherLastMovedTickRef!(pather) = Find.TickManager.TicksGame;
    _patherTrySetMovePercent!(pather);
    return true;
  }

  // ---- Level 2c: PawnCapacitiesHandler concurrent cache-hit reads ----

  private static int PatchCapacitiesConcurrentSafety(Harmony harmony) {
    Type cap = typeof(PawnCapacitiesHandler);
    int count = 0;

    MethodInfo? getLevel = AccessTools.Method(
      cap,
      nameof(PawnCapacitiesHandler.GetLevel),
      new[] { typeof(PawnCapacityDef) });
    if (getLevel != null && !HarmonyPatchHelper.HasForeignPatches(getLevel)) {
      _tryReadCachedCapacity = TryBuildCapacityFastReader();
    } else {
      _tryReadCachedCapacity = null;
    }

    count += PatchWrappedGuardByName(
      harmony, cap, nameof(PawnCapacitiesHandler.GetLevel),
      new[] { typeof(PawnCapacityDef) },
      nameof(PrefixCapacityGetLevel), nameof(ExitCapacityGetLevel));
    count += PatchAllWrappedGuard(
      harmony, cap, nameof(PawnCapacitiesHandler.Notify_CapacityLevelsDirty),
      nameof(EnterSimAndCapacityWrite), nameof(ExitSimAndCapacityWrite));
    count += PatchWrappedGuardByName(
      harmony, cap, nameof(PawnCapacitiesHandler.Clear), Type.EmptyTypes,
      nameof(EnterSimAndCapacityWrite), nameof(ExitSimAndCapacityWrite));

    return count;
  }

  private static TryReadCachedCapacityDelegate? TryBuildCapacityFastReader() {
    Type handlerType = typeof(PawnCapacitiesHandler);
    FieldInfo? pawnField = AccessTools.Field(handlerType, "pawn");
    FieldInfo? cachedField = AccessTools.Field(
      handlerType, "cachedCapacityLevels");
    Type? cacheElementType = handlerType.GetNestedType(
      "CacheElement", BindingFlags.NonPublic | BindingFlags.Public);
    Type? cacheStatusType = handlerType.GetNestedType(
      "CacheStatus", BindingFlags.NonPublic | BindingFlags.Public);
    if (pawnField == null ||
        cachedField == null ||
        cacheElementType == null ||
        cacheStatusType == null) {
      return null;
    }

    FieldInfo? statusField = AccessTools.Field(cacheElementType, "status");
    FieldInfo? valueField = AccessTools.Field(cacheElementType, "value");
    FieldInfo? healthField = AccessTools.Field(typeof(Pawn), "health");
    MethodInfo? deadGetter = AccessTools.PropertyGetter(
      typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.Dead));
    MethodInfo? defMapGetter = AccessTools.Method(
      cachedField.FieldType, "get_Item", new[] { typeof(PawnCapacityDef) });
    if (statusField == null ||
        valueField == null ||
        healthField == null ||
        deadGetter == null ||
        defMapGetter == null) {
      return null;
    }

    int cachedEnumValue;
    try {
      cachedEnumValue = Convert.ToInt32(
        Enum.Parse(cacheStatusType, "Cached"));
    } catch {
      return null;
    }

    // Compiles once at startup:
    //   if (handler == null || capacity == null) return false;
    //   Pawn p = handler.pawn;
    //   if (p == null || p.health == null) return false;
    //   if (p.health.Dead) { value = 0f; return true; }
    //   var map = handler.cachedCapacityLevels;
    //   if (map == null) return false;
    //   var elem = map[capacity];
    //   if (elem == null || elem.status != cachedEnumValue) return false;
    //   value = elem.value;
    //   return true;
    var dm = new DynamicMethod(
      "PE_TryReadCachedCapacity",
      typeof(bool),
      new[] {
        typeof(PawnCapacitiesHandler),
        typeof(PawnCapacityDef),
        typeof(float).MakeByRefType()
      },
      typeof(ParallelHazardGuards).Module,
      skipVisibility: true);

    ILGenerator il = dm.GetILGenerator();
    LocalBuilder pawnLocal = il.DeclareLocal(typeof(Pawn));
    LocalBuilder healthLocal = il.DeclareLocal(typeof(Pawn_HealthTracker));
    LocalBuilder mapLocal = il.DeclareLocal(cachedField.FieldType);
    LocalBuilder elemLocal = il.DeclareLocal(cacheElementType);
    Label missLabel = il.DefineLabel();
    Label aliveLabel = il.DefineLabel();

    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Brfalse, missLabel);
    il.Emit(OpCodes.Ldarg_1);
    il.Emit(OpCodes.Brfalse, missLabel);

    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldfld, pawnField);
    il.Emit(OpCodes.Stloc, pawnLocal);
    il.Emit(OpCodes.Ldloc, pawnLocal);
    il.Emit(OpCodes.Brfalse, missLabel);

    il.Emit(OpCodes.Ldloc, pawnLocal);
    il.Emit(OpCodes.Ldfld, healthField);
    il.Emit(OpCodes.Stloc, healthLocal);
    il.Emit(OpCodes.Ldloc, healthLocal);
    il.Emit(OpCodes.Brfalse, missLabel);

    il.Emit(OpCodes.Ldloc, healthLocal);
    il.Emit(OpCodes.Callvirt, deadGetter);
    il.Emit(OpCodes.Brfalse, aliveLabel);

    il.Emit(OpCodes.Ldarg_2);
    il.Emit(OpCodes.Ldc_R4, 0f);
    il.Emit(OpCodes.Stind_R4);
    il.Emit(OpCodes.Ldc_I4_1);
    il.Emit(OpCodes.Ret);

    il.MarkLabel(aliveLabel);
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldfld, cachedField);
    il.Emit(OpCodes.Stloc, mapLocal);
    il.Emit(OpCodes.Ldloc, mapLocal);
    il.Emit(OpCodes.Brfalse, missLabel);

    il.Emit(OpCodes.Ldloc, mapLocal);
    il.Emit(OpCodes.Ldarg_1);
    il.Emit(OpCodes.Callvirt, defMapGetter);
    il.Emit(OpCodes.Stloc, elemLocal);
    il.Emit(OpCodes.Ldloc, elemLocal);
    il.Emit(OpCodes.Brfalse, missLabel);

    il.Emit(OpCodes.Ldloc, elemLocal);
    il.Emit(OpCodes.Ldfld, statusField);
    il.Emit(OpCodes.Ldc_I4, cachedEnumValue);
    il.Emit(OpCodes.Bne_Un, missLabel);

    il.Emit(OpCodes.Ldarg_2);
    il.Emit(OpCodes.Ldloc, elemLocal);
    il.Emit(OpCodes.Ldfld, valueField);
    il.Emit(OpCodes.Stind_R4);
    il.Emit(OpCodes.Ldc_I4_1);
    il.Emit(OpCodes.Ret);

    il.MarkLabel(missLabel);
    il.Emit(OpCodes.Ldarg_2);
    il.Emit(OpCodes.Ldc_R4, 0f);
    il.Emit(OpCodes.Stind_R4);
    il.Emit(OpCodes.Ldc_I4_0);
    il.Emit(OpCodes.Ret);

    return (TryReadCachedCapacityDelegate)dm.CreateDelegate(
      typeof(TryReadCachedCapacityDelegate));
  }

  private static bool PrefixCapacityGetLevel(
    PawnCapacitiesHandler __instance,
    PawnCapacityDef capacity,
    ref float __result,
    out bool __state) {
    if (!ParallelTickContext.IsWorkerThread) {
      __state = false;
      return true;
    }

    TryReadCachedCapacityDelegate? reader = _tryReadCachedCapacity;
    if (reader != null) {
      CapacityCacheLock.EnterReadLock();
      try {
        if (reader(__instance, capacity, out float cached)) {
          __result = cached;
          __state = false;
          return false;
        }
      } finally {
        CapacityCacheLock.ExitReadLock();
      }
    }

    SimulationLock.Enter();
    __state = true;
    return true;
  }

  private static void ExitCapacityGetLevel(bool __state) {
    if (__state) {
      Interlocked.MemoryBarrier();
      SimulationLock.Exit();
    }
  }

  private static void EnterSimAndCapacityWrite(out bool __state) =>
    EnterLevel1AndWrite(CapacityCacheLock, out __state);

  private static void ExitSimAndCapacityWrite(bool __state) =>
    ExitLevel1AndWrite(CapacityCacheLock, __state);

  // ---- Level 2d: Room stats/role concurrent reads ----

  private static bool TryBindRoomFastPath() {
    Type room = typeof(Room);
    if (AccessTools.Field(room, "statsAndRoleDirty") == null ||
        AccessTools.Field(room, "role") == null ||
        AccessTools.Field(room, "stats") == null) {
      return false;
    }
    _roomStatsDirtyRef = AccessTools.FieldRefAccess<Room, bool>(
      "statsAndRoleDirty");
    _roomRoleRef = AccessTools.FieldRefAccess<Room, RoomRoleDef>("role");
    _roomStatsRef =
      AccessTools.FieldRefAccess<Room, DefMap<RoomStatDef, float>?>("stats");
    return true;
  }

  private static bool PrefixRoomGetRole(
    Room __instance,
    ref RoomRoleDef __result,
    out bool __state) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      __state = false;
      return true;
    }
    RoomStatsLock.EnterReadLock();
    try {
      if (!_roomStatsDirtyRef!(__instance)) {
        __result = _roomRoleRef!(__instance);
        __state = false;
        return false;
      }
    } finally {
      RoomStatsLock.ExitReadLock();
    }
    EnterLevel1AndWrite(RoomStatsLock, out __state);
    return true;
  }

  private static void ExitRoomStatsWrite(bool __state) =>
    ExitLevel1AndWrite(RoomStatsLock, __state);

  private static void EnterSimAndRoomStatsWrite(out bool __state) =>
    EnterLevel1AndWrite(RoomStatsLock, out __state);

  private static bool PrefixRoomGetStat(
    Room __instance,
    RoomStatDef roomStat,
    ref float __result,
    out bool __state) {
    if (!ParallelTickContext.IsWorkerThread ||
        __instance == null ||
        roomStat == null) {
      __state = false;
      return true;
    }
    RoomStatsLock.EnterReadLock();
    try {
      if (!_roomStatsDirtyRef!(__instance)) {
        DefMap<RoomStatDef, float>? stats = _roomStatsRef!(__instance);
        __result = stats == null ? roomStat.roomlessScore : stats[roomStat];
        __state = false;
        return false;
      }
    } finally {
      RoomStatsLock.ExitReadLock();
    }
    EnterLevel1AndWrite(RoomStatsLock, out __state);
    return true;
  }

  // ---- Level 2e: MapPawns.AllPawnsSpawned concurrent cached snapshots ----

  private static bool TryBindMapPawnsSpawnedFastPath() {
    if (AccessTools.Field(typeof(MapPawns), "pawnsSpawned") == null) {
      return false;
    }
    _mapPawnsSpawnedRef =
      AccessTools.FieldRefAccess<MapPawns, List<Pawn>>("pawnsSpawned");
    return true;
  }

  private static void EnterSimAndMapPawnsSpawnedWrite(
    MapPawns __instance,
    out bool __state) {
    EnterLevel1AndWrite(MapPawnsSpawnedLock, out __state);
    if (__instance != null &&
        MapPawnsSpawnedSnapshots.TryGetValue(
          __instance, out ListSnapshotCache<Pawn>? cache)) {
      cache.Invalidate();
    }
  }

  private static void ExitSimAndMapPawnsSpawnedWrite(
    MapPawns __instance,
    bool __state) {
    try {
      if (__instance != null &&
          MapPawnsSpawnedSnapshots.TryGetValue(
            __instance, out ListSnapshotCache<Pawn>? cache)) {
        cache.Invalidate();
      }
    } finally {
      ExitLevel1AndWrite(MapPawnsSpawnedLock, __state);
    }
  }

  private static bool PrefixMapPawnsAllPawnsSpawned(
    MapPawns __instance,
    ref IReadOnlyList<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    MapPawnsSpawnedLock.EnterReadLock();
    try {
      List<Pawn> live = _mapPawnsSpawnedRef!(__instance);
      __result = MapPawnsSpawnedSnapshots
        .GetOrCreateValue(__instance)
        .GetOrCreate(live);
      return false;
    } finally {
      MapPawnsSpawnedLock.ExitReadLock();
    }
  }

  private static bool PrefixMapPawnsAllPawnsSpawnedCount(
    MapPawns __instance,
    ref int __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    MapPawnsSpawnedLock.EnterReadLock();
    try {
      __result = _mapPawnsSpawnedRef!(__instance).Count;
      return false;
    } finally {
      MapPawnsSpawnedLock.ExitReadLock();
    }
  }

  // ---- Level 2b: ReservationManager RW & Level 3c/3d leaf RW managers ----

  private static int PatchReservationConcurrentSafety(Harmony harmony) {
    Type rm = typeof(ReservationManager);
    int count = 0;

    if (AccessTools.Field(rm, "reservations") != null) {
      _reservationsListRef = AccessTools.FieldRefAccess<
        ReservationManager, List<ReservationManager.Reservation>>(
        "reservations");
    }

    // Writers: Level 1 -> Level 2b write lock (wrapped First/Last so PE's
    // ReservationIndexModule and foreign prefixes execute inside the lock).
    count += PatchMethodsWrappedGuard(
      harmony,
      rm,
      nameof(EnterSimAndReservationManagerWrite),
      nameof(ExitSimAndReservationManagerWrite),
      nameof(ReservationManager.Reserve),
      nameof(ReservationManager.Release),
      nameof(ReservationManager.ReleaseAllForTarget),
      nameof(ReservationManager.ReleaseClaimedBy),
      nameof(ReservationManager.ReleaseAllClaimedBy),
      "LogCouldNotReserveError");
    count += PatchAllWrappedGuard(
      harmony,
      typeof(Pawn),
      nameof(Pawn.ClearReservationsForJob),
      nameof(EnterSimAndReservationWrite),
      nameof(ExitSimAndReservationWrite));

    MethodInfo? resReadOnly = AccessTools.Method(
      rm, "get_ReservationsReadOnly", Type.EmptyTypes);
    if (resReadOnly != null) {
      if (_reservationsListRef != null &&
          !HarmonyPatchHelper.HasForeignPatches(resReadOnly)) {
        count += HarmonyPatchHelper.PatchOptional(
          harmony, rm, "get_ReservationsReadOnly", Type.EmptyTypes,
          typeof(ParallelHazardGuards),
          prefix: nameof(PrefixReservationGetReservationsReadOnly),
          prefixPriority: Priority.First);
      } else {
        count += PatchWrappedSimulationLockWithPostfix(
          harmony, rm, "get_ReservationsReadOnly", Type.EmptyTypes,
          nameof(SnapshotReservationReadOnlyListPostfix));
      }
    }

    // Readers: Level 2b concurrent read lock when no foreign mod patches the
    // overload; falls back to Level 1 SimulationLock when foreign patches
    // exist so foreign prefixes that acquire SimulationLock never deadlock.
    ReadOnlySpan<string> readMethods = new[] {
      nameof(ReservationManager.CanReserve),
      nameof(ReservationManager.CanReserveStack),
      nameof(ReservationManager.IsReserved),
      nameof(ReservationManager.ReserversOf),
      nameof(ReservationManager.HasReservedOfDef),
      "IsAlreadyReserved",
      nameof(ReservationManager.FirstReservationFor),
      nameof(ReservationManager.IsReservedByAnyoneOf),
      nameof(ReservationManager.TryGetReserver),
      nameof(ReservationManager.OnlyReservationsForJobDef),
      nameof(ReservationManager.IsReservedAndRespected),
      nameof(ReservationManager.FirstRespectedReserver),
      nameof(ReservationManager.ReservedBy),
      nameof(ReservationManager.AllReservedThings)
    };
    for (int i = 0; i < readMethods.Length; i++) {
      count += PatchReservationReadOrSimLock(harmony, rm, readMethods[i]);
    }

    return count;
  }

  private static int PatchReservationReadOrSimLock(
    Harmony harmony,
    Type target,
    string methodName) {
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;
    bool forceSimLock =
      methodName == nameof(ReservationManager.CanReserve) &&
      !_reservationTmpReserversIsolated;
    foreach (MethodInfo method in AccessTools.GetDeclaredMethods(target)) {
      if (method.Name != methodName ||
          method.IsAbstract ||
          method.IsGenericMethodDefinition) {
        continue;
      }
      bool useSimLock = forceSimLock ||
        HarmonyPatchHelper.HasForeignPatches(method);
      var prefix = new HarmonyMethod(
        patch,
        useSimLock
          ? nameof(EnterSimulationLock)
          : nameof(EnterReservationRead)) {
        priority = Priority.First
      };
      var finalizer = new HarmonyMethod(
        patch,
        useSimLock
          ? nameof(ExitSimulationLock)
          : nameof(ExitReservationRead)) {
        priority = Priority.Last
      };
      harmony.Patch(method, prefix: prefix, finalizer: finalizer);
      count++;
    }
    return count;
  }

  private static void EnterSimAndReservationManagerWrite(
    ReservationManager __instance,
    out bool __state) {
    EnterLevel1AndWrite(ReservationLock, out __state);
    if (__instance != null &&
        ReservationSnapshots.TryGetValue(
          __instance,
          out ListSnapshotCache<ReservationManager.Reservation>? cache)) {
      cache.Invalidate();
    }
  }

  private static void ExitSimAndReservationManagerWrite(
    ReservationManager __instance,
    bool __state) {
    try {
      if (__instance != null &&
          ReservationSnapshots.TryGetValue(
            __instance,
            out ListSnapshotCache<ReservationManager.Reservation>? cache)) {
        cache.Invalidate();
      }
    } finally {
      ExitLevel1AndWrite(ReservationLock, __state);
    }
  }

  private static bool PrefixReservationGetReservationsReadOnly(
    ReservationManager __instance,
    ref IReadOnlyList<ReservationManager.Reservation> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    ReservationLock.EnterReadLock();
    try {
      List<ReservationManager.Reservation> live =
        _reservationsListRef!(__instance);
      __result = ReservationSnapshots
        .GetOrCreateValue(__instance)
        .GetOrCreate(live);
      return false;
    } finally {
      ReservationLock.ExitReadLock();
    }
  }

  private static void SnapshotReservationReadOnlyListPostfix(
    ref IReadOnlyList<ReservationManager.Reservation>? __result) {
    if (!ParallelTickContext.IsWorkerThread || __result == null) {
      return;
    }
    __result = __result.Count == 0
      ? Array.Empty<ReservationManager.Reservation>()
      : new List<ReservationManager.Reservation>(__result);
  }

  private static void EnterSimAndReservationWrite(out bool __state) =>
    EnterLevel1AndWrite(ReservationLock, out __state);

  private static void ExitSimAndReservationWrite(bool __state) =>
    ExitLevel1AndWrite(ReservationLock, __state);

  private static void EnterReservationRead(out bool __state) =>
    EnterRead(ReservationLock, out __state);

  private static void ExitReservationRead(bool __state) =>
    ExitRead(ReservationLock, __state);

  // ---- Level 3c: PhysicalInteractionReservationManager (pure leaf RW) ----

  private static int PatchPhysicalReservationSafety(Harmony harmony) {
    Type phys = typeof(PhysicalInteractionReservationManager);
    int count = 0;
    // Writers acquire Level 1 -> Level 3c write so CanReserve -> StartJob
    // -> TryMakePreToilReservations sequences under SimulationLock cannot
    // race with concurrent physical reservations.
    count += PatchMethodsWrappedGuard(
      harmony,
      phys,
      nameof(EnterSimAndPhysicalReservationWrite),
      nameof(ExitSimAndPhysicalReservationWrite),
      nameof(PhysicalInteractionReservationManager.Reserve),
      nameof(PhysicalInteractionReservationManager.Release),
      nameof(PhysicalInteractionReservationManager.TryRelease),
      nameof(PhysicalInteractionReservationManager.ReleaseAllForTarget),
      nameof(PhysicalInteractionReservationManager.ReleaseClaimedBy),
      nameof(PhysicalInteractionReservationManager.ReleaseAllClaimedBy));
    count += PatchMethodsWrappedGuard(
      harmony,
      phys,
      nameof(EnterPhysicalReservationRead),
      nameof(ExitPhysicalReservationRead),
      nameof(PhysicalInteractionReservationManager.IsReservedBy),
      nameof(PhysicalInteractionReservationManager.IsReserved),
      nameof(PhysicalInteractionReservationManager.FirstReserverOf),
      nameof(PhysicalInteractionReservationManager.ReserversOf),
      nameof(PhysicalInteractionReservationManager.FirstReservationFor));
    return count;
  }

  private static void EnterSimAndPhysicalReservationWrite(
    out bool __state) =>
    EnterLevel1AndWrite(PhysicalReservationLock, out __state);

  private static void ExitSimAndPhysicalReservationWrite(bool __state) =>
    ExitLevel1AndWrite(PhysicalReservationLock, __state);

  private static void EnterPhysicalReservationRead(out bool __state) =>
    EnterRead(PhysicalReservationLock, out __state);

  private static void ExitPhysicalReservationRead(bool __state) =>
    ExitRead(PhysicalReservationLock, __state);

  // ---- Level 3d: AttackTargetReservationManager (pure leaf RW) ----

  private static int PatchAttackReservationSafety(Harmony harmony) {
    Type atk = typeof(AttackTargetReservationManager);
    int count = 0;
    count += PatchMethodsWrappedGuard(
      harmony,
      atk,
      nameof(EnterAttackReservationWrite),
      nameof(ExitAttackReservationWrite),
      nameof(AttackTargetReservationManager.Reserve),
      nameof(AttackTargetReservationManager.Release),
      nameof(AttackTargetReservationManager.ReleaseAllForTarget),
      nameof(AttackTargetReservationManager.ReleaseClaimedBy),
      nameof(AttackTargetReservationManager.ReleaseAllClaimedBy));
    count += PatchMethodsWrappedGuard(
      harmony,
      atk,
      nameof(EnterAttackReservationRead),
      nameof(ExitAttackReservationRead),
      nameof(AttackTargetReservationManager.CanReserve),
      nameof(AttackTargetReservationManager.IsReservedBy),
      nameof(AttackTargetReservationManager.FirstReservationFor),
      "GetReservationsCount",
      "GetMaxPreferredReservationsCount");
    return count;
  }

  private static void EnterAttackReservationWrite(out bool __state) =>
    EnterWrite(AttackReservationLock, out __state);

  private static void ExitAttackReservationWrite(bool __state) =>
    ExitWrite(AttackReservationLock, __state);

  private static void EnterAttackReservationRead(out bool __state) =>
    EnterRead(AttackReservationLock, out __state);

  private static void ExitAttackReservationRead(bool __state) =>
    ExitRead(AttackReservationLock, __state);

  // ---- Level 2f: Pure-leaf RW / snapshot subsystems ----

  private static int PatchTaleManagerConcurrentSafety(Harmony harmony) {
    Type tm = typeof(TaleManager);
    int count = 0;
    count += PatchMethodsWrappedGuard(
      harmony,
      tm,
      nameof(EnterTaleWrite),
      nameof(ExitTaleWrite),
      nameof(TaleManager.Add),
      "RemoveTale",
      "CheckCullTales",
      "CheckCullUnusedVolatileTales",
      "CheckCullUnusedTalesWithMaxPerPawnLimit",
      "RemoveExpiredTales",
      nameof(TaleManager.GetRandomTaleReferenceForArt),
      nameof(TaleManager.GetRandomTaleReferenceForArtConcerning),
      nameof(TaleManager.Notify_PawnDestroyed),
      nameof(TaleManager.Notify_PawnDiscarded),
      nameof(TaleManager.Notify_FactionRemoved),
      nameof(TaleManager.LogTales),
      nameof(TaleManager.LogTaleInterestSummary));
    count += PatchMethodsWrappedGuard(
      harmony,
      tm,
      nameof(EnterTaleRead),
      nameof(ExitTaleRead),
      nameof(TaleManager.GetLatestTale),
      nameof(TaleManager.AnyActiveTaleConcerns),
      nameof(TaleManager.AnyTaleConcerns),
      nameof(TaleManager.GetMaxHistoricalTaleDay));
    return count;
  }

  private static void EnterTaleWrite(out bool __state) =>
    EnterWrite(TaleManagerLock, out __state);

  private static void ExitTaleWrite(bool __state) =>
    ExitWrite(TaleManagerLock, __state);

  private static void EnterTaleRead(out bool __state) =>
    EnterRead(TaleManagerLock, out __state);

  private static void ExitTaleRead(bool __state) =>
    ExitRead(TaleManagerLock, __state);

  private static int PatchHiddenItemsConcurrentSafety(Harmony harmony) {
    Type hi = typeof(HiddenItemsManager);
    int count = 0;
    count += PatchMethodsWrappedGuard(
      harmony,
      hi,
      nameof(EnterHiddenItemsWrite),
      nameof(ExitHiddenItemsWrite),
      nameof(HiddenItemsManager.SetDiscovered),
      nameof(HiddenItemsManager.ClearHiddenDefs));
    count += PatchAllWrappedGuard(
      harmony,
      hi,
      nameof(HiddenItemsManager.Hidden),
      nameof(EnterHiddenItemsRead),
      nameof(ExitHiddenItemsRead));
    return count;
  }

  private static void EnterHiddenItemsWrite(out bool __state) =>
    EnterWrite(HiddenItemsLock, out __state);

  private static void ExitHiddenItemsWrite(bool __state) =>
    ExitWrite(HiddenItemsLock, __state);

  private static void EnterHiddenItemsRead(out bool __state) =>
    EnterRead(HiddenItemsLock, out __state);

  private static void ExitHiddenItemsRead(bool __state) =>
    ExitRead(HiddenItemsLock, __state);

  private static int PatchListerMergeablesConcurrentSafety(Harmony harmony) {
    Type lm = typeof(ListerMergeables);
    int count = 0;
    count += PatchWrappedGuardByName(
      harmony, lm, nameof(ListerMergeables.ThingsPotentiallyNeedingMerging),
      Type.EmptyTypes,
      nameof(EnterListerMergeablesRead), nameof(ExitListerMergeablesRead),
      postfix: nameof(SnapshotListerMergeablesPostfix));
    count += PatchWrappedGuardByName(
      harmony, lm, "Check", new[] { typeof(Thing) },
      nameof(EnterSimAndListerMergeablesWrite),
      nameof(ExitSimAndListerMergeablesWrite));
    count += PatchWrappedGuardByName(
      harmony, lm, "CheckAdd", new[] { typeof(Thing) },
      nameof(EnterSimAndListerMergeablesWrite),
      nameof(ExitSimAndListerMergeablesWrite));
    count += PatchWrappedGuardByName(
      harmony, lm, "TryRemove", new[] { typeof(Thing) },
      nameof(EnterSimAndListerMergeablesWrite),
      nameof(ExitSimAndListerMergeablesWrite));
    count += PatchWrappedGuardByName(
      harmony, lm, nameof(ListerMergeables.RecalcAllInCell),
      new[] { typeof(IntVec3) },
      nameof(EnterSimAndListerMergeablesWrite),
      nameof(ExitSimAndListerMergeablesWrite));
    return count;
  }

  private static void EnterSimAndListerMergeablesWrite(
    ListerMergeables __instance,
    out bool __state) {
    EnterLevel1AndWrite(ListerMergeablesLock, out __state);
    if (__instance != null &&
        ListerMergeablesSnapshots.TryGetValue(
          __instance, out ListSnapshotCache<Thing>? cache)) {
      cache.Invalidate();
    }
  }

  private static void ExitSimAndListerMergeablesWrite(
    ListerMergeables __instance,
    bool __state) {
    try {
      if (__instance != null &&
          ListerMergeablesSnapshots.TryGetValue(
            __instance, out ListSnapshotCache<Thing>? cache)) {
        cache.Invalidate();
      }
    } finally {
      ExitLevel1AndWrite(ListerMergeablesLock, __state);
    }
  }

  private static void EnterListerMergeablesRead(out bool __state) =>
    EnterRead(ListerMergeablesLock, out __state);

  private static void ExitListerMergeablesRead(bool __state) =>
    ExitRead(ListerMergeablesLock, __state);

  private static void SnapshotListerMergeablesPostfix(
    ListerMergeables __instance,
    ref List<Thing>? __result) {
    if (!ParallelTickContext.IsWorkerThread || __result == null) {
      return;
    }
    if (__result.Count == 0) {
      __result = WorkerEmptyThingList;
      return;
    }
    __result = ListerMergeablesSnapshots
      .GetOrCreateValue(__instance)
      .GetOrCreate(__result);
  }

  private static int PatchResourceCounterConcurrentSafety(Harmony harmony) {
    Type rc = typeof(ResourceCounter);
    int count = 0;

    // Writers (GetCount may insert a missing key into countedAmounts).
    count += PatchWrappedGuardByName(
      harmony, rc, nameof(ResourceCounter.UpdateResourceCounts),
      Type.EmptyTypes,
      nameof(EnterSimAndResourceCounterWrite),
      nameof(ExitSimAndResourceCounterWrite));
    count += PatchWrappedGuardByName(
      harmony, rc, "ResetResourceCounts", Type.EmptyTypes,
      nameof(EnterSimAndResourceCounterWrite),
      nameof(ExitSimAndResourceCounterWrite));
    count += PatchWrappedGuardByName(
      harmony, rc, nameof(ResourceCounter.CheckUpdateResource),
      new[] { typeof(Thing) },
      nameof(EnterSimAndResourceCounterWrite),
      nameof(ExitSimAndResourceCounterWrite));
    count += PatchWrappedGuardByName(
      harmony, rc, nameof(ResourceCounter.GetCount),
      new[] { typeof(ThingDef) },
      nameof(EnterSimAndResourceCounterWrite),
      nameof(ExitSimAndResourceCounterWrite));
    // GetCountIn(ThingCategoryDef) delegates to GetCount(ThingDef), so it
    // must acquire Level 1 -> Level 2 write rather than Level 2 read to
    // prevent LockRecursionException and Level 2 -> Level 1 deadlock.
    count += PatchWrappedGuardByName(
      harmony, rc, nameof(ResourceCounter.GetCountIn),
      new[] { typeof(ThingCategoryDef) },
      nameof(EnterSimAndResourceCounterWrite),
      nameof(ExitSimAndResourceCounterWrite));
    count += PatchWrappedGuardByName(
      harmony, rc, nameof(ResourceCounter.ResourceCounterTick),
      Type.EmptyTypes,
      nameof(EnterSimAndResourceCounterWrite),
      nameof(ExitSimAndResourceCounterWrite));

    // Pure dictionary readers (fall back to SimulationLock when patched by
    // foreign storage mods such as ArchoStorage).
    count += PatchResourceCounterReadOrSimLock(
      harmony, rc, nameof(ResourceCounter.GetCountIn),
      new[] { typeof(ThingRequestGroup) });
    count += PatchResourceCounterReadOrSimLock(
      harmony, rc, "get_TotalHumanEdibleNutrition", Type.EmptyTypes);
    count += PatchResourceCounterReadOrSimLock(
      harmony, rc, "get_TotalHumanBabyEdibleNutrition", Type.EmptyTypes);

    return count;
  }

  private static int PatchResourceCounterReadOrSimLock(
    Harmony harmony,
    Type target,
    string methodName,
    Type[] args) {
    MethodInfo? method = AccessTools.Method(target, methodName, args);
    if (method == null) {
      return 0;
    }
    bool foreign = HarmonyPatchHelper.HasForeignPatches(method);
    return PatchWrappedGuardByName(
      harmony,
      target,
      methodName,
      args,
      foreign
        ? nameof(EnterSimulationLock)
        : nameof(EnterResourceCounterRead),
      foreign
        ? nameof(ExitSimulationLock)
        : nameof(ExitResourceCounterRead));
  }

  private static void EnterSimAndResourceCounterWrite(out bool __state) =>
    EnterLevel1AndWrite(ResourceCounterLock, out __state);

  private static void ExitSimAndResourceCounterWrite(bool __state) =>
    ExitLevel1AndWrite(ResourceCounterLock, __state);

  private static void EnterResourceCounterRead(out bool __state) =>
    EnterRead(ResourceCounterLock, out __state);

  private static void ExitResourceCounterRead(bool __state) =>
    ExitRead(ResourceCounterLock, __state);
}
