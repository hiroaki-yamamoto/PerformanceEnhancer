using System.Reflection;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using RimWorld;
using Verse;
using Verse.AI;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Map, grid, lister, reservation, pathfinding, room, job, resource, and
/// attack-target lock guards plus worker list snapshots for
/// <see cref="ParallelHazardGuards"/>.
/// </summary>
internal static partial class ParallelHazardGuards {
  private static readonly List<Thing> WorkerEmptyThingList = new(0);

  private static readonly HashSet<string> RoomGuardMethods = new(
    StringComparer.Ordinal) {
    "get_ContainedAndAdjacentThings",
    "get_Regions",
    "get_Role",
    "get_BorderCellsCached",
    "get_Vacuum",
    "set_Vacuum",
    "GetStat",
    "GetRoomRoleIfBuildingPlaced",
    "UpdateRoomStatsAndRole",
    "OpenRoofCountStopAt",
    "ExposedCountStopAt",
    "AddDistrict",
    "RemoveDistrict",
    "Notify_ContainedThingSpawnedOrDespawned",
    "Notify_TerrainChanged",
    "Notify_BedTypeChanged",
    "Notify_RoofChanged",
    "Notify_RoomShapeChanged"
  };

  [ThreadStatic]
  private static int _mapPawnsReadDepth;

  [ThreadStatic]
  private static int _roomReadDepth;

  [ThreadStatic]
  private static List<IntVec3>? _workerTmpPeekCells;

  private static void ClearWorkerPeekCells() {
    List<IntVec3>? peek = _workerTmpPeekCells;
    if (peek != null && peek.Count > 0) {
      peek.Clear();
    }
  }

  private static int PatchTickListRegistration(Harmony harmony) {
    Type tickList = typeof(TickList);
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    count += HarmonyPatchHelper.PatchRequired(
      harmony, tickList, nameof(TickList.RegisterThing),
      new[] { typeof(Thing) }, patch,
      prefix: nameof(EnterTickListLock),
      finalizer: nameof(ExitTickListLock));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, tickList, nameof(TickList.DeregisterThing),
      new[] { typeof(Thing) }, patch,
      prefix: nameof(EnterTickListLock),
      finalizer: nameof(ExitTickListLock));

    return count;
  }

  private static int PatchHazardSites(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    // 1. ThingOwnerUtility (shared static scratch lists + holder callbacks)
    Type owner = typeof(ThingOwnerUtility);
    count += PatchWrappedSimulationLock(
      harmony, owner, nameof(ThingOwnerUtility.GetAllThingsRecursively),
      new[] {
        typeof(IThingHolder),
        typeof(List<Thing>),
        typeof(bool),
        typeof(Predicate<IThingHolder>)
      });
    count += PatchWrappedSimulationLock(
      harmony, owner,
      nameof(ThingOwnerUtility.TryGetInnerInteractableThingOwner),
      new[] { typeof(Thing) });

    // 2. RegionListersUpdater (shared static tmpRegions)
    Type rlu = typeof(RegionListersUpdater);
    count += PatchGuardByName(
      harmony, rlu, nameof(RegionListersUpdater.RegisterInRegions),
      new[] { typeof(Thing), typeof(Map) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, rlu, nameof(RegionListersUpdater.DeregisterInRegions),
      new[] { typeof(Thing), typeof(Map) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));

    // 3. ReservationManager + sibling reservation managers. Wrap with
    // First/Last priority so PE's ReservationIndexModule and foreign prefixes
    // (ArchoStorage, Replace_Stuff, PUAHSharedStorage) run inside the lock.
    Type res = typeof(ReservationManager);
    string[] resMethods = {
      nameof(ReservationManager.Reserve),
      nameof(ReservationManager.Release),
      nameof(ReservationManager.ReleaseAllForTarget),
      nameof(ReservationManager.ReleaseClaimedBy),
      nameof(ReservationManager.ReleaseAllClaimedBy),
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
      nameof(ReservationManager.AllReservedThings),
      "LogCouldNotReserveError"
    };
    for (int i = 0; i < resMethods.Length; i++) {
      count += PatchAllWrappedSimulationLock(harmony, res, resMethods[i]);
    }
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(Pawn), nameof(Pawn.ClearReservationsForJob));
    count += PatchSiblingReservationManagers(harmony);

    // 4. DesignationManager (designations dictionaries + tmpDesignations)
    Type des = typeof(DesignationManager);
    count += PatchGuardByName(
      harmony, des, nameof(DesignationManager.AddDesignation),
      new[] { typeof(Designation) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, des, nameof(DesignationManager.RemoveDesignation),
      new[] { typeof(Designation) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, des, nameof(DesignationManager.TryRemoveDesignation),
      new[] { typeof(IntVec3), typeof(DesignationDef) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, des, nameof(DesignationManager.RemoveAllDesignationsOn),
      new[] { typeof(Thing), typeof(bool) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, des, nameof(DesignationManager.TryRemoveDesignationOn),
      new[] { typeof(Thing), typeof(DesignationDef) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, des, nameof(DesignationManager.RemoveAllDesignationsOfDef),
      new[] { typeof(DesignationDef) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, des, nameof(DesignationManager.AllDesignationsAt),
      new[] { typeof(IntVec3) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));

    // 5. MapPawns & PawnsFinder
    count += PatchMapPawnsAndPawnsFinder(harmony);

    // 6. MapDrawer (section dirty flags)
    Type drawer = typeof(MapDrawer);
    count += PatchGuardByName(
      harmony, drawer, nameof(MapDrawer.MapMeshDirty),
      new[] { typeof(IntVec3), typeof(ulong) },
      nameof(EnterMapDrawerLock), nameof(ExitMapDrawerLock));
    count += PatchGuardByName(
      harmony, drawer, nameof(MapDrawer.MapMeshDirty),
      new[] { typeof(IntVec3), typeof(ulong), typeof(bool), typeof(bool) },
      nameof(EnterMapDrawerLock), nameof(ExitMapDrawerLock));

    // 7. WealthWatcher (shared tmpThings + cached totals; calls MapPawns
    // and ThingOwnerUtility)
    Type wealth = typeof(WealthWatcher);
    count += PatchAllWrappedSimulationLock(
      harmony, wealth, nameof(WealthWatcher.ForceRecount));
    count += PatchAllWrappedSimulationLock(
      harmony, wealth, "CalculateWealthFloors");

    // 8. SituationalThoughtHandler (serialized on SimulationLock to prevent
    // cycles with MapPawns/Room/WealthWatcher and cross-handler stripes)
    Type sit = typeof(SituationalThoughtHandler);
    count += PatchAllWrappedSimulationLock(
      harmony, sit, "UpdateAllMoodThoughts");
    count += PatchAllWrappedSimulationLock(
      harmony, sit, nameof(SituationalThoughtHandler.AppendMoodThoughts));
    count += PatchWrappedSimulationLock(
      harmony, sit, "RemoveExpiredThoughtsFromCache", Type.EmptyTypes);
    count += PatchWrappedSimulationLock(
      harmony, sit, "CheckRecalculateSocialThoughts",
      new[] { typeof(Pawn) });
    count += PatchWrappedSimulationLock(
      harmony, sit,
      nameof(SituationalThoughtHandler.Notify_SituationalThoughtsDirty),
      Type.EmptyTypes);

    // 9. MemoryThoughtHandler (serialized on SimulationLock to prevent
    // cycles with SituationalThoughtHandler, WealthWatcher, and Room)
    Type mem = typeof(MemoryThoughtHandler);
    count += PatchWrappedSimulationLock(
      harmony, mem, nameof(MemoryThoughtHandler.TryGainMemoryFast),
      new[] { typeof(ThoughtDef), typeof(Precept) });
    count += PatchWrappedSimulationLock(
      harmony, mem, nameof(MemoryThoughtHandler.TryGainMemoryFast),
      new[] { typeof(ThoughtDef), typeof(int), typeof(Precept) });
    count += PatchWrappedSimulationLock(
      harmony, mem, nameof(MemoryThoughtHandler.TryGainMemory),
      new[] { typeof(ThoughtDef), typeof(Pawn), typeof(Precept) });
    count += PatchWrappedSimulationLock(
      harmony, mem, nameof(MemoryThoughtHandler.TryGainMemory),
      new[] { typeof(Thought_Memory), typeof(Pawn) });
    count += PatchWrappedSimulationLock(
      harmony, mem, nameof(MemoryThoughtHandler.RemoveMemory),
      new[] { typeof(Thought_Memory) });
    count += PatchWrappedSimulationLock(
      harmony, mem, "RemoveExpiredMemories", Type.EmptyTypes);

    // 10. PawnRenderTree (dynamicNodeTypeInstances + virtual node hooks)
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(PawnRenderTree), "SetupDynamicNodes");

    // 11. PawnCapacitiesHandler (prevents CacheStatus.Caching races)
    count += PatchAllWrappedSimulationLock(
      harmony,
      typeof(PawnCapacitiesHandler),
      nameof(PawnCapacitiesHandler.GetLevel));
    count += PatchAllWrappedSimulationLock(
      harmony,
      typeof(PawnCapacitiesHandler),
      nameof(PawnCapacitiesHandler.Notify_CapacityLevelsDirty));

    // 12. AttackTargetsCache locking + worker snapshot copy
    Type atc = typeof(AttackTargetsCache);
    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      atc,
      nameof(AttackTargetsCache.GetPotentialTargetsFor),
      new[] { typeof(IAttackTargetSearcher) },
      patch,
      prefix: nameof(EnterSimulationLock),
      postfix: nameof(SnapshotAttackTargetListPostfix),
      finalizer: nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, atc, "RegisterTarget", new[] { typeof(IAttackTarget) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, atc, "DeregisterTarget", new[] { typeof(IAttackTarget) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, atc, nameof(AttackTargetsCache.UpdateTarget),
      new[] { typeof(IAttackTarget) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, atc, nameof(AttackTargetsCache.Notify_FactionHostilityChanged),
      new[] { typeof(Faction), typeof(Faction) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, atc, "Notify_FactionAdded", new[] { typeof(Faction) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, atc, "Notify_FactionRemoved", new[] { typeof(Faction) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));

    // 13. TaleManager (unsynchronized List<Tale> mutated by RecordTale and
    // scanned by GetLatestTale / CheckCullUnusedVolatileTales /
    // RemoveExpiredTales; a concurrent resize/write race inserts null slots
    // that throw NullReferenceException every tick thereafter).
    count += PatchTaleManagerSafety(harmony);

    // 14. EntityCodex, HiddenItemsManager, and CompSightstealer
    // (unsynchronized discovery sets/dicts and static lastNotified).
    count += PatchAnomalyDiscoverySafety(harmony);

    return count;
  }

  private static int PatchAnomalyDiscoverySafety(Harmony harmony) {
    int count = 0;

    Type codex = typeof(EntityCodex);
    count += PatchAllWrappedSimulationLock(
      harmony, codex, nameof(EntityCodex.SetDiscovered));
    count += PatchAllWrappedSimulationLock(
      harmony, codex, nameof(EntityCodex.Discovered));
    count += PatchAllWrappedSimulationLock(
      harmony, codex, nameof(EntityCodex.Hidden));

    Type hidden = typeof(HiddenItemsManager);
    count += PatchAllWrappedSimulationLock(
      harmony, hidden, nameof(HiddenItemsManager.SetDiscovered));
    count += PatchAllWrappedSimulationLock(
      harmony, hidden, nameof(HiddenItemsManager.Hidden));
    count += PatchAllWrappedSimulationLock(
      harmony, hidden, nameof(HiddenItemsManager.ClearHiddenDefs));

    // Protects static CompSightstealer.lastNotified across concurrent reveals.
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(CompSightstealer), "Notify_BecameVisible");

    return count;
  }

  private static int PatchTaleManagerSafety(Harmony harmony) {
    Type tm = typeof(TaleManager);
    string[] methods = {
      nameof(TaleManager.Add),
      "RemoveTale",
      "CheckCullTales",
      "CheckCullUnusedVolatileTales",
      "CheckCullUnusedTalesWithMaxPerPawnLimit",
      "RemoveExpiredTales",
      nameof(TaleManager.GetRandomTaleReferenceForArt),
      nameof(TaleManager.GetRandomTaleReferenceForArtConcerning),
      nameof(TaleManager.GetLatestTale),
      nameof(TaleManager.Notify_PawnDestroyed),
      nameof(TaleManager.Notify_PawnDiscarded),
      nameof(TaleManager.Notify_FactionRemoved),
      nameof(TaleManager.AnyActiveTaleConcerns),
      nameof(TaleManager.AnyTaleConcerns),
      nameof(TaleManager.GetMaxHistoricalTaleDay),
      nameof(TaleManager.LogTales),
      nameof(TaleManager.LogTaleInterestSummary)
    };
    int count = 0;
    for (int i = 0; i < methods.Length; i++) {
      count += PatchAllWrappedSimulationLock(harmony, tm, methods[i]);
    }
    return count;
  }

  private static int PatchSiblingReservationManagers(Harmony harmony) {
    int count = 0;

    Type dest = typeof(PawnDestinationReservationManager);
    string[] destMethods = {
      nameof(PawnDestinationReservationManager.Reserve),
      nameof(PawnDestinationReservationManager.MostRecentReservationFor),
      nameof(PawnDestinationReservationManager.FirstObsoleteReservationFor),
      nameof(
        PawnDestinationReservationManager.FirstObsoleteReservationJobFor),
      nameof(PawnDestinationReservationManager.IsReserved),
      nameof(PawnDestinationReservationManager.CanReserve),
      nameof(PawnDestinationReservationManager.FirstReserverOf),
      nameof(PawnDestinationReservationManager.ReleaseAllObsoleteClaimedBy),
      nameof(PawnDestinationReservationManager.ReleaseAllClaimedBy),
      nameof(PawnDestinationReservationManager.ReleaseClaimedBy),
      nameof(PawnDestinationReservationManager.Notify_FactionRemoved),
      nameof(PawnDestinationReservationManager.ObsoleteAllClaimedBy)
    };
    for (int i = 0; i < destMethods.Length; i++) {
      count += PatchAllWrappedSimulationLock(harmony, dest, destMethods[i]);
    }

    Type enroute = typeof(EnrouteManager);
    string[] enrouteMethods = {
      nameof(EnrouteManager.AddEnroute),
      nameof(EnrouteManager.GetEnroute),
      nameof(EnrouteManager.AnyEnrouteTo),
      nameof(EnrouteManager.Notify_ContainerDespawned),
      nameof(EnrouteManager.SendReservations),
      nameof(EnrouteManager.ReleaseFor),
      nameof(EnrouteManager.ReleaseAllClaimedBy),
      nameof(EnrouteManager.InterruptEnroutePawns)
    };
    for (int i = 0; i < enrouteMethods.Length; i++) {
      count += PatchAllWrappedSimulationLock(harmony, enroute, enrouteMethods[i]);
    }

    Type phys = typeof(PhysicalInteractionReservationManager);
    string[] physMethods = {
      nameof(PhysicalInteractionReservationManager.Reserve),
      nameof(PhysicalInteractionReservationManager.Release),
      nameof(PhysicalInteractionReservationManager.TryRelease),
      nameof(PhysicalInteractionReservationManager.IsReservedBy),
      nameof(PhysicalInteractionReservationManager.IsReserved),
      nameof(PhysicalInteractionReservationManager.FirstReserverOf),
      nameof(PhysicalInteractionReservationManager.ReserversOf),
      nameof(PhysicalInteractionReservationManager.FirstReservationFor),
      nameof(PhysicalInteractionReservationManager.ReleaseAllForTarget),
      nameof(PhysicalInteractionReservationManager.ReleaseClaimedBy),
      nameof(PhysicalInteractionReservationManager.ReleaseAllClaimedBy)
    };
    for (int i = 0; i < physMethods.Length; i++) {
      count += PatchAllWrappedSimulationLock(harmony, phys, physMethods[i]);
    }

    Type atk = typeof(AttackTargetReservationManager);
    string[] atkMethods = {
      nameof(AttackTargetReservationManager.Reserve),
      nameof(AttackTargetReservationManager.Release),
      nameof(AttackTargetReservationManager.CanReserve),
      nameof(AttackTargetReservationManager.IsReservedBy),
      nameof(AttackTargetReservationManager.ReleaseAllForTarget),
      nameof(AttackTargetReservationManager.ReleaseClaimedBy),
      nameof(AttackTargetReservationManager.ReleaseAllClaimedBy),
      nameof(AttackTargetReservationManager.FirstReservationFor),
      "GetReservationsCount",
      "GetMaxPreferredReservationsCount"
    };
    for (int i = 0; i < atkMethods.Length; i++) {
      count += PatchAllWrappedSimulationLock(harmony, atk, atkMethods[i]);
    }

    return count;
  }

  private static int PatchMapAndPathSafety(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    // ThingGrid mutations and snapshots
    Type tg = typeof(ThingGrid);
    count += PatchGuardByName(
      harmony, tg, nameof(ThingGrid.Register), new[] { typeof(Thing) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, tg, "RegisterInCell",
      new[] { typeof(Thing), typeof(IntVec3) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, tg, nameof(ThingGrid.Deregister),
      new[] { typeof(Thing), typeof(bool) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, tg, "DeregisterInCell",
      new[] { typeof(Thing), typeof(IntVec3) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, tg, nameof(ThingGrid.ThingsListAt),
      new[] { typeof(IntVec3) }, patch,
      prefix: nameof(EnterSimulationLock),
      postfix: nameof(SnapshotCellThingListPostfix),
      finalizer: nameof(ExitSimulationLock));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, tg, nameof(ThingGrid.ThingsListAtFast),
      new[] { typeof(IntVec3) }, patch,
      prefix: nameof(EnterSimulationLock),
      postfix: nameof(SnapshotCellThingListPostfix),
      finalizer: nameof(ExitSimulationLock));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, tg, nameof(ThingGrid.ThingsListAtFast),
      new[] { typeof(int) }, patch,
      prefix: nameof(EnterSimulationLock),
      postfix: nameof(SnapshotCellThingListPostfix),
      finalizer: nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, tg, nameof(ThingGrid.ThingAt),
      new[] { typeof(IntVec3), typeof(ThingCategory) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, tg, nameof(ThingGrid.ThingAt),
      new[] { typeof(IntVec3), typeof(ThingDef) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));

    // ListerThings mutations and snapshot reads (ThingsInGroup/ThingsOfDef
    // both route through ThingsMatching and return live internal lists).
    Type lt = typeof(ListerThings);
    count += PatchGuardByName(
      harmony, lt, nameof(ListerThings.Add), new[] { typeof(Thing) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, lt, nameof(ListerThings.Remove), new[] { typeof(Thing) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, lt, nameof(ListerThings.Clear), Type.EmptyTypes,
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, lt, nameof(ListerThings.ThingsMatching),
      new[] { typeof(ThingRequest) }, patch,
      prefix: nameof(EnterSimulationLock),
      postfix: nameof(SnapshotCellThingListPostfix),
      finalizer: nameof(ExitSimulationLock));

    // Region caches (instance cachedDangers / cachedBaseDesiredPlantsCount
    // and static cachedSafeTemperatureRanges dictionaries).
    Type regionType = typeof(Region);
    count += PatchAllWrappedSimulationLock(
      harmony, regionType, nameof(Region.DangerFor));
    count += PatchAllWrappedSimulationLock(
      harmony, regionType, nameof(Region.GetBaseDesiredPlantsCount));
    count += PatchAllWrappedSimulationLock(
      harmony, regionType, nameof(Region.ClearStaticData));

    // Pawn_PathFollower state transitions and request consumption (prevents
    // concurrent StopDead/StartPath/Dispose clearing curPathRequest or path
    // mid-PatherTick on another worker thread).
    Type patherType = typeof(Pawn_PathFollower);
    count += PatchAllWrappedSimulationLock(
      harmony, patherType, nameof(Pawn_PathFollower.PatherTick));
    count += PatchAllWrappedSimulationLock(
      harmony, patherType, nameof(Pawn_PathFollower.StartPath));
    count += PatchAllWrappedSimulationLock(
      harmony, patherType, nameof(Pawn_PathFollower.StopDead));
    count += PatchAllWrappedSimulationLock(
      harmony, patherType, nameof(Pawn_PathFollower.ResetToCurrentPosition));
    count += PatchAllWrappedSimulationLock(
      harmony, patherType, "SetNewPathRequest");
    count += PatchAllWrappedSimulationLock(
      harmony, patherType, "DisposeAndClearCurPathRequest");
    count += PatchAllWrappedSimulationLock(
      harmony, patherType, "DisposeAndClearCurPath");

    // PathFinder & PawnPathPool (GetPath reads MapPawns)
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(PathFinder), nameof(PathFinder.FindPathNow));
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(PathFinder), nameof(PathFinder.PushRequest));
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(PawnPathPool), nameof(PawnPathPool.GetPath));
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(PawnPathPool), "ReturnPath");

    // Reachability (per-map mutable BFS state)
    Type reach = typeof(Reachability);
    count += PatchGuardByName(
      harmony, reach, nameof(Reachability.CanReach),
      new[] {
        typeof(IntVec3),
        typeof(LocalTargetInfo),
        typeof(PathEndMode),
        typeof(TraverseParms)
      },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, reach, nameof(Reachability.CanReachMapEdge),
      new[] { typeof(IntVec3), typeof(TraverseParms) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, reach, nameof(Reachability.CanReachUnfogged),
      new[] { typeof(IntVec3), typeof(TraverseParms) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, reach, nameof(Reachability.ClearCache), Type.EmptyTypes,
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, reach, nameof(Reachability.ClearCacheFor),
      new[] { typeof(Pawn) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, reach, nameof(Reachability.ClearCacheForHostile),
      new[] { typeof(Thing) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));

    // RegionTraverser (static Queue<BFSWorker> and Region.closedIndex)
    Type rt = typeof(RegionTraverser);
    count += PatchGuardByName(
      harmony, rt, nameof(RegionTraverser.BreadthFirstTraverse),
      new[] {
        typeof(Region),
        typeof(RegionEntryPredicate),
        typeof(RegionProcessor),
        typeof(int),
        typeof(RegionType)
      },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, rt, nameof(RegionTraverser.RecreateWorkers),
      Type.EmptyTypes,
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));

    // GenClosest (non-thread-safe SimplePool + live ListerThings scans)
    Type genClosest = typeof(GenClosest);
    count += PatchAllWrappedSimulationLock(
      harmony, genClosest, nameof(GenClosest.ClosestThingReachable));
    count += PatchAllWrappedSimulationLock(
      harmony, genClosest, nameof(GenClosest.RegionwiseBFSWorker));
    count += PatchAllWrappedSimulationLock(
      harmony, genClosest, nameof(GenClosest.ClosestThing_Global));
    count += PatchAllWrappedSimulationLock(
      harmony, genClosest, nameof(GenClosest.ClosestThing_Global_Reachable));

    // PawnPath.PeekNextCells(int, int) reuses a static List<IntVec3>.
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(PawnPath), nameof(PawnPath.PeekNextCells),
      new[] { typeof(int), typeof(int) }, patch,
      prefix: nameof(PrefixPawnPathPeekNextCells));

    // GenPlace (static cellThings/thingList + atomic stacking)
    Type gp = typeof(GenPlace);
    count += PatchGuardByName(
      harmony, gp, "TryPlaceDirect",
      new[] {
        typeof(Thing),
        typeof(IntVec3),
        typeof(Rot4),
        typeof(Map),
        typeof(Thing).MakeByRefType(),
        typeof(Action<Thing, int>)
      },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, gp, "PlaceSpotQualityAt",
      new[] {
        typeof(IntVec3),
        typeof(Rot4),
        typeof(Map),
        typeof(Thing),
        typeof(IntVec3),
        typeof(bool),
        typeof(Predicate<IntVec3>)
      },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));

    // CellFinder & Dijkstra<IntVec3>
    count += PatchGuardByName(
      harmony,
      typeof(CellFinder),
      nameof(CellFinder.TryFindBestPawnStandCell),
      new[] { typeof(Pawn), typeof(IntVec3).MakeByRefType(), typeof(bool) },
      nameof(EnterSimulationLock),
      nameof(ExitSimulationLock));
    count += PatchAllOverloads(
      harmony,
      typeof(Dijkstra<IntVec3>),
      "Run",
      nameof(EnterSimulationLock),
      nameof(ExitSimulationLock));

    count += PatchRoomSafety(harmony);
    return count;
  }

  private static int PatchJobAndResourceSafety(Harmony harmony) {
    int count = 0;

    // Serialize job selection + start so singleton WorkGivers and
    // CanReserve -> StartJob -> Reserve sequences run atomically.
    count += PatchWrappedSimulationLock(
      harmony, typeof(Pawn_JobTracker),
      "TryFindAndStartJob",
      Type.EmptyTypes);
    count += PatchWrappedSimulationLock(
      harmony, typeof(Pawn_JobTracker),
      nameof(Pawn_JobTracker.CheckForJobOverride),
      new[] { typeof(float), typeof(bool) });
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(Pawn_JobTracker),
      nameof(Pawn_JobTracker.StartJob));

    // WorkGiver_DoBill static scratch buffers
    Type doBill = typeof(WorkGiver_DoBill);
    count += PatchAllOverloads(
      harmony, doBill, "TryFindBestIngredientsHelper",
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchAllOverloads(
      harmony, doBill, "TryFindBestBillIngredientsInSet_AllowMix",
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchAllOverloads(
      harmony, doBill, "TryFindBestIngredientsInSet_NoMixHelper",
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));

    // JobMaker / ToilMaker / UniqueIDsManager
    count += PatchGuardByName(
      harmony, typeof(JobMaker), nameof(JobMaker.MakeJob), Type.EmptyTypes,
      nameof(EnterJobPoolLock), nameof(ExitJobPoolLock));
    count += PatchGuardByName(
      harmony, typeof(JobMaker), nameof(JobMaker.ReturnToPool),
      new[] { typeof(Job) },
      nameof(EnterJobPoolLock), nameof(ExitJobPoolLock));
    count += PatchGuardByName(
      harmony, typeof(ToilMaker), nameof(ToilMaker.MakeToil),
      new[] { typeof(string) },
      nameof(EnterJobPoolLock), nameof(ExitJobPoolLock));
    count += PatchGuardByName(
      harmony, typeof(ToilMaker), nameof(ToilMaker.ReturnToPool),
      new[] { typeof(Toil) },
      nameof(EnterJobPoolLock), nameof(ExitJobPoolLock));
    count += PatchAllOverloads(
      harmony, typeof(UniqueIDsManager), "GetNextID",
      nameof(EnterJobPoolLock), nameof(ExitJobPoolLock));

    // Thing.SpawnSetup / DeSpawn / Destroy / stack mutations (First/Last
    // priority covers foreign hooks such as Pick Up And Haul or storage
    // mods and prevents double-destroy races on shared ingredient stacks).
    Type thingType = typeof(Thing);
    count += PatchWrappedSimulationLock(
      harmony, thingType, nameof(Thing.SpawnSetup),
      new[] { typeof(Map), typeof(bool) });
    count += PatchWrappedSimulationLock(
      harmony, thingType, nameof(Thing.DeSpawn),
      new[] { typeof(DestroyMode) });
    count += PatchWrappedSimulationLock(
      harmony, thingType, nameof(Thing.Destroy),
      new[] { typeof(DestroyMode) });
    count += PatchWrappedSimulationLock(
      harmony, thingType, nameof(Thing.SplitOff),
      new[] { typeof(int) });
    count += PatchWrappedSimulationLock(
      harmony, thingType, nameof(Thing.TryAbsorbStack),
      new[] { typeof(Thing), typeof(bool) });

    // Pawn_CarryTracker (serializes SplitOff -> ThingOwner.TryAdd so
    // concurrent stack mutations cannot cause TryAdd to return > 0 while
    // leaving CarriedThing null).
    Type carryType = typeof(Pawn_CarryTracker);
    count += PatchAllWrappedSimulationLock(
      harmony, carryType, nameof(Pawn_CarryTracker.TryStartCarry));
    count += PatchAllWrappedSimulationLock(
      harmony, carryType, nameof(Pawn_CarryTracker.TryDropCarriedThing));
    count += PatchAllWrappedSimulationLock(
      harmony, carryType, nameof(Pawn_CarryTracker.DestroyCarriedThing));

    // ListerMergeables (mutated by Thing.SplitOff / TryAbsorbStack).
    Type lm = typeof(ListerMergeables);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, lm, nameof(ListerMergeables.ThingsPotentiallyNeedingMerging),
      Type.EmptyTypes, typeof(ParallelHazardGuards),
      prefix: nameof(EnterSimulationLock),
      postfix: nameof(SnapshotCellThingListPostfix),
      finalizer: nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, lm, "Check", new[] { typeof(Thing) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, lm, "CheckAdd", new[] { typeof(Thing) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, lm, "TryRemove", new[] { typeof(Thing) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, lm, nameof(ListerMergeables.RecalcAllInCell),
      new[] { typeof(IntVec3) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));

    // RealtimeMoteList
    Type rml = typeof(RealtimeMoteList);
    count += PatchGuardByName(
      harmony, rml, nameof(RealtimeMoteList.MoteSpawned),
      new[] { typeof(Mote) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, rml, nameof(RealtimeMoteList.MoteDespawned),
      new[] { typeof(Mote) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, rml, nameof(RealtimeMoteList.Clear), Type.EmptyTypes,
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, rml, nameof(RealtimeMoteList.MoteListUpdate), Type.EmptyTypes,
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));

    // ResourceCounter
    Type rc = typeof(ResourceCounter);
    count += PatchWrappedSimulationLock(
      harmony, rc, nameof(ResourceCounter.UpdateResourceCounts),
      Type.EmptyTypes);
    count += PatchGuardByName(
      harmony, rc, "ResetResourceCounts", Type.EmptyTypes,
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, rc, nameof(ResourceCounter.CheckUpdateResource),
      new[] { typeof(Thing) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, rc, nameof(ResourceCounter.GetCount),
      new[] { typeof(ThingDef) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, rc, nameof(ResourceCounter.GetCountIn),
      new[] { typeof(ThingRequestGroup) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, rc, nameof(ResourceCounter.GetCountIn),
      new[] { typeof(ThingCategoryDef) },
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, rc, "get_TotalHumanEdibleNutrition", Type.EmptyTypes,
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, rc, "get_TotalHumanBabyEdibleNutrition", Type.EmptyTypes,
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    count += PatchGuardByName(
      harmony, rc, nameof(ResourceCounter.ResourceCounterTick),
      Type.EmptyTypes,
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));

    return count;
  }

  private static int PatchRoomSafety(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    var prefix = new HarmonyMethod(patch, nameof(EnterRoomLock));
    var finalizer = new HarmonyMethod(patch, nameof(ExitRoomLock));
    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(typeof(Room))) {
      if (m.IsStatic || m.IsAbstract || m.IsGenericMethodDefinition ||
          !RoomGuardMethods.Contains(m.Name)) {
        continue;
      }
      HarmonyMethod? postfix = ResolveRoomSnapshotPostfix(m.ReturnType);
      harmony.Patch(m, prefix: prefix, postfix: postfix, finalizer: finalizer);
      count++;
    }
    return count;
  }

  private static HarmonyMethod? ResolveRoomSnapshotPostfix(Type returnType) {
    Type patch = typeof(ParallelHazardGuards);
    if (returnType == typeof(List<Thing>)) {
      return new HarmonyMethod(patch, nameof(SnapshotRoomThingListPostfix));
    }
    if (returnType == typeof(List<Region>)) {
      return new HarmonyMethod(patch, nameof(SnapshotRoomRegionListPostfix));
    }
    return null;
  }

  private static int PatchMapPawnsAndPawnsFinder(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    Type mp = typeof(MapPawns);
    int count = 0;

    // Bypass MapPawns.AssertMainThread only on active parallel workers
    // because every public MapPawns entry point is serialized under
    // SimulationLock and list results are snapshotted before unlock.
    count += HarmonyPatchHelper.PatchOptional(
      harmony, mp, "AssertMainThread", Type.EmptyTypes, patch,
      prefix: nameof(PrefixAssertMainThread));

    var mutators = new HashSet<string>(StringComparer.Ordinal) {
      nameof(MapPawns.RegisterPawn),
      nameof(MapPawns.DeRegisterPawn),
      nameof(MapPawns.UpdateRegistryForPawn),
      nameof(MapPawns.RegisterShambler),
      nameof(MapPawns.DeregisterShambler)
    };
    foreach (string mutator in mutators) {
      count += PatchGuardByName(
        harmony, mp, mutator, new[] { typeof(Pawn) },
        nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    }

    var prefix = new HarmonyMethod(patch, nameof(EnterMapPawnsReadLock));
    var finalizer = new HarmonyMethod(patch, nameof(ExitMapPawnsReadLock));
    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(mp)) {
      if (!m.IsPublic || m.IsStatic || m.IsAbstract ||
          m.IsGenericMethodDefinition || m.Name.StartsWith("<") ||
          m.Name == nameof(MapPawns.LogListedPawns) ||
          mutators.Contains(m.Name)) {
        continue;
      }
      HarmonyMethod? postfix = ResolveSnapshotPostfix(m.ReturnType);
      harmony.Patch(m, prefix: prefix, postfix: postfix, finalizer: finalizer);
      count++;
    }

    Type pf = typeof(PawnsFinder);
    count += PatchGuardByName(
      harmony, pf, nameof(PawnsFinder.Clear), Type.EmptyTypes,
      nameof(EnterSimulationLock), nameof(ExitSimulationLock));
    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(pf)) {
      if (!m.IsPublic || !m.IsStatic || m.IsAbstract ||
          m.IsGenericMethodDefinition || m.Name.StartsWith("<") ||
          m.Name == nameof(PawnsFinder.Clear)) {
        continue;
      }
      HarmonyMethod? postfix = ResolveSnapshotPostfix(m.ReturnType);
      harmony.Patch(m, prefix: prefix, postfix: postfix, finalizer: finalizer);
      count++;
    }

    return count;
  }

  private static HarmonyMethod? ResolveSnapshotPostfix(Type returnType) {
    Type patch = typeof(ParallelHazardGuards);
    if (returnType == typeof(List<Pawn>)) {
      return new HarmonyMethod(patch, nameof(SnapshotPawnListPostfix));
    }
    if (returnType == typeof(IReadOnlyList<Pawn>)) {
      return new HarmonyMethod(
        patch, nameof(SnapshotPawnReadOnlyListPostfix));
    }
    if (returnType == typeof(List<Faction>)) {
      return new HarmonyMethod(patch, nameof(SnapshotFactionListPostfix));
    }
    return null;
  }

  // ---- Worker read locks and snapshot postfixes ----

  private static bool PrefixAssertMainThread() =>
    !ParallelTickContext.IsWorkerThread;

  private static void EnterMapPawnsReadLock(out int __state) {
    if (!ParallelTickContext.IsWorkerThread) {
      __state = 0;
      return;
    }
    SimulationLock.Enter();
    int depth = ++_mapPawnsReadDepth;
    __state = depth == 1 ? 2 : 1;
  }

  private static void ExitMapPawnsReadLock(int __state) {
    if (__state == 0) {
      return;
    }
    if (_mapPawnsReadDepth > 0) {
      _mapPawnsReadDepth--;
    }
    SimulationLock.Exit();
  }

  private static void SnapshotPawnListPostfix(
    int __state,
    ref List<Pawn>? __result) {
    if (__state == 2 && __result != null) {
      __result = new List<Pawn>(__result);
    }
  }

  private static void SnapshotPawnReadOnlyListPostfix(
    int __state,
    ref IReadOnlyList<Pawn>? __result) {
    if (__state == 2 && __result != null) {
      __result = __result.Count == 0
        ? Array.Empty<Pawn>()
        : new List<Pawn>(__result);
    }
  }

  private static void SnapshotFactionListPostfix(
    int __state,
    ref List<Faction>? __result) {
    if (__state == 2 && __result != null) {
      __result = new List<Faction>(__result);
    }
  }

  private static void SnapshotAttackTargetListPostfix(
    ref List<IAttackTarget>? __result) {
    if (!ParallelTickContext.IsWorkerThread || __result == null) {
      return;
    }
    __result = new List<IAttackTarget>(__result);
  }

  private static bool PrefixPawnPathPeekNextCells(
    PawnPath __instance,
    int count,
    int curWaypointIndexOffset,
    ref List<IntVec3> __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    List<IntVec3> buf = _workerTmpPeekCells ??= new List<IntVec3>(32);
    __instance.PeekNextCells(count, buf, curWaypointIndexOffset);
    __result = buf;
    return false;
  }

  private static void SnapshotCellThingListPostfix(
    ref List<Thing>? __result) {
    if (!ParallelTickContext.IsWorkerThread || __result == null) {
      return;
    }
    __result = __result.Count == 0
      ? WorkerEmptyThingList
      : new List<Thing>(__result);
  }

  private static void EnterRoomLock(out int __state) {
    if (!ParallelTickContext.IsWorkerThread) {
      __state = 0;
      return;
    }
    SimulationLock.Enter();
    int depth = ++_roomReadDepth;
    __state = depth == 1 ? 2 : 1;
  }

  private static void ExitRoomLock(int __state) {
    if (__state == 0) {
      return;
    }
    if (_roomReadDepth > 0) {
      _roomReadDepth--;
    }
    SimulationLock.Exit();
  }

  private static void SnapshotRoomThingListPostfix(
    int __state,
    ref List<Thing>? __result) {
    if (__state == 2 && __result != null) {
      __result = new List<Thing>(__result);
    }
  }

  private static void SnapshotRoomRegionListPostfix(
    int __state,
    ref List<Region>? __result) {
    if (__state == 2 && __result != null) {
      __result = new List<Region>(__result);
    }
  }
}
