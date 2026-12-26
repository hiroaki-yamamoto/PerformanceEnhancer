using System.Collections.Frozen;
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
  // Read-only shared empty list matching vanilla ThingGrid / ListerThings
  // empty-list semantics to avoid per-cell allocations on empty queries.
  private static readonly List<Thing> WorkerEmptyThingList = new(0);

  private static readonly FrozenSet<string> RoomGuardMethods = new[] {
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
  }.ToFrozenSet(StringComparer.Ordinal);

  private static readonly FrozenSet<string> MapPawnsMutators = new[] {
    nameof(MapPawns.RegisterPawn),
    nameof(MapPawns.DeRegisterPawn),
    nameof(MapPawns.UpdateRegistryForPawn),
    nameof(MapPawns.RegisterShambler),
    nameof(MapPawns.DeregisterShambler)
  }.ToFrozenSet(StringComparer.Ordinal);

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
    Type[] thingMapArgs = { typeof(Thing), typeof(Map) };
    count += PatchSimulationLock(
      harmony, rlu, nameof(RegionListersUpdater.RegisterInRegions),
      thingMapArgs);
    count += PatchSimulationLock(
      harmony, rlu, nameof(RegionListersUpdater.DeregisterInRegions),
      thingMapArgs);

    // 3. ReservationManager + sibling reservation managers. Wrap with
    // First/Last priority so PE's ReservationIndexModule and foreign prefixes
    // (ArchoStorage, Replace_Stuff, PUAHSharedStorage) run inside the lock.
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(ReservationManager),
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
      "LogCouldNotReserveError");
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(Pawn), nameof(Pawn.ClearReservationsForJob));
    count += PatchSiblingReservationManagers(harmony);

    // 4. DesignationManager (designations dictionaries + tmpDesignations)
    Type des = typeof(DesignationManager);
    count += PatchSimulationLock(
      harmony, des, nameof(DesignationManager.AddDesignation),
      new[] { typeof(Designation) });
    count += PatchSimulationLock(
      harmony, des, nameof(DesignationManager.RemoveDesignation),
      new[] { typeof(Designation) });
    count += PatchSimulationLock(
      harmony, des, nameof(DesignationManager.TryRemoveDesignation),
      new[] { typeof(IntVec3), typeof(DesignationDef) });
    count += PatchSimulationLock(
      harmony, des, nameof(DesignationManager.RemoveAllDesignationsOn),
      new[] { typeof(Thing), typeof(bool) });
    count += PatchSimulationLock(
      harmony, des, nameof(DesignationManager.TryRemoveDesignationOn),
      new[] { typeof(Thing), typeof(DesignationDef) });
    count += PatchSimulationLock(
      harmony, des, nameof(DesignationManager.RemoveAllDesignationsOfDef),
      new[] { typeof(DesignationDef) });
    count += PatchSimulationLock(
      harmony, des, nameof(DesignationManager.AllDesignationsAt),
      new[] { typeof(IntVec3) });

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
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(WealthWatcher),
      nameof(WealthWatcher.ForceRecount),
      "CalculateWealthFloors");

    // 8. SituationalThoughtHandler (serialized on SimulationLock to prevent
    // cycles with MapPawns/Room/WealthWatcher and cross-handler stripes)
    Type sit = typeof(SituationalThoughtHandler);
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      sit,
      "UpdateAllMoodThoughts",
      nameof(SituationalThoughtHandler.AppendMoodThoughts));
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
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(PawnCapacitiesHandler),
      nameof(PawnCapacitiesHandler.GetLevel),
      nameof(PawnCapacitiesHandler.Notify_CapacityLevelsDirty));

    // 12. AttackTargetsCache locking + worker snapshot copy
    Type atc = typeof(AttackTargetsCache);
    count += PatchWrappedSimulationLockWithPostfix(
      harmony,
      atc,
      nameof(AttackTargetsCache.GetPotentialTargetsFor),
      new[] { typeof(IAttackTargetSearcher) },
      nameof(SnapshotAttackTargetListPostfix));
    count += PatchSimulationLock(
      harmony, atc, "RegisterTarget", new[] { typeof(IAttackTarget) });
    count += PatchSimulationLock(
      harmony, atc, "DeregisterTarget", new[] { typeof(IAttackTarget) });
    count += PatchSimulationLock(
      harmony, atc, nameof(AttackTargetsCache.UpdateTarget),
      new[] { typeof(IAttackTarget) });
    count += PatchSimulationLock(
      harmony, atc, nameof(AttackTargetsCache.Notify_FactionHostilityChanged),
      new[] { typeof(Faction), typeof(Faction) });
    count += PatchSimulationLock(
      harmony, atc, "Notify_FactionAdded", new[] { typeof(Faction) });
    count += PatchSimulationLock(
      harmony, atc, "Notify_FactionRemoved", new[] { typeof(Faction) });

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

    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(EntityCodex),
      nameof(EntityCodex.SetDiscovered),
      nameof(EntityCodex.Discovered),
      nameof(EntityCodex.Hidden));

    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(HiddenItemsManager),
      nameof(HiddenItemsManager.SetDiscovered),
      nameof(HiddenItemsManager.Hidden),
      nameof(HiddenItemsManager.ClearHiddenDefs));

    // Protects static CompSightstealer.lastNotified across concurrent reveals.
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(CompSightstealer), "Notify_BecameVisible");

    return count;
  }

  private static int PatchTaleManagerSafety(Harmony harmony) {
    return PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(TaleManager),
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
      nameof(TaleManager.LogTaleInterestSummary));
  }

  private static int PatchSiblingReservationManagers(Harmony harmony) {
    int count = 0;

    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(PawnDestinationReservationManager),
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
      nameof(PawnDestinationReservationManager.ObsoleteAllClaimedBy));

    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(EnrouteManager),
      nameof(EnrouteManager.AddEnroute),
      nameof(EnrouteManager.GetEnroute),
      nameof(EnrouteManager.AnyEnrouteTo),
      nameof(EnrouteManager.Notify_ContainerDespawned),
      nameof(EnrouteManager.SendReservations),
      nameof(EnrouteManager.ReleaseFor),
      nameof(EnrouteManager.ReleaseAllClaimedBy),
      nameof(EnrouteManager.InterruptEnroutePawns));

    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(PhysicalInteractionReservationManager),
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
      nameof(PhysicalInteractionReservationManager.ReleaseAllClaimedBy));

    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(AttackTargetReservationManager),
      nameof(AttackTargetReservationManager.Reserve),
      nameof(AttackTargetReservationManager.Release),
      nameof(AttackTargetReservationManager.CanReserve),
      nameof(AttackTargetReservationManager.IsReservedBy),
      nameof(AttackTargetReservationManager.ReleaseAllForTarget),
      nameof(AttackTargetReservationManager.ReleaseClaimedBy),
      nameof(AttackTargetReservationManager.ReleaseAllClaimedBy),
      nameof(AttackTargetReservationManager.FirstReservationFor),
      "GetReservationsCount",
      "GetMaxPreferredReservationsCount");

    return count;
  }

  private static int PatchMapAndPathSafety(Harmony harmony) {
    int count = 0;

    // ThingGrid mutations and snapshots
    Type tg = typeof(ThingGrid);
    count += PatchSimulationLock(
      harmony, tg, nameof(ThingGrid.Register), new[] { typeof(Thing) });
    count += PatchSimulationLock(
      harmony, tg, "RegisterInCell",
      new[] { typeof(Thing), typeof(IntVec3) });
    count += PatchSimulationLock(
      harmony, tg, nameof(ThingGrid.Deregister),
      new[] { typeof(Thing), typeof(bool) });
    count += PatchSimulationLock(
      harmony, tg, "DeregisterInCell",
      new[] { typeof(Thing), typeof(IntVec3) });
    count += PatchWrappedSimulationLockWithPostfix(
      harmony, tg, nameof(ThingGrid.ThingsListAt),
      new[] { typeof(IntVec3) }, nameof(SnapshotCellThingListPostfix));
    count += PatchWrappedSimulationLockWithPostfix(
      harmony, tg, nameof(ThingGrid.ThingsListAtFast),
      new[] { typeof(IntVec3) }, nameof(SnapshotCellThingListPostfix));
    count += PatchWrappedSimulationLockWithPostfix(
      harmony, tg, nameof(ThingGrid.ThingsListAtFast),
      new[] { typeof(int) }, nameof(SnapshotCellThingListPostfix));
    count += PatchSimulationLock(
      harmony, tg, nameof(ThingGrid.ThingAt),
      new[] { typeof(IntVec3), typeof(ThingCategory) });
    count += PatchSimulationLock(
      harmony, tg, nameof(ThingGrid.ThingAt),
      new[] { typeof(IntVec3), typeof(ThingDef) });

    // ListerThings mutations and snapshot reads (ThingsInGroup/ThingsOfDef
    // both route through ThingsMatching and return live internal lists).
    Type lt = typeof(ListerThings);
    count += PatchSimulationLock(
      harmony, lt, nameof(ListerThings.Add), new[] { typeof(Thing) });
    count += PatchSimulationLock(
      harmony, lt, nameof(ListerThings.Remove), new[] { typeof(Thing) });
    count += PatchSimulationLock(
      harmony, lt, nameof(ListerThings.Clear), Type.EmptyTypes);
    count += PatchWrappedSimulationLockWithPostfix(
      harmony, lt, nameof(ListerThings.ThingsMatching),
      new[] { typeof(ThingRequest) }, nameof(SnapshotCellThingListPostfix));

    // Region caches (instance cachedDangers / cachedBaseDesiredPlantsCount
    // and static cachedSafeTemperatureRanges dictionaries).
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(Region),
      nameof(Region.DangerFor),
      nameof(Region.GetBaseDesiredPlantsCount),
      nameof(Region.ClearStaticData));

    // Pawn_PathFollower state transitions and request consumption (prevents
    // concurrent StopDead/StartPath/Dispose clearing curPathRequest or path
    // mid-PatherTick on another worker thread).
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(Pawn_PathFollower),
      nameof(Pawn_PathFollower.PatherTick),
      nameof(Pawn_PathFollower.StartPath),
      nameof(Pawn_PathFollower.StopDead),
      nameof(Pawn_PathFollower.ResetToCurrentPosition),
      "SetNewPathRequest",
      "DisposeAndClearCurPathRequest",
      "DisposeAndClearCurPath");

    // PathFinder & PawnPathPool (GetPath reads MapPawns)
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(PathFinder),
      nameof(PathFinder.FindPathNow),
      nameof(PathFinder.PushRequest));
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(PawnPathPool),
      nameof(PawnPathPool.GetPath),
      "ReturnPath");

    // Reachability (per-map mutable BFS state)
    Type reach = typeof(Reachability);
    count += PatchSimulationLock(
      harmony, reach, nameof(Reachability.CanReach),
      new[] {
        typeof(IntVec3),
        typeof(LocalTargetInfo),
        typeof(PathEndMode),
        typeof(TraverseParms)
      });
    count += PatchSimulationLock(
      harmony, reach, nameof(Reachability.CanReachMapEdge),
      new[] { typeof(IntVec3), typeof(TraverseParms) });
    count += PatchSimulationLock(
      harmony, reach, nameof(Reachability.CanReachUnfogged),
      new[] { typeof(IntVec3), typeof(TraverseParms) });
    count += PatchSimulationLock(
      harmony, reach, nameof(Reachability.ClearCache), Type.EmptyTypes);
    count += PatchSimulationLock(
      harmony, reach, nameof(Reachability.ClearCacheFor),
      new[] { typeof(Pawn) });
    count += PatchSimulationLock(
      harmony, reach, nameof(Reachability.ClearCacheForHostile),
      new[] { typeof(Thing) });

    // RegionTraverser (static Queue<BFSWorker> and Region.closedIndex)
    Type rt = typeof(RegionTraverser);
    count += PatchSimulationLock(
      harmony, rt, nameof(RegionTraverser.BreadthFirstTraverse),
      new[] {
        typeof(Region),
        typeof(RegionEntryPredicate),
        typeof(RegionProcessor),
        typeof(int),
        typeof(RegionType)
      });
    count += PatchSimulationLock(
      harmony, rt, nameof(RegionTraverser.RecreateWorkers), Type.EmptyTypes);

    // GenClosest (non-thread-safe SimplePool + live ListerThings scans)
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(GenClosest),
      nameof(GenClosest.ClosestThingReachable),
      nameof(GenClosest.RegionwiseBFSWorker),
      nameof(GenClosest.ClosestThing_Global),
      nameof(GenClosest.ClosestThing_Global_Reachable));

    // PawnPath.PeekNextCells(int, int) reuses a static List<IntVec3>.
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(PawnPath), nameof(PawnPath.PeekNextCells),
      new[] { typeof(int), typeof(int) }, typeof(ParallelHazardGuards),
      prefix: nameof(PrefixPawnPathPeekNextCells));

    // GenPlace (static cellThings/thingList + atomic stacking)
    Type gp = typeof(GenPlace);
    count += PatchSimulationLock(
      harmony, gp, "TryPlaceDirect",
      new[] {
        typeof(Thing),
        typeof(IntVec3),
        typeof(Rot4),
        typeof(Map),
        typeof(Thing).MakeByRefType(),
        typeof(Action<Thing, int>)
      });
    count += PatchSimulationLock(
      harmony, gp, "PlaceSpotQualityAt",
      new[] {
        typeof(IntVec3),
        typeof(Rot4),
        typeof(Map),
        typeof(Thing),
        typeof(IntVec3),
        typeof(bool),
        typeof(Predicate<IntVec3>)
      });

    // CellFinder & Dijkstra<IntVec3>
    count += PatchSimulationLock(
      harmony,
      typeof(CellFinder),
      nameof(CellFinder.TryFindBestPawnStandCell),
      new[] { typeof(Pawn), typeof(IntVec3).MakeByRefType(), typeof(bool) });
    count += PatchSimulationLockOverloads(
      harmony, typeof(Dijkstra<IntVec3>), "Run");

    count += PatchRoomSafety(harmony);
    return count;
  }

  private static int PatchJobAndResourceSafety(Harmony harmony) {
    int count = 0;

    // Serialize job selection + start so singleton WorkGivers and
    // CanReserve -> StartJob -> Reserve sequences run atomically.
    Type jobTracker = typeof(Pawn_JobTracker);
    count += PatchWrappedSimulationLock(
      harmony, jobTracker, "TryFindAndStartJob", Type.EmptyTypes);
    count += PatchWrappedSimulationLock(
      harmony, jobTracker, nameof(Pawn_JobTracker.CheckForJobOverride),
      new[] { typeof(float), typeof(bool) });
    count += PatchAllWrappedSimulationLock(
      harmony, jobTracker, nameof(Pawn_JobTracker.StartJob));

    // WorkGiver_DoBill static scratch buffers
    Type doBill = typeof(WorkGiver_DoBill);
    count += PatchSimulationLockOverloads(
      harmony, doBill, "TryFindBestIngredientsHelper");
    count += PatchSimulationLockOverloads(
      harmony, doBill, "TryFindBestBillIngredientsInSet_AllowMix");
    count += PatchSimulationLockOverloads(
      harmony, doBill, "TryFindBestIngredientsInSet_NoMixHelper");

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

    // GenSpawn.Spawn (First/Last priority covers foreign prefixes/postfixes
    // such as Replace_Stuff.NewThing.TransferSettings and unguarded callers
    // like MoteMaker.MakeInteractionOverlay -> GenSpawn.Spawn).
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(GenSpawn), nameof(GenSpawn.Spawn));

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
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(Pawn_CarryTracker),
      nameof(Pawn_CarryTracker.TryStartCarry),
      nameof(Pawn_CarryTracker.TryDropCarriedThing),
      nameof(Pawn_CarryTracker.DestroyCarriedThing));

    // ListerMergeables (mutated by Thing.SplitOff / TryAbsorbStack).
    Type lm = typeof(ListerMergeables);
    count += PatchWrappedSimulationLockWithPostfix(
      harmony, lm, nameof(ListerMergeables.ThingsPotentiallyNeedingMerging),
      Type.EmptyTypes, nameof(SnapshotCellThingListPostfix));
    count += PatchSimulationLock(
      harmony, lm, "Check", new[] { typeof(Thing) });
    count += PatchSimulationLock(
      harmony, lm, "CheckAdd", new[] { typeof(Thing) });
    count += PatchSimulationLock(
      harmony, lm, "TryRemove", new[] { typeof(Thing) });
    count += PatchSimulationLock(
      harmony, lm, nameof(ListerMergeables.RecalcAllInCell),
      new[] { typeof(IntVec3) });

    // RealtimeMoteList
    Type rml = typeof(RealtimeMoteList);
    count += PatchSimulationLock(
      harmony, rml, nameof(RealtimeMoteList.MoteSpawned),
      new[] { typeof(Mote) });
    count += PatchSimulationLock(
      harmony, rml, nameof(RealtimeMoteList.MoteDespawned),
      new[] { typeof(Mote) });
    count += PatchSimulationLock(
      harmony, rml, nameof(RealtimeMoteList.Clear), Type.EmptyTypes);
    count += PatchSimulationLock(
      harmony, rml, nameof(RealtimeMoteList.MoteListUpdate), Type.EmptyTypes);

    // ResourceCounter
    Type rc = typeof(ResourceCounter);
    count += PatchWrappedSimulationLock(
      harmony, rc, nameof(ResourceCounter.UpdateResourceCounts),
      Type.EmptyTypes);
    count += PatchSimulationLock(
      harmony, rc, "ResetResourceCounts", Type.EmptyTypes);
    count += PatchSimulationLock(
      harmony, rc, nameof(ResourceCounter.CheckUpdateResource),
      new[] { typeof(Thing) });
    count += PatchSimulationLock(
      harmony, rc, nameof(ResourceCounter.GetCount),
      new[] { typeof(ThingDef) });
    count += PatchSimulationLock(
      harmony, rc, nameof(ResourceCounter.GetCountIn),
      new[] { typeof(ThingRequestGroup) });
    count += PatchSimulationLock(
      harmony, rc, nameof(ResourceCounter.GetCountIn),
      new[] { typeof(ThingCategoryDef) });
    count += PatchSimulationLock(
      harmony, rc, "get_TotalHumanEdibleNutrition", Type.EmptyTypes);
    count += PatchSimulationLock(
      harmony, rc, "get_TotalHumanBabyEdibleNutrition", Type.EmptyTypes);
    count += PatchSimulationLock(
      harmony, rc, nameof(ResourceCounter.ResourceCounterTick),
      Type.EmptyTypes);

    return count;
  }

  private static int PatchRoomSafety(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    var prefix = new HarmonyMethod(patch, nameof(EnterRoomLock));
    var finalizer = new HarmonyMethod(patch, nameof(ExitRoomLock));
    var thingPostfix = new HarmonyMethod(
      patch, nameof(SnapshotRoomThingListPostfix));
    var regionPostfix = new HarmonyMethod(
      patch, nameof(SnapshotRoomRegionListPostfix));

    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(typeof(Room))) {
      if (m.IsStatic || m.IsAbstract || m.IsGenericMethodDefinition ||
          !RoomGuardMethods.Contains(m.Name)) {
        continue;
      }
      HarmonyMethod? postfix = m.ReturnType == typeof(List<Thing>)
        ? thingPostfix
        : m.ReturnType == typeof(List<Region>)
          ? regionPostfix
          : null;
      harmony.Patch(m, prefix: prefix, postfix: postfix, finalizer: finalizer);
      count++;
    }
    return count;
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

    Type[] pawnArgs = { typeof(Pawn) };
    foreach (string mutator in MapPawnsMutators) {
      count += PatchSimulationLock(harmony, mp, mutator, pawnArgs);
    }

    var prefix = new HarmonyMethod(patch, nameof(EnterMapPawnsReadLock));
    var finalizer = new HarmonyMethod(patch, nameof(ExitMapPawnsReadLock));
    var pawnListPostfix = new HarmonyMethod(
      patch, nameof(SnapshotPawnListPostfix));
    var pawnReadOnlyPostfix = new HarmonyMethod(
      patch, nameof(SnapshotPawnReadOnlyListPostfix));
    var factionListPostfix = new HarmonyMethod(
      patch, nameof(SnapshotFactionListPostfix));

    HarmonyMethod? ResolvePostfix(Type returnType) {
      if (returnType == typeof(List<Pawn>)) {
        return pawnListPostfix;
      }
      if (returnType == typeof(IReadOnlyList<Pawn>)) {
        return pawnReadOnlyPostfix;
      }
      if (returnType == typeof(List<Faction>)) {
        return factionListPostfix;
      }
      return null;
    }

    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(mp)) {
      if (!m.IsPublic || m.IsStatic || m.IsAbstract ||
          m.IsGenericMethodDefinition || m.Name.StartsWith('<') ||
          m.Name == nameof(MapPawns.LogListedPawns) ||
          MapPawnsMutators.Contains(m.Name)) {
        continue;
      }
      harmony.Patch(
        m,
        prefix: prefix,
        postfix: ResolvePostfix(m.ReturnType),
        finalizer: finalizer);
      count++;
    }

    Type pf = typeof(PawnsFinder);
    count += PatchSimulationLock(
      harmony, pf, nameof(PawnsFinder.Clear), Type.EmptyTypes);
    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(pf)) {
      if (!m.IsPublic || !m.IsStatic || m.IsAbstract ||
          m.IsGenericMethodDefinition || m.Name.StartsWith('<') ||
          m.Name == nameof(PawnsFinder.Clear)) {
        continue;
      }
      harmony.Patch(
        m,
        prefix: prefix,
        postfix: ResolvePostfix(m.ReturnType),
        finalizer: finalizer);
      count++;
    }

    return count;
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
