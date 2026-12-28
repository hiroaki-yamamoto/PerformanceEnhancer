using System.Collections.Frozen;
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

  private static readonly FrozenSet<string> RoomStatsWriteMethods = new[] {
    "UpdateRoomStatsAndRole",
    "AddDistrict",
    "RemoveDistrict",
    "Notify_ContainedThingSpawnedOrDespawned",
    "Notify_TerrainChanged",
    "Notify_BedTypeChanged",
    "Notify_RoofChanged",
    "Notify_RoomShapeChanged"
  }.ToFrozenSet(StringComparer.Ordinal);

  [ThreadStatic]
  private static int _roomReadDepth;

  [ThreadStatic]
  private static List<IntVec3>? _workerTmpPeekCells;

  private const int CorpseRitualObservedGraceTicks = 60000;

  private static Func<object, Toil?>? _getPlaceHauledToil;
  private static Func<object, Toil?>? _getPlacedThingsToil;
  private static Func<object, TargetIndex>? _getPlacedThingsContainerIndex;
  private static bool _meleeThreatHasForeignPatches;
  private static AccessTools.FieldRef<Corpse, ThingOwner<Pawn>>?
    _corpseInnerContainerRef;
  private static bool _corpseGiveObservedHasForeignPatches;

  private readonly struct JobDriverTickState {
    public readonly JobTickGate? Gate;
    public readonly int ThreadId;

    public JobDriverTickState(JobTickGate? gate, int threadId) {
      Gate = gate;
      ThreadId = threadId;
    }
  }

  private readonly struct JobMutationState {
    public readonly JobTickGate? Gate;
    public readonly bool SimLockAcquired;
    public readonly bool MutationAcquired;

    public JobMutationState(
      JobTickGate? gate,
      bool simLockAcquired,
      bool mutationAcquired) {
      Gate = gate;
      SimLockAcquired = simLockAcquired;
      MutationAcquired = mutationAcquired;
    }
  }

  private static readonly ConditionalWeakTable<Pawn_JobTracker, JobTickGate>
    JobTickGates = new();
  private static readonly Action<Action> EnqueueJobGateFallback =
    static action => ParallelPawnTickModule.CommitQueue.Enqueue(action);
  private static readonly Action<Exception> LogDeferredJobGateError =
    static ex => {
      ParallelTickContext.RecordError();
      ParallelPawnTickModule.CommitQueue.Enqueue(() => Log.Error(
        $"[PerformanceEnhancer] Deferred job mutation error: {ex}"));
    };

  [ThreadStatic]
  private static int _pawnTeardownDepth;

  private static void ClearJobTickGates() {
    JobTickGates.Clear();
  }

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

    // 3. ReservationManager (Level 2b RW lock) + sibling reservation managers.
    count += PatchReservationConcurrentSafety(harmony);
    count += PatchSiblingReservationManagers(harmony);

    // 4. DesignationManager (pure Level 3 leaf RW + TLS buffer).
    count += PatchDesignationConcurrentSafety(harmony);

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

    // 8 & 9. SituationalThoughtHandler & MemoryThoughtHandler
    // (patched in ParallelHazardGuards.Thoughts.cs with wait-free snapshots,
    // optimistic out-of-lock evaluation, leaf gates, and memory CoW).

    // 10. PawnRenderTree (dynamicNodeTypeInstances + virtual node hooks)
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(PawnRenderTree), "SetupDynamicNodes");

    // 11. PawnCapacitiesHandler (Level 2c RW lock + cache-hit fast path)
    count += PatchCapacitiesConcurrentSafety(harmony);

    // 12. AttackTargetsCache (lock-free snapshot read + Level 3 write).
    count += PatchAttackTargetsConcurrentSafety(harmony);

    // 13. TaleManager (Level 2f pure-leaf RW lock).
    count += PatchTaleManagerConcurrentSafety(harmony);

    // 14. EntityCodex, HiddenItemsManager, and CompSightstealer
    // (unsynchronized discovery sets/dicts and static lastNotified).
    count += PatchAnomalyDiscoverySafety(harmony);

    return count;
  }

  private static int PatchAnomalyDiscoverySafety(Harmony harmony) {
    int count = 0;

    count += PatchEntityCodexConcurrentSafety(harmony);

    count += PatchHiddenItemsConcurrentSafety(harmony);

    // Protects static CompSightstealer.lastNotified across concurrent reveals.
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(CompSightstealer), "Notify_BecameVisible");

    return count;
  }

  private static int PatchSiblingReservationManagers(Harmony harmony) {
    int count = 0;

    count += PatchPawnDestReservationConcurrentSafety(harmony);
    count += PatchEnrouteConcurrentSafety(harmony);

    count += PatchPhysicalReservationSafety(harmony);
    count += PatchAttackReservationSafety(harmony);

    return count;
  }

  private static int PatchMapAndPathSafety(Harmony harmony) {
    int count = 0;

    // ThingGrid (Level 3a RW lock) and ListerThings (Level 3b RW lock +
    // cached immutable snapshots).
    count += PatchThingGridConcurrentSafety(harmony);
    count += PatchListerThingsConcurrentSafety(harmony);

    // Region caches (DangerFor is TLS-memoized in JobSearch.cs; desired
    // plant counts and static temperature range clear stay on Level 1).
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(Region),
      nameof(Region.GetBaseDesiredPlantsCount),
      nameof(Region.ClearStaticData));

    // Pawn_PathFollower (Level 2a per-instance lock + PatherTick fast path).
    count += PatchPathFollowerConcurrentSafety(harmony);

    // PathFinder & PawnPathPool (task-parallel A*, leaf QueueLock, leaf
    // PawnPathPoolLock; see ParallelHazardGuards.PathFinding.cs).
    count += PatchPathFinderTaskParallelSafety(harmony);

    // Reachability cache invalidations stay serialized; CanReach /
    // CanReachMapEdge / CanReachUnfogged / RegionTraverser / GenClosest use
    // thread-local BFS + leaf locks (see ParallelHazardGuards.JobSearch.cs).
    Type reach = typeof(Reachability);
    count += PatchSimulationLock(
      harmony, reach, nameof(Reachability.ClearCache), Type.EmptyTypes);
    count += PatchSimulationLock(
      harmony, reach, nameof(Reachability.ClearCacheFor),
      new[] { typeof(Pawn) });
    count += PatchSimulationLock(
      harmony, reach, nameof(Reachability.ClearCacheForHostile),
      new[] { typeof(Thing) });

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
    if (!_genPlaceThingListIsolated) {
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
    }

    // CellFinder & Dijkstra<IntVec3> (lock-free when TLS scratch isolated).
    if (!_cellFinderStandCellScratchIsolated) {
      count += PatchSimulationLock(
        harmony,
        typeof(CellFinder),
        nameof(CellFinder.TryFindBestPawnStandCell),
        new[] {
          typeof(Pawn), typeof(IntVec3).MakeByRefType(), typeof(bool)
        });
    }
    if (!_dijkstraIntVec3ScratchIsolated) {
      count += PatchSimulationLockOverloads(
        harmony, typeof(Dijkstra<IntVec3>), "Run");
    }

    count += PatchRoomSafety(harmony);
    return count;
  }

  private static int PatchJobAndResourceSafety(Harmony harmony) {
    int count = 0;

    // Job commits, transitions, and cleanup run under SimulationLock and
    // update each tracker's JobTickGate mutation flag. Cross-pawn
    // EndCurrentJob requests (outside Kill/DeSpawn/Destroy teardown) defer
    // via JobTickGate until the owning worker finishes DriverTick.
    // Optimistic search phases for TryFindAndStartJob / CheckForJobOverride
    // are wired in ParallelHazardGuards.JobSearch.cs.
    Type jobTracker = typeof(Pawn_JobTracker);
    if (_jobPawnRef == null && AccessTools.Field(jobTracker, "pawn") != null) {
      _jobPawnRef =
        AccessTools.FieldRefAccess<Pawn_JobTracker, Pawn>("pawn");
    }
    count += PatchMethodsWrappedGuard(
      harmony,
      jobTracker,
      nameof(EnterJobTrackerMutation),
      nameof(ExitJobTrackerMutation),
      nameof(Pawn_JobTracker.StartJob),
      "CleanupCurrentJob");
    MethodInfo? endCurrentJob = AccessTools.Method(
      jobTracker,
      nameof(Pawn_JobTracker.EndCurrentJob),
      new[] { typeof(JobCondition), typeof(bool), typeof(bool) });
    if (endCurrentJob != null) {
      harmony.Patch(
        endCurrentJob,
        prefix: new HarmonyMethod(
          typeof(ParallelHazardGuards), nameof(PrefixEndCurrentJob)) {
          priority = Priority.First
        },
        finalizer: new HarmonyMethod(
          typeof(ParallelHazardGuards), nameof(ExitJobTrackerMutation)) {
          priority = Priority.Last
        });
      count++;
    } else {
      count += PatchAllWrappedGuard(
        harmony,
        jobTracker,
        nameof(Pawn_JobTracker.EndCurrentJob),
        nameof(EnterJobTrackerMutation),
        nameof(ExitJobTrackerMutation));
    }

    // Pawn_WorkSettings: lock-free GetPriority and ordered WorkGiver
    // snapshots; falls back to SimulationLock when foreign patches (such as
    // WorkRoles) are attached or priorities are uninitialized.
    count += PatchWorkSettingsConcurrentSafety(harmony);

    // WorkGiver_DoBill scratch buffers are TLS-isolated in
    // ParallelHazardGuards.DoBill.cs; only fall back to SimulationLock if
    // isolation failed or a foreign Harmony patch is attached.
    Type doBill = typeof(WorkGiver_DoBill);
    count += PatchDoBillSearchLockIfNeeded(
      harmony, doBill, "TryFindBestIngredientsHelper");
    count += PatchDoBillSearchLockIfNeeded(
      harmony, doBill, "TryFindBestBillIngredientsInSet_AllowMix");
    count += PatchDoBillSearchLockIfNeeded(
      harmony, doBill, "TryFindBestIngredientsInSet_NoMixHelper");

    // JobMaker / ToilMaker / UniqueIDsManager
    count += PatchGuardByName(
      harmony, typeof(JobMaker), nameof(JobMaker.MakeJob), Type.EmptyTypes,
      nameof(EnterJobPoolLock), nameof(ExitJobPoolLock));
    count += PatchGuardByName(
      harmony, typeof(JobMaker), nameof(JobMaker.ReturnToPool),
      new[] { typeof(Job) },
      nameof(PrefixJobMakerReturnToPool), nameof(ExitJobPoolLock));
    count += PatchGuardByName(
      harmony, typeof(ToilMaker), nameof(ToilMaker.MakeToil),
      new[] { typeof(string) },
      nameof(EnterJobPoolLock), nameof(ExitJobPoolLock));
    count += PatchGuardByName(
      harmony, typeof(ToilMaker), nameof(ToilMaker.ReturnToPool),
      new[] { typeof(Toil) },
      nameof(PrefixToilMakerReturnToPool), nameof(ExitJobPoolLock));
    count += PatchAllOverloads(
      harmony, typeof(UniqueIDsManager), "GetNextID",
      nameof(EnterJobPoolLock), nameof(ExitJobPoolLock));

    // JobDriver / JobUtility / ToilFailConditions: keep DriverTick,
    // DriverTickInterval, and TryActuallyStartNextToil lock-free across pawns
    // using per-tracker JobTickGate ownership while guarding against
    // concurrent teardown/job transitions on CurToil, startingJob, job.mote,
    // placedThings, cleared toils, or reused Toil objects.
    Type jobDriverType = typeof(JobDriver);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, jobDriverType, nameof(JobDriver.ClearToils), Type.EmptyTypes,
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixJobDriverClearToils),
      prefixPriority: Priority.First);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, jobDriverType, nameof(JobDriver.DriverTick), Type.EmptyTypes,
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixJobDriverSkipIfStale),
      transpiler: nameof(TranspileJobDriverDriverTick),
      finalizer: nameof(FinalizerJobDriverTick),
      prefixPriority: Priority.First,
      finalizerPriority: Priority.Last);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, jobDriverType, nameof(JobDriver.DriverTickInterval),
      new[] { typeof(int) },
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixJobDriverSkipIfStale),
      transpiler: nameof(TranspileJobDriverDriverTickInterval),
      finalizer: nameof(FinalizerJobDriverTick),
      prefixPriority: Priority.First,
      finalizerPriority: Priority.Last);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, jobDriverType, "TryActuallyStartNextToil",
      Type.EmptyTypes,
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixJobDriverTryActuallyStartNextToil),
      transpiler: nameof(TranspileJobDriverTryActuallyStartNextToil),
      prefixPriority: Priority.First);
    count += PatchToilFailConditionsPlacedThingsSafety(harmony);
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(JobUtility), nameof(JobUtility.TryStartErrorRecoverJob));

    // GenSpawn.Spawn / Wipe* (First/Last priority covers foreign
    // prefixes/postfixes such as Replace_Stuff.NewThing.TransferSettings,
    // UltimateGeneMachine.UGMSpawnGuard, and unguarded callers like
    // MoteMaker.MakeInteractionOverlay -> GenSpawn.Spawn).
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(GenSpawn), nameof(GenSpawn.Spawn));
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(GenSpawn), nameof(GenSpawn.WipeExistingThings));
    count += PatchAllWrappedSimulationLock(
      harmony,
      typeof(GenSpawn),
      nameof(GenSpawn.WipeAndRefundExistingThings));

    // Blueprint.TryReplaceWithSolidThing (multiple haulers/builders can
    // reach the same blueprint on the same tick; serialize replacement and
    // skip already-destroyed/despawned blueprints so workers never invoke
    // MakeSolidThing or GenSpawn.WipeExistingThings with map == null).
    count += PatchWrappedGuardByName(
      harmony,
      typeof(Blueprint),
      nameof(Blueprint.TryReplaceWithSolidThing),
      new[] {
        typeof(Pawn),
        typeof(Thing).MakeByRefType(),
        typeof(bool).MakeByRefType()
      },
      nameof(PrefixBlueprintTryReplaceWithSolidThing),
      nameof(ExitSimulationLock));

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
    // Corpse.Destroy clears innerContainer before calling base.Destroy, so
    // lock the override to prevent InnerPawn == null on spawned corpses.
    count += PatchWrappedSimulationLock(
      harmony, typeof(Corpse), nameof(Corpse.Destroy),
      new[] { typeof(DestroyMode) });
    // Concurrent PawnObserver scans may visit a Corpse from a ListerThings
    // snapshot or before base.Destroy removes it; guard observation lock-free
    // with a single InnerPawn capture.
    count += PatchCorpseObservedSafety(harmony);
    // Pawn overrides DeSpawn/Destroy/Kill and invokes
    // PawnComponentsUtility.RemoveComponentsOnDespawned/OnKilled outside
    // Thing's base methods; serialize them so PatherTick and other Level 1
    // callers never observe mid-teardown null components (e.g. pawn.stances).
    // Mark Pawn.DeSpawn/Destroy/Kill as teardown so CleanupCurrentJob and
    // EndCurrentJob never defer during component removal.
    Type pawnType = typeof(Pawn);
    count += PatchWrappedGuardByName(
      harmony, pawnType, nameof(Pawn.DeSpawn),
      new[] { typeof(DestroyMode) },
      nameof(EnterPawnTeardown), nameof(ExitPawnTeardown));
    count += PatchWrappedGuardByName(
      harmony, pawnType, nameof(Pawn.Destroy),
      new[] { typeof(DestroyMode) },
      nameof(EnterPawnTeardown), nameof(ExitPawnTeardown));
    count += PatchWrappedGuardByName(
      harmony, pawnType, nameof(Pawn.Kill),
      new[] { typeof(DamageInfo?), typeof(Hediff) },
      nameof(EnterPawnTeardown), nameof(ExitPawnTeardown));
    count += PatchWrappedSimulationLock(
      harmony, thingType, nameof(Thing.SplitOff),
      new[] { typeof(int) });
    count += PatchWrappedSimulationLock(
      harmony, thingType, nameof(Thing.TryAbsorbStack),
      new[] { typeof(Thing), typeof(bool) });

    // Serialize Verb casting, bursting ticks, and resets so concurrent
    // combat attacks cannot race on verb state, caster/target stances,
    // mindState, stunner, castCompleteCallback, MVCF verb comps, or
    // mid-burst death/despawn transitions.
    // CanHitTargetFrom stays lock-free on valid targets and uses a
    // single-read mapIndexOrState pre-check + teardown-only finalizer so
    // concurrent target/caster despawns cannot abort pawn ticks.
    EnsureThingMapIndexRef();
    Type verbType = typeof(Verb);
    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      verbType,
      nameof(Verb.CanHitTargetFrom),
      new[] { typeof(IntVec3), typeof(LocalTargetInfo) },
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixVerbCanHitTargetFrom),
      finalizer: nameof(FinalizerVerbCanHitTargetFrom),
      prefixPriority: Priority.Low,
      finalizerPriority: Priority.Last);
    count += PatchWrappedSimulationLock(
      harmony,
      verbType,
      nameof(Verb.TryStartCastOn),
      new[] {
        typeof(LocalTargetInfo),
        typeof(LocalTargetInfo),
        typeof(bool),
        typeof(bool),
        typeof(bool),
        typeof(bool)
      });
    count += PatchWrappedGuardByName(
      harmony,
      verbType,
      "TryCastNextBurstShot",
      Type.EmptyTypes,
      nameof(PrefixVerbTryCastNextBurstShot),
      nameof(ExitSimulationLock));
    count += PatchWrappedGuardByName(
      harmony,
      verbType,
      nameof(Verb.VerbTick),
      Type.EmptyTypes,
      nameof(PrefixVerbTick),
      nameof(ExitSimulationLock));
    count += PatchWrappedSimulationLock(
      harmony,
      verbType,
      nameof(Verb.Reset),
      Type.EmptyTypes);
    count += PatchVerbLaunchProjectileAvailableSafety(harmony);

    // Pawn_CarryTracker (serializes SplitOff -> ThingOwner.TryAdd so
    // concurrent stack mutations cannot cause TryAdd to return > 0 while
    // leaving CarriedThing null).
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(Pawn_CarryTracker),
      nameof(Pawn_CarryTracker.TryStartCarry),
      nameof(Pawn_CarryTracker.TryDropCarriedThing),
      nameof(Pawn_CarryTracker.DestroyCarriedThing));

    // Toils_Haul closures: serialize StartCarryThing check+pickup against
    // concurrent stack mutations, and cleanly cancel PlaceHauledThingInCell
    // if CarriedThing was dropped/destroyed before arrival.
    count += PatchToilsHaulSafety(harmony);

    // Serialize stripping and recipe ingredient calculation so concurrent
    // workers cannot interleave AnythingToStrip -> Strip, equipment/apparel/
    // inventory drops, or faction notifications on corpses/pawns.
    count += PatchWrappedSimulationLock(
      harmony,
      typeof(Pawn),
      nameof(Pawn.Strip),
      new[] { typeof(bool) });
    count += PatchWrappedSimulationLock(
      harmony,
      typeof(Toils_Recipe),
      "CalculateIngredients",
      new[] { typeof(Job), typeof(Pawn) });

    // ListerMergeables (Level 2f RW lock + cached snapshot).
    count += PatchListerMergeablesConcurrentSafety(harmony);

    // RealtimeMoteList (Level 2f pure-leaf lock).
    Type rml = typeof(RealtimeMoteList);
    count += PatchGuardByName(
      harmony, rml, nameof(RealtimeMoteList.MoteSpawned),
      new[] { typeof(Mote) },
      nameof(EnterRealtimeMoteLock), nameof(ExitRealtimeMoteLock));
    count += PatchGuardByName(
      harmony, rml, nameof(RealtimeMoteList.MoteDespawned),
      new[] { typeof(Mote) },
      nameof(EnterRealtimeMoteLock), nameof(ExitRealtimeMoteLock));
    count += PatchGuardByName(
      harmony, rml, nameof(RealtimeMoteList.Clear), Type.EmptyTypes,
      nameof(EnterRealtimeMoteLock), nameof(ExitRealtimeMoteLock));
    count += PatchGuardByName(
      harmony, rml, nameof(RealtimeMoteList.MoteListUpdate), Type.EmptyTypes,
      nameof(EnterRealtimeMoteLock), nameof(ExitRealtimeMoteLock));

    // ResourceCounter (Level 2f RW lock).
    count += PatchResourceCounterConcurrentSafety(harmony);

    // TradeSession stores active session state in static fields (trader,
    // playerNegotiator, deal, giftMode) and third-party patches such as
    // GTGTraderCore mutate non-thread-safe session caches and ThingDef flags.
    count += PatchWrappedSimulationLock(
      harmony,
      typeof(TradeSession),
      nameof(TradeSession.SetupWith),
      new[] { typeof(ITrader), typeof(Pawn), typeof(bool) });
    count += PatchWrappedSimulationLock(
      harmony,
      typeof(TradeSession),
      nameof(TradeSession.Close),
      Type.EmptyTypes);

    return count;
  }

  private static int PatchRoomSafety(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    bool roomFastPath = TryBindRoomFastPath();
    _roomExtraFastPathsBound = TryBindRoomExtraFastPaths();
    var simPrefix = new HarmonyMethod(patch, nameof(EnterRoomLock)) {
      priority = Priority.First
    };
    var simFinalizer = new HarmonyMethod(patch, nameof(ExitRoomLock)) {
      priority = Priority.Last
    };
    var writePrefix = new HarmonyMethod(
      patch, nameof(EnterSimAndRoomStatsWrite)) {
      priority = Priority.First
    };
    var writeFinalizer = new HarmonyMethod(
      patch, nameof(ExitRoomStatsWrite)) {
      priority = Priority.Last
    };
    var borderWritePrefix = new HarmonyMethod(
      patch, nameof(EnterSimAndRoomStatsWriteWithBorderInvalidate)) {
      priority = Priority.First
    };
    var borderWriteFinalizer = new HarmonyMethod(
      patch, nameof(ExitRoomStatsWriteWithBorderInvalidate)) {
      priority = Priority.Last
    };
    var rolePrefix = new HarmonyMethod(patch, nameof(PrefixRoomGetRole)) {
      priority = Priority.First
    };
    var statPrefix = new HarmonyMethod(patch, nameof(PrefixRoomGetStat)) {
      priority = Priority.First
    };
    var regionsPrefix = new HarmonyMethod(
      patch, nameof(PrefixRoomGetRegions)) {
      priority = Priority.First
    };
    var containedPrefix = new HarmonyMethod(
      patch, nameof(PrefixRoomGetContainedAndAdjacentThings)) {
      priority = Priority.First
    };
    var borderPrefix = new HarmonyMethod(
      patch, nameof(PrefixRoomGetBorderCellsCached)) {
      priority = Priority.First
    };
    var borderPostfix = new HarmonyMethod(
      patch, nameof(PostfixRoomGetBorderCellsCached));
    var borderExitFinalizer = new HarmonyMethod(
      patch, nameof(ExitRoomBorderCellsWrite)) {
      priority = Priority.Last
    };
    var vacuumPrefix = new HarmonyMethod(
      patch, nameof(PrefixRoomGetVacuum)) {
      priority = Priority.First
    };
    var openRoofPrefix = new HarmonyMethod(
      patch, nameof(PrefixRoomOpenRoofCountStopAt)) {
      priority = Priority.First
    };
    var exposedPrefix = new HarmonyMethod(
      patch, nameof(PrefixRoomExposedCountStopAt)) {
      priority = Priority.First
    };
    var thingPostfix = new HarmonyMethod(
      patch, nameof(SnapshotRoomThingListPostfix));
    var regionPostfix = new HarmonyMethod(
      patch, nameof(SnapshotRoomRegionListPostfix));

    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(typeof(Room))) {
      if (m.IsStatic || m.IsAbstract || m.IsGenericMethodDefinition ||
          !RoomGuardMethods.Contains(m.Name)) {
        continue;
      }

      if (roomFastPath &&
          m.Name == "get_Role" &&
          !HarmonyPatchHelper.HasForeignPatches(m)) {
        harmony.Patch(m, prefix: rolePrefix, finalizer: writeFinalizer);
        count++;
        continue;
      }

      if (roomFastPath &&
          m.Name == "GetStat" &&
          m.GetParameters().Length == 1 &&
          m.GetParameters()[0].ParameterType == typeof(RoomStatDef) &&
          !HarmonyPatchHelper.HasForeignPatches(m)) {
        harmony.Patch(m, prefix: statPrefix, finalizer: writeFinalizer);
        count++;
        continue;
      }

      if (_roomExtraFastPathsBound &&
          !HarmonyPatchHelper.HasForeignPatches(m)) {
        if (m.Name == "get_Regions") {
          harmony.Patch(m, prefix: regionsPrefix);
          count++;
          continue;
        }
        if (m.Name == "get_ContainedAndAdjacentThings") {
          harmony.Patch(m, prefix: containedPrefix);
          count++;
          continue;
        }
        if (m.Name == "get_BorderCellsCached") {
          harmony.Patch(
            m,
            prefix: borderPrefix,
            postfix: borderPostfix,
            finalizer: borderExitFinalizer);
          count++;
          continue;
        }
        if (m.Name == "get_Vacuum") {
          harmony.Patch(m, prefix: vacuumPrefix, finalizer: writeFinalizer);
          count++;
          continue;
        }
        if (m.Name == "OpenRoofCountStopAt") {
          harmony.Patch(m, prefix: openRoofPrefix, finalizer: writeFinalizer);
          count++;
          continue;
        }
        if (m.Name == "ExposedCountStopAt") {
          harmony.Patch(m, prefix: exposedPrefix, finalizer: writeFinalizer);
          count++;
          continue;
        }
      }

      if (RoomStatsWriteMethods.Contains(m.Name)) {
        bool invalidatesBorder =
          m.Name == "AddDistrict" ||
          m.Name == "RemoveDistrict" ||
          m.Name == "Notify_RoomShapeChanged";
        harmony.Patch(
          m,
          prefix: invalidatesBorder ? borderWritePrefix : writePrefix,
          finalizer: invalidatesBorder
            ? borderWriteFinalizer
            : writeFinalizer);
        count++;
        continue;
      }

      HarmonyMethod? postfix = m.ReturnType == typeof(List<Thing>)
        ? thingPostfix
        : m.ReturnType == typeof(List<Region>)
          ? regionPostfix
          : null;
      harmony.Patch(
        m, prefix: simPrefix, postfix: postfix, finalizer: simFinalizer);
      count++;
    }

    // Write-fence District.regions mutations so lock-free/read-locked
    // Room.get_Regions snapshots cannot observe concurrent Add/Remove.
    count += PatchMethodsWrappedGuard(
      harmony,
      typeof(District),
      nameof(EnterSimAndRoomStatsWrite),
      nameof(ExitRoomStatsWrite),
      nameof(District.AddRegion),
      nameof(District.RemoveRegion));

    return count;
  }

  private static int PatchToilsHaulSafety(Harmony harmony) {
    int count = 0;
    Type[] nested = typeof(Toils_Haul).GetNestedTypes(
      BindingFlags.NonPublic | BindingFlags.Public);
    var simPrefix = new HarmonyMethod(
      typeof(ParallelHazardGuards), nameof(EnterSimulationLock)) {
      priority = Priority.First
    };
    var placePrefix = new HarmonyMethod(
      typeof(ParallelHazardGuards), nameof(PrefixPlaceHauledThingInCell)) {
      priority = Priority.First
    };
    var simFinalizer = new HarmonyMethod(
      typeof(ParallelHazardGuards), nameof(ExitSimulationLock)) {
      priority = Priority.Last
    };

    for (int i = 0; i < nested.Length; i++) {
      Type closureType = nested[i];
      foreach (MethodInfo m in AccessTools.GetDeclaredMethods(closureType)) {
        if (m.IsStatic ||
            m.IsAbstract ||
            m.IsGenericMethodDefinition ||
            m.ReturnType != typeof(void) ||
            m.GetParameters().Length != 0) {
          continue;
        }

        if (m.Name.Contains("StartCarryThing", StringComparison.Ordinal)) {
          harmony.Patch(m, prefix: simPrefix, finalizer: simFinalizer);
          count++;
        } else if (m.Name.Contains(
            "PlaceHauledThingInCell", StringComparison.Ordinal)) {
          FieldInfo? toilField = AccessTools.Field(closureType, "toil");
          if (_getPlaceHauledToil == null &&
              toilField != null &&
              toilField.FieldType == typeof(Toil)) {
            _getPlaceHauledToil = CompileToilGetter(closureType, toilField);
            harmony.Patch(m, prefix: placePrefix, finalizer: simFinalizer);
          } else {
            harmony.Patch(m, prefix: simPrefix, finalizer: simFinalizer);
          }
          count++;
        }
      }
    }

    return count;
  }

  private static Func<object, Toil?> CompileToilGetter(
    Type closureType,
    FieldInfo toilField) {
    var dm = new DynamicMethod(
      "PE_GetPlaceHauledToil",
      typeof(Toil),
      new[] { typeof(object) },
      closureType,
      skipVisibility: true);
    ILGenerator il = dm.GetILGenerator();
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Castclass, closureType);
    il.Emit(OpCodes.Ldfld, toilField);
    il.Emit(OpCodes.Ret);
    return dm.CreateDelegate<Func<object, Toil?>>();
  }

  private static bool PrefixPlaceHauledThingInCell(
    object? __instance,
    out bool __state) {
    if (!ParallelTickContext.IsWorkerThread) {
      __state = false;
      return true;
    }

    SimulationLock.Enter();
    __state = true;
    if (__instance != null && _getPlaceHauledToil != null) {
      Pawn? actor = _getPlaceHauledToil(__instance)?.actor;
      if (actor != null && actor.carryTracker?.CarriedThing == null) {
        // Another worker may have dropped or destroyed CarriedThing after
        // the pawn's previous DriverTick; PatherArrived advances straight
        // through Instant toils without re-checking departing fail
        // conditions. End the job without holding SimulationLock for a
        // replacement search so the next tick uses optimistic parallel AI.
        if (actor.jobs?.curJob != null) {
          actor.jobs.EndCurrentJob(
            JobCondition.Incompletable,
            startNewJob: false,
            canReturnToPool: true);
        }
        return false;
      }
    }
    return true;
  }

  private static bool PrefixBlueprintTryReplaceWithSolidThing(
    Blueprint? __instance,
    ref Thing? createdThing,
    ref bool jobEnded,
    ref bool __result,
    out bool __state) {
    if (!ParallelTickContext.IsWorkerThread) {
      __state = false;
      return true;
    }

    // Lock-free fast exit when another worker already replaced or destroyed
    // this blueprint before we entered TryReplaceWithSolidThing.
    if (!CanReplaceBlueprint(__instance)) {
      createdThing = null;
      jobEnded = false;
      __result = false;
      __state = false;
      return false;
    }

    SimulationLock.Enter();
    __state = true;
    // Re-validate under SimulationLock to close the TOCTOU window between
    // MakeSolidThingFromBlueprintIfNecessary's Destroyed check and here.
    if (!CanReplaceBlueprint(__instance)) {
      createdThing = null;
      jobEnded = false;
      __result = false;
      return false;
    }
    return true;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static bool CanReplaceBlueprint(Blueprint? blueprint) =>
    blueprint != null &&
    !blueprint.Destroyed &&
    blueprint.Spawned &&
    blueprint.Map != null;

  private static void EnsureThingMapIndexRef() {
    if (_thingMapIndexRef != null) {
      return;
    }
    FieldInfo? mapIndexField = AccessTools.Field(
      typeof(Thing), "mapIndexOrState");
    if (mapIndexField != null && mapIndexField.FieldType == typeof(sbyte)) {
      _thingMapIndexRef =
        AccessTools.FieldRefAccess<Thing, sbyte>("mapIndexOrState");
    }
  }

  private static bool PrefixVerbCanHitTargetFrom(
    Verb? __instance,
    LocalTargetInfo targ,
    ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (!IsVerbCanHitTargetValid(__instance, targ)) {
      __result = false;
      return false;
    }
    return true;
  }

  private static Exception? FinalizerVerbCanHitTargetFrom(
    Verb? __instance,
    LocalTargetInfo targ,
    Exception? __exception,
    ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread || __exception == null) {
      return __exception;
    }
    if ((__exception is NullReferenceException or
         ArgumentOutOfRangeException) &&
        !IsVerbCanHitTargetValid(__instance, targ)) {
      __result = false;
      return null;
    }
    return __exception;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static bool IsVerbCanHitTargetValid(
    Verb? verb,
    LocalTargetInfo targ) {
    if (verb == null ||
        verb.verbProps == null ||
        verb.verbProps.targetParams == null) {
      return false;
    }
    Thing? caster = verb.caster;
    if (caster == null || caster.Destroyed) {
      return false;
    }
    sbyte casterMapIdx = _thingMapIndexRef != null
      ? _thingMapIndexRef(caster)
      : (sbyte)(caster.Spawned ? 0 : -1);
    if (casterMapIdx < 0) {
      return false;
    }
    if (caster is Pawn casterPawn) {
      Pawn_HealthTracker? casterHealth =
        Volatile.Read(ref casterPawn.health);
      if (casterHealth == null ||
          casterHealth.hediffSet == null ||
          casterHealth.Dead ||
          casterPawn.kindDef == null) {
        return false;
      }
    }
    if (targ.HasThing) {
      Thing? targetThing = targ.Thing;
      if (targetThing == null || targetThing.Destroyed) {
        return false;
      }
      sbyte targetMapIdx = _thingMapIndexRef != null
        ? _thingMapIndexRef(targetThing)
        : (sbyte)(targetThing.Spawned ? 0 : -1);
      if (targetMapIdx < 0 || targetMapIdx != casterMapIdx) {
        return false;
      }
      if (targetThing is Pawn targetPawn) {
        Pawn_HealthTracker? targetHealth =
          Volatile.Read(ref targetPawn.health);
        if (targetHealth == null ||
            targetHealth.hediffSet == null ||
            targetPawn.kindDef == null) {
          return false;
        }
      }
    }
    return true;
  }

  private static bool PrefixVerbTryCastNextBurstShot(
    Verb __instance,
    out bool __state) {
    if (!ParallelTickContext.IsWorkerThread) {
      __state = false;
      return true;
    }
    SimulationLock.Enter();
    __state = true;
    if (__instance == null) {
      return false;
    }
    if (!IsVerbBurstValid(__instance, requireMindState: true)) {
      __instance.Reset();
      return false;
    }
    return true;
  }

  private static bool PrefixVerbTick(
    Verb __instance,
    out bool __state) {
    if (!ParallelTickContext.IsWorkerThread ||
        __instance == null ||
        __instance.state != VerbState.Bursting) {
      __state = false;
      return true;
    }
    SimulationLock.Enter();
    __state = true;
    // Reset invalid casters so vanilla VerbTick skips the bursting branch
    // while still maintaining/cleaning up maintainedEffecters.
    if (!IsVerbBurstValid(__instance, requireMindState: false)) {
      __instance.Reset();
    }
    return true;
  }

  private static bool IsVerbBurstValid(Verb verb, bool requireMindState) {
    Thing? caster = verb.caster;
    if (caster == null ||
        caster.Destroyed ||
        !caster.Spawned ||
        verb.verbProps == null) {
      return false;
    }
    if (caster is Pawn pawn) {
      if (pawn.Dead || pawn.stances == null) {
        return false;
      }
      if (requireMindState && pawn.mindState == null) {
        return false;
      }
    }
    return true;
  }

  private static int PatchVerbLaunchProjectileAvailableSafety(
    Harmony harmony) {
    EnsureThingMapIndexRef();
    int count = 0;

    MethodInfo? getMeleeThreatStillThreat = AccessTools.PropertyGetter(
      typeof(Pawn_MindState), nameof(Pawn_MindState.MeleeThreatStillThreat));
    _meleeThreatHasForeignPatches = getMeleeThreatStillThreat != null &&
      HarmonyPatchHelper.HasForeignPatches(getMeleeThreatStillThreat);
    if (getMeleeThreatStillThreat != null && !_meleeThreatHasForeignPatches) {
      harmony.Patch(
        getMeleeThreatStillThreat,
        prefix: new HarmonyMethod(
          typeof(ParallelHazardGuards),
          nameof(PrefixMeleeThreatStillThreat)) {
          priority = Priority.First
        });
      count++;
    }

    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(Verb_LaunchProjectile),
      nameof(Verb_LaunchProjectile.Available),
      Type.EmptyTypes,
      typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileVerbLaunchProjectileAvailable));

    return count;
  }

  private static bool PrefixMeleeThreatStillThreat(
    Pawn_MindState? __instance,
    ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (__instance == null) {
      __result = false;
      return false;
    }
    Pawn? threat = Volatile.Read(ref __instance.meleeThreat);
    Pawn? pawn = __instance.pawn;
    if (threat == null || pawn == null) {
      __result = false;
      return false;
    }
    __result = IsMeleeThreatStillThreatSafe(
      __instance, pawn, threat, out _, out _);
    return false;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static bool IsMeleeThreatAdjacentSafe(Pawn? casterPawn) {
    if (casterPawn == null) {
      return false;
    }
    Pawn_MindState? mindState = Volatile.Read(ref casterPawn.mindState);
    if (mindState == null) {
      return false;
    }
    if (!ParallelTickContext.IsWorkerThread) {
      return mindState.MeleeThreatStillThreat &&
        mindState.meleeThreat.Position.AdjacentTo8WayOrInside(
          casterPawn.Position);
    }
    Pawn? threat = Volatile.Read(ref mindState.meleeThreat);
    if (threat == null) {
      return false;
    }
    if (_meleeThreatHasForeignPatches) {
      if (!mindState.MeleeThreatStillThreat) {
        return false;
      }
      Pawn? currentThreat = Volatile.Read(ref mindState.meleeThreat);
      if (currentThreat == null || currentThreat != threat) {
        return false;
      }
      return threat.Position.AdjacentTo8WayOrInside(casterPawn.Position);
    }
    if (!IsMeleeThreatStillThreatSafe(
          mindState,
          casterPawn,
          threat,
          out IntVec3 casterPos,
          out IntVec3 threatPos)) {
      return false;
    }
    return threatPos.AdjacentTo8WayOrInside(casterPos);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static bool IsMeleeThreatStillThreatSafe(
    Pawn_MindState mindState,
    Pawn pawn,
    Pawn threat,
    out IntVec3 pawnPos,
    out IntVec3 threatPos) {
    pawnPos = default;
    threatPos = default;
    if (threat.Destroyed || pawn.Destroyed) {
      return false;
    }
    TickManager? tm = Find.TickManager;
    if (tm == null ||
        tm.TicksGame > mindState.lastMeleeThreatHarmTick + 400) {
      return false;
    }
    Map? pawnMap = GetActorMapSafe(pawn);
    Map? threatMap = GetActorMapSafe(threat);
    if (pawnMap == null || threatMap == null || pawnMap != threatMap) {
      return false;
    }
    pawnPos = pawn.Position;
    threatPos = threat.Position;
    if ((float)(pawnPos - threatPos).LengthHorizontalSquared > 9f) {
      return false;
    }
    // Guard components read by Pawn.ThreatDisabled and Pawn.Awake against
    // concurrent Pawn.Kill / DeSpawn teardown without acquiring a lock.
    Pawn_HealthTracker? threatHealth = Volatile.Read(ref threat.health);
    if (threatHealth == null ||
        threatHealth.hediffSet == null ||
        threatHealth.Dead ||
        Volatile.Read(ref threat.mindState) == null ||
        Volatile.Read(ref threat.jobs) == null) {
      return false;
    }
    if (threat.ThreatDisabled(pawn) || !threat.Awake()) {
      return false;
    }
    return GenSight.LineOfSight(pawnPos, threatPos, pawnMap);
  }

  private static IEnumerable<CodeInstruction>
    TranspileVerbLaunchProjectileAvailable(
      IEnumerable<CodeInstruction> instructions) {
    List<CodeInstruction> codes = instructions.ToList();

    FieldInfo? mindStateField = AccessTools.Field(
      typeof(Pawn), nameof(Pawn.mindState));
    MethodInfo? getMeleeThreatStillThreat = AccessTools.PropertyGetter(
      typeof(Pawn_MindState), nameof(Pawn_MindState.MeleeThreatStillThreat));
    FieldInfo? meleeThreatField = AccessTools.Field(
      typeof(Pawn_MindState), nameof(Pawn_MindState.meleeThreat));
    MethodInfo? getPosition = AccessTools.PropertyGetter(
      typeof(Thing), nameof(Thing.Position));
    MethodInfo? adjacentMethod = AccessTools.Method(
      typeof(GenAdj),
      nameof(GenAdj.AdjacentTo8WayOrInside),
      new[] { typeof(IntVec3), typeof(IntVec3) });

    if (mindStateField == null ||
        getMeleeThreatStillThreat == null ||
        meleeThreatField == null ||
        getPosition == null ||
        adjacentMethod == null) {
      return codes;
    }

    MethodInfo isMeleeThreatAdjacentSafe = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(IsMeleeThreatAdjacentSafe));

    int matches = 0;
    var output = new List<CodeInstruction>(codes.Count);
    for (int i = 0; i < codes.Count; i++) {
      CodeInstruction cur = codes[i];
      if (i + 11 < codes.Count &&
          IsLdlocOpcode(cur.opcode) &&
          codes[i + 1].opcode == OpCodes.Ldfld &&
          Equals(codes[i + 1].operand, mindStateField) &&
          codes[i + 2].opcode == OpCodes.Callvirt &&
          Equals(codes[i + 2].operand, getMeleeThreatStillThreat) &&
          IsBrfalseOpcode(codes[i + 3].opcode) &&
          IsSameLdloc(cur, codes[i + 4]) &&
          codes[i + 5].opcode == OpCodes.Ldfld &&
          Equals(codes[i + 5].operand, mindStateField) &&
          codes[i + 6].opcode == OpCodes.Ldfld &&
          Equals(codes[i + 6].operand, meleeThreatField) &&
          codes[i + 7].opcode == OpCodes.Callvirt &&
          Equals(codes[i + 7].operand, getPosition) &&
          IsSameLdloc(cur, codes[i + 8]) &&
          codes[i + 9].opcode == OpCodes.Callvirt &&
          Equals(codes[i + 9].operand, getPosition) &&
          codes[i + 10].opcode == OpCodes.Call &&
          Equals(codes[i + 10].operand, adjacentMethod) &&
          IsBrfalseOpcode(codes[i + 11].opcode) &&
          Equals(codes[i + 3].operand, codes[i + 11].operand) &&
          HasNoLabelsOrBlocks(codes, i + 1, 10)) {
        var loadCaster = cur.operand != null
          ? new CodeInstruction(cur.opcode, cur.operand)
          : new CodeInstruction(cur.opcode);
        loadCaster.labels.AddRange(cur.labels);
        loadCaster.blocks.AddRange(cur.blocks);
        output.Add(loadCaster);
        output.Add(new CodeInstruction(
          OpCodes.Call, isMeleeThreatAdjacentSafe));
        matches++;
        i += 10;
        continue;
      }
      output.Add(cur);
    }

    if (matches != 1) {
      Log.Warning(
        "[PerformanceEnhancer] Skipped Verb_LaunchProjectile.Available " +
        $"transpiler due to unexpected IL pattern (matches={matches}).");
      return codes;
    }

    return output;
  }

  private static bool IsLdlocOpcode(OpCode op) =>
    op == OpCodes.Ldloc_0 ||
    op == OpCodes.Ldloc_1 ||
    op == OpCodes.Ldloc_2 ||
    op == OpCodes.Ldloc_3 ||
    op == OpCodes.Ldloc_S ||
    op == OpCodes.Ldloc;

  private static bool IsSameLdloc(CodeInstruction a, CodeInstruction b) =>
    a.opcode == b.opcode && Equals(a.operand, b.operand);

  private static bool IsBrfalseOpcode(OpCode op) =>
    op == OpCodes.Brfalse || op == OpCodes.Brfalse_S;

  private static int PatchCorpseObservedSafety(Harmony harmony) {
    EnsureThingMapIndexRef();
    FieldInfo? innerContainerField = AccessTools.Field(
      typeof(Corpse), "innerContainer");
    if (innerContainerField != null &&
        innerContainerField.FieldType == typeof(ThingOwner<Pawn>)) {
      _corpseInnerContainerRef =
        AccessTools.FieldRefAccess<Corpse, ThingOwner<Pawn>>(
          "innerContainer");
    }

    MethodInfo? method = AccessTools.Method(
      typeof(Corpse),
      nameof(Corpse.GiveObservedHistoryEvent),
      new[] { typeof(Pawn) });
    if (method == null) {
      return 0;
    }

    _corpseGiveObservedHasForeignPatches =
      HarmonyPatchHelper.HasForeignPatches(method);

    return HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(Corpse),
      nameof(Corpse.GiveObservedHistoryEvent),
      new[] { typeof(Pawn) },
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixCorpseGiveObservedHistoryEvent),
      finalizer: _corpseGiveObservedHasForeignPatches
        ? nameof(FinalizerCorpseGiveObservedHistoryEvent)
        : null,
      prefixPriority: Priority.First,
      finalizerPriority: Priority.Last);
  }

  private static bool PrefixCorpseGiveObservedHistoryEvent(
    Corpse? __instance,
    ref HistoryEventDef? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (__instance == null || __instance.Destroyed) {
      __result = null;
      return false;
    }
    Pawn? innerPawn = TryGetCorpseInnerPawnSafe(__instance);
    if (innerPawn == null) {
      __result = null;
      return false;
    }
    if (_corpseGiveObservedHasForeignPatches) {
      return true;
    }
    __result = EvaluateCorpseObservedHistoryEvent(__instance, innerPawn);
    return false;
  }

  private static Exception? FinalizerCorpseGiveObservedHistoryEvent(
    Corpse? __instance,
    Exception? __exception,
    ref HistoryEventDef? __result) {
    if (!ParallelTickContext.IsWorkerThread || __exception == null) {
      return __exception;
    }
    if ((__exception is NullReferenceException or
         ArgumentOutOfRangeException) &&
        (__instance == null ||
         __instance.Destroyed ||
         TryGetCorpseInnerPawnSafe(__instance) == null)) {
      __result = null;
      return null;
    }
    return __exception;
  }

  private static Pawn? TryGetCorpseInnerPawnSafe(Corpse corpse) {
    ThingOwner<Pawn>? container = _corpseInnerContainerRef != null
      ? _corpseInnerContainerRef(corpse)
      : null;
    if (container == null) {
      try {
        return corpse.InnerPawn;
      } catch (ArgumentOutOfRangeException) {
        return null;
      }
    }
    List<Pawn>? list = container.InnerListForReading;
    if (list == null || list.Count <= 0) {
      return null;
    }
    try {
      return list[0];
    } catch (ArgumentOutOfRangeException) {
      return null;
    }
  }

  private static HistoryEventDef? EvaluateCorpseObservedHistoryEvent(
    Corpse corpse,
    Pawn innerPawn) {
    if (innerPawn.def == null) {
      return null;
    }
    RaceProperties? raceProps = innerPawn.RaceProps;
    if (raceProps == null || !raceProps.Humanlike) {
      return null;
    }
    Pawn_HealthTracker? health = Volatile.Read(ref innerPawn.health);
    if (health == null) {
      return null;
    }
    if (health.killedByRitual &&
        Find.TickManager.TicksGame - corpse.timeOfDeath <
          CorpseRitualObservedGraceTicks) {
      return null;
    }
    if (corpse.Destroyed) {
      return null;
    }
    Map? map = GetThingMapSafe(corpse);
    bool stored;
    if (map != null) {
      IntVec3 pos = corpse.Position;
      HaulDestinationManager? hdm = map.haulDestinationManager;
      stored = hdm != null &&
        pos.InBounds(map) &&
        hdm.SlotGroupParentAt(pos) is Thing;
    } else {
      if (corpse.Destroyed) {
        return null;
      }
      stored = corpse.ParentHolder is IHaulDestination and Thing;
    }
    if (stored) {
      return null;
    }
    return corpse.IsNotFresh()
      ? HistoryEventDefOf.ObservedLayingRottingCorpse
      : HistoryEventDefOf.ObservedLayingCorpse;
  }

  private static bool PrefixJobDriverClearToils(JobDriver __instance) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (__instance != null) {
      // Defer ClearToils (toils.Clear() and Toil.ReturnToPool) until after
      // the parallel barrier so concurrent DriverTick / DriverTickInterval
      // calls still inspecting this driver cannot observe an emptied toils
      // list or cleared Toil fields.
      ParallelPawnTickModule.CommitQueue.Enqueue(__instance.ClearToils);
    }
    return false;
  }

  private static void EnterPawnTeardown(out bool __state) {
    if (!ParallelTickContext.IsWorkerThread) {
      __state = false;
      return;
    }
    SimulationLock.Enter();
    _pawnTeardownDepth++;
    __state = true;
  }

  private static void ExitPawnTeardown(bool __state) {
    if (!__state) {
      return;
    }
    if (_pawnTeardownDepth > 0) {
      _pawnTeardownDepth--;
    }
    SimulationLock.Exit();
  }

  private static void EnterJobTrackerMutation(
    Pawn_JobTracker? __instance,
    out JobMutationState __state) {
    if (!ParallelTickContext.IsWorkerThread) {
      __state = default;
      return;
    }
    SimulationLock.Enter();
    if (__instance == null) {
      __state = new JobMutationState(
        null, simLockAcquired: true, mutationAcquired: false);
      return;
    }
    JobTickGate gate = JobTickGates.GetOrCreateValue(__instance);
    gate.EnterMutation(Environment.CurrentManagedThreadId);
    __state = new JobMutationState(
      gate, simLockAcquired: true, mutationAcquired: true);
  }

  private static bool PrefixEndCurrentJob(
    Pawn_JobTracker? __instance,
    JobCondition __0,
    bool __1,
    bool __2,
    out JobMutationState __state) {
    if (!ParallelTickContext.IsWorkerThread) {
      __state = default;
      return true;
    }

    SimulationLock.Enter();
    if (__instance == null) {
      __state = new JobMutationState(
        null, simLockAcquired: true, mutationAcquired: false);
      return true;
    }

    JobTickGate gate = JobTickGates.GetOrCreateValue(__instance);
    int tid = Environment.CurrentManagedThreadId;

    // Never defer during Kill/DeSpawn/Destroy teardown so component removal
    // stays atomic with job cleanup.
    if (_pawnTeardownDepth == 0) {
      Job? expectedJob = __instance.curJob;
      if (expectedJob != null &&
          gate.TryDeferIfTickingOnOtherThread(
            tid,
            () => {
              Pawn? pawn = _jobPawnRef != null ? _jobPawnRef(__instance) : null;
              if (__instance.curJob == expectedJob &&
                  (pawn == null || !pawn.Destroyed)) {
                __instance.EndCurrentJob(__0, __1, __2);
              }
            },
            EnqueueJobGateFallback)) {
        __state = new JobMutationState(
          gate, simLockAcquired: true, mutationAcquired: false);
        return false;
      }
    }

    gate.EnterMutation(tid);
    __state = new JobMutationState(
      gate, simLockAcquired: true, mutationAcquired: true);
    return true;
  }

  private static void ExitJobTrackerMutation(JobMutationState __state) {
    if (!__state.SimLockAcquired) {
      return;
    }
    try {
      if (__state.MutationAcquired) {
        __state.Gate?.ExitMutation();
      }
    } finally {
      SimulationLock.Exit();
    }
  }

  private static bool PrefixJobDriverSkipIfStale(
    JobDriver? __instance,
    out JobDriverTickState __state) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      __state = default;
      return true;
    }
    if (GetMatchingActiveJob(__instance) == null) {
      __state = default;
      return false;
    }
    Pawn_JobTracker? jobs = __instance.pawn?.jobs;
    if (jobs == null) {
      __state = default;
      return true;
    }

    int tid = Environment.CurrentManagedThreadId;
    JobTickGate gate = JobTickGates.GetOrCreateValue(jobs);
    if (!gate.TryEnterTick(tid)) {
      __state = default;
      return false;
    }
    // Re-validate after acquiring tick ownership to close the entry TOCTOU.
    if (GetMatchingActiveJob(__instance) == null) {
      gate.ExitTick(tid, EnqueueJobGateFallback, LogDeferredJobGateError);
      __state = default;
      return false;
    }
    __state = new JobDriverTickState(gate, tid);
    return true;
  }

  private static void FinalizerJobDriverTick(JobDriverTickState __state) {
    __state.Gate?.ExitTick(
      __state.ThreadId, EnqueueJobGateFallback, LogDeferredJobGateError);
  }

  private static bool PrefixJobDriverTryActuallyStartNextToil(
    JobDriver? __instance) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    if (__instance.ended || __instance.pawn?.stances == null) {
      return false;
    }
    return GetMatchingActiveJob(__instance) != null;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static void CleanupToilSafe(Toil? toil, JobDriver driver) {
    toil?.Cleanup(driver.CurToilIndex, driver);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static bool TrySetTicksLeftFromToil(Toil? toil, JobDriver driver) {
    if (toil == null || driver.ended) {
      return false;
    }
    driver.ticksLeftThisToil = toil.defaultDuration;
    return true;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static bool IsPawnInBusyStance(Pawn? pawn) =>
    pawn?.stances?.curStance?.StanceBusy ?? false;

  private static IEnumerable<CodeInstruction>
    TranspileJobDriverTryActuallyStartNextToil(
      IEnumerable<CodeInstruction> instructions,
      ILGenerator il) {
    List<CodeInstruction> codes = instructions.ToList();
    if (codes.Count == 0 || codes[^1].opcode != OpCodes.Ret) {
      return codes;
    }

    MethodInfo? getCurToil = AccessTools.PropertyGetter(
      typeof(JobDriver), "CurToil");
    MethodInfo? toilCleanup = AccessTools.Method(
      typeof(Toil), nameof(Toil.Cleanup),
      new[] { typeof(int), typeof(JobDriver) });
    FieldInfo? curToilIndexField = AccessTools.Field(
      typeof(JobDriver), "curToilIndex");
    FieldInfo? defaultDurationField = AccessTools.Field(
      typeof(Toil), nameof(Toil.defaultDuration));
    FieldInfo? ticksLeftField = AccessTools.Field(
      typeof(JobDriver), nameof(JobDriver.ticksLeftThisToil));
    FieldInfo? preInitField = AccessTools.Field(
      typeof(Toil), nameof(Toil.preInitActions));
    FieldInfo? initActionField = AccessTools.Field(
      typeof(Toil), nameof(Toil.initAction));
    FieldInfo? defaultCompleteModeField = AccessTools.Field(
      typeof(Toil), nameof(Toil.defaultCompleteMode));
    FieldInfo? pawnField = AccessTools.Field(typeof(JobDriver), "pawn");
    FieldInfo? stancesField = AccessTools.Field(
      typeof(Pawn), nameof(Pawn.stances));
    FieldInfo? curStanceField = AccessTools.Field(
      typeof(Pawn_StanceTracker), nameof(Pawn_StanceTracker.curStance));
    MethodInfo? getStanceBusy = AccessTools.PropertyGetter(
      typeof(Stance), nameof(Stance.StanceBusy));
    MethodInfo? checkEndOrFail = AccessTools.Method(
      typeof(JobDriver), "CheckCurrentToilEndOrFail", Type.EmptyTypes);

    if (getCurToil == null ||
        toilCleanup == null ||
        curToilIndexField == null ||
        defaultDurationField == null ||
        ticksLeftField == null ||
        preInitField == null ||
        initActionField == null ||
        defaultCompleteModeField == null ||
        pawnField == null ||
        stancesField == null ||
        curStanceField == null ||
        getStanceBusy == null ||
        checkEndOrFail == null) {
      return codes;
    }

    MethodInfo cleanupToilSafe = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(CleanupToilSafe));
    MethodInfo trySetTicksLeft = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(TrySetTicksLeftFromToil));
    MethodInfo isBusyStance = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(IsPawnInBusyStance));

    Label retLabel = il.DefineLabel();
    bool seenCheckEndOrFail = false;
    bool capturedToilLocal = false;
    OpCode ldToilLocal = OpCodes.Ldloc_0;
    object? ldToilOperand = null;

    int cleanupGuards = 0;
    int busyStanceGuards = 0;
    int ticksLeftGuards = 0;
    int initialToilGuards = 0;
    int cachedToilLoads = 0;

    var output = new List<CodeInstruction>(codes.Count + 16);

    for (int i = 0; i < codes.Count; i++) {
      CodeInstruction cur = codes[i];

      if (cur.opcode == OpCodes.Call && Equals(cur.operand, checkEndOrFail)) {
        seenCheckEndOrFail = true;
        output.Add(cur);
        continue;
      }

      // Guard `CurToil.Cleanup(curToilIndex, this)` against concurrent null.
      if (!seenCheckEndOrFail &&
          i + 5 < codes.Count &&
          cur.opcode == OpCodes.Ldarg_0 &&
          codes[i + 1].opcode == OpCodes.Call &&
          Equals(codes[i + 1].operand, getCurToil) &&
          codes[i + 2].opcode == OpCodes.Ldarg_0 &&
          codes[i + 3].opcode == OpCodes.Ldfld &&
          Equals(codes[i + 3].operand, curToilIndexField) &&
          codes[i + 4].opcode == OpCodes.Ldarg_0 &&
          codes[i + 5].opcode == OpCodes.Callvirt &&
          Equals(codes[i + 5].operand, toilCleanup) &&
          HasNoLabelsOrBlocks(codes, i + 1, 5)) {
        var first = new CodeInstruction(OpCodes.Ldarg_0);
        first.labels.AddRange(cur.labels);
        first.blocks.AddRange(cur.blocks);
        output.Add(first);
        output.Add(new CodeInstruction(OpCodes.Call, getCurToil));
        output.Add(new CodeInstruction(OpCodes.Ldarg_0));
        output.Add(new CodeInstruction(OpCodes.Call, cleanupToilSafe));
        cleanupGuards++;
        i += 5;
        continue;
      }

      // Guard `pawn.stances.curStance.StanceBusy` against concurrent teardown.
      if (!seenCheckEndOrFail &&
          i + 4 < codes.Count &&
          cur.opcode == OpCodes.Ldarg_0 &&
          codes[i + 1].opcode == OpCodes.Ldfld &&
          Equals(codes[i + 1].operand, pawnField) &&
          codes[i + 2].opcode == OpCodes.Ldfld &&
          Equals(codes[i + 2].operand, stancesField) &&
          codes[i + 3].opcode == OpCodes.Ldfld &&
          Equals(codes[i + 3].operand, curStanceField) &&
          codes[i + 4].opcode == OpCodes.Callvirt &&
          Equals(codes[i + 4].operand, getStanceBusy) &&
          HasNoLabelsOrBlocks(codes, i + 1, 4)) {
        var first = new CodeInstruction(OpCodes.Ldarg_0);
        first.labels.AddRange(cur.labels);
        first.blocks.AddRange(cur.blocks);
        output.Add(first);
        output.Add(new CodeInstruction(OpCodes.Ldfld, pawnField));
        output.Add(new CodeInstruction(OpCodes.Call, isBusyStance));
        busyStanceGuards++;
        i += 4;
        continue;
      }

      // Guard `ticksLeftThisToil = CurToil.defaultDuration`.
      if (!seenCheckEndOrFail &&
          i + 4 < codes.Count &&
          cur.opcode == OpCodes.Ldarg_0 &&
          codes[i + 1].opcode == OpCodes.Ldarg_0 &&
          codes[i + 2].opcode == OpCodes.Call &&
          Equals(codes[i + 2].operand, getCurToil) &&
          codes[i + 3].opcode == OpCodes.Ldfld &&
          Equals(codes[i + 3].operand, defaultDurationField) &&
          codes[i + 4].opcode == OpCodes.Stfld &&
          Equals(codes[i + 4].operand, ticksLeftField) &&
          HasNoLabelsOrBlocks(codes, i + 1, 4)) {
        var first = new CodeInstruction(OpCodes.Ldarg_0);
        first.labels.AddRange(cur.labels);
        first.blocks.AddRange(cur.blocks);
        output.Add(first);
        output.Add(new CodeInstruction(OpCodes.Call, getCurToil));
        output.Add(new CodeInstruction(OpCodes.Ldarg_0));
        output.Add(new CodeInstruction(OpCodes.Call, trySetTicksLeft));
        output.Add(new CodeInstruction(OpCodes.Brfalse, retLabel));
        ticksLeftGuards++;
        i += 4;
        continue;
      }

      // Guard `Toil toil = CurToil;` right after CheckCurrentToilEndOrFail().
      if (seenCheckEndOrFail &&
          !capturedToilLocal &&
          i + 2 < codes.Count &&
          cur.opcode == OpCodes.Ldarg_0 &&
          codes[i + 1].opcode == OpCodes.Call &&
          Equals(codes[i + 1].operand, getCurToil) &&
          IsStlocOpcode(codes[i + 2].opcode) &&
          HasNoLabelsOrBlocks(codes, i + 1, 2)) {
        CodeInstruction st = codes[i + 2];
        if (!TryMapStlocToLdloc(st, out ldToilLocal, out ldToilOperand)) {
          return codes;
        }
        var first = new CodeInstruction(OpCodes.Ldarg_0);
        first.labels.AddRange(cur.labels);
        first.blocks.AddRange(cur.blocks);
        output.Add(first);
        output.Add(new CodeInstruction(OpCodes.Call, getCurToil));
        output.Add(new CodeInstruction(OpCodes.Dup));
        output.Add(st);
        output.Add(new CodeInstruction(OpCodes.Brfalse, retLabel));
        capturedToilLocal = true;
        initialToilGuards++;
        i += 2;
        continue;
      }

      // Reuse the snapshotted non-null `toil` local for preInitActions,
      // initAction, and defaultCompleteMode reads so concurrent job endings
      // cannot make CurToil turn null between checks and field loads.
      // Try/catch handler boundaries are preserved via labels/blocks.
      if (capturedToilLocal &&
          i + 2 < codes.Count &&
          cur.opcode == OpCodes.Ldarg_0 &&
          codes[i + 1].opcode == OpCodes.Call &&
          Equals(codes[i + 1].operand, getCurToil) &&
          codes[i + 2].opcode == OpCodes.Ldfld &&
          (Equals(codes[i + 2].operand, preInitField) ||
           Equals(codes[i + 2].operand, initActionField) ||
           Equals(codes[i + 2].operand, defaultCompleteModeField)) &&
          HasNoLabelsOrBlocks(codes, i + 1, 1)) {
        var loadLocal = ldToilOperand != null
          ? new CodeInstruction(ldToilLocal, ldToilOperand)
          : new CodeInstruction(ldToilLocal);
        loadLocal.labels.AddRange(cur.labels);
        loadLocal.blocks.AddRange(cur.blocks);
        output.Add(loadLocal);
        cachedToilLoads++;
        i += 1;
        continue;
      }

      output.Add(cur);
    }

    bool valid = cleanupGuards == 1 &&
      busyStanceGuards == 1 &&
      ticksLeftGuards == 1 &&
      initialToilGuards == 1 &&
      cachedToilLoads >= 6;
    if (!valid) {
      Log.Warning(
        "[PerformanceEnhancer] Skipped JobDriver.TryActuallyStartNextToil " +
        "transpiler due to unexpected IL pattern " +
        $"(cleanup={cleanupGuards}, busy={busyStanceGuards}, " +
        $"ticks={ticksLeftGuards}, init={initialToilGuards}, " +
        $"cached={cachedToilLoads}).");
      return codes;
    }

    output[^1].labels.Add(retLabel);
    return output;
  }

  private static bool TryMapStlocToLdloc(
    CodeInstruction stInstr,
    out OpCode ldOp,
    out object? operand) {
    if (stInstr.opcode == OpCodes.Stloc_0) {
      ldOp = OpCodes.Ldloc_0;
      operand = null;
      return true;
    }
    if (stInstr.opcode == OpCodes.Stloc_1) {
      ldOp = OpCodes.Ldloc_1;
      operand = null;
      return true;
    }
    if (stInstr.opcode == OpCodes.Stloc_2) {
      ldOp = OpCodes.Ldloc_2;
      operand = null;
      return true;
    }
    if (stInstr.opcode == OpCodes.Stloc_3) {
      ldOp = OpCodes.Ldloc_3;
      operand = null;
      return true;
    }
    if (stInstr.opcode == OpCodes.Stloc_S) {
      ldOp = OpCodes.Ldloc_S;
      operand = stInstr.operand;
      return true;
    }
    if (stInstr.opcode == OpCodes.Stloc) {
      ldOp = OpCodes.Ldloc;
      operand = stInstr.operand;
      return true;
    }
    ldOp = OpCodes.Nop;
    operand = null;
    return false;
  }

  private static int PatchToilFailConditionsPlacedThingsSafety(
    Harmony harmony) {
    EnsureThingMapIndexRef();
    Type[] nested = typeof(ToilFailConditions).GetNestedTypes(
      BindingFlags.NonPublic | BindingFlags.Public);
    for (int i = 0; i < nested.Length; i++) {
      Type closureType = nested[i];
      foreach (MethodInfo m in AccessTools.GetDeclaredMethods(closureType)) {
        if (m.IsStatic ||
            m.IsAbstract ||
            m.IsGenericMethodDefinition ||
            m.ReturnType != typeof(bool) ||
            m.GetParameters().Length != 0 ||
            !m.Name.Contains(
              "FailOnDespawnedNullOrForbiddenPlacedThings",
              StringComparison.Ordinal)) {
          continue;
        }
        FieldInfo? toilField = AccessTools.Field(closureType, "toil");
        FieldInfo? indexField = AccessTools.Field(
          closureType, "containerIndex");
        if (toilField == null ||
            toilField.FieldType != typeof(Toil) ||
            indexField == null ||
            indexField.FieldType != typeof(TargetIndex)) {
          continue;
        }
        _getPlacedThingsToil = CompileToilGetter(closureType, toilField);
        _getPlacedThingsContainerIndex =
          CreateTypedFieldGetter<TargetIndex>(closureType, indexField);
        harmony.Patch(
          m,
          prefix: new HarmonyMethod(
            typeof(ParallelHazardGuards),
            nameof(PrefixFailOnDespawnedNullOrForbiddenPlacedThings)) {
            priority = Priority.First
          });
        return 1;
      }
    }
    return 0;
  }

  private static bool PrefixFailOnDespawnedNullOrForbiddenPlacedThings(
    object? __instance,
    ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }

    Toil? toil = _getPlacedThingsToil!(__instance);
    Pawn? actor = toil?.actor;
    Job? curJob = actor?.jobs?.curJob;
    List<ThingCountClass>? placedThings = curJob?.placedThings;
    if (actor == null || curJob == null || placedThings == null) {
      __result = false;
      return false;
    }

    Map? actorMap = GetActorMapSafe(actor);
    if (actorMap == null) {
      __result = false;
      return false;
    }

    TargetIndex containerIndex = _getPlacedThingsContainerIndex!(__instance);
    Thing? containerThing = curJob.GetTarget(containerIndex).Thing;
    ThingOwner? innerOwner = containerThing != null
      ? ThingOwnerUtility.TryGetInnerInteractableThingOwner(containerThing)
      : null;
    bool ignoreForbidden = curJob.ignoreForbidden;

    int count = placedThings.Count;
    for (int i = 0; i < count; i++) {
      if (i >= placedThings.Count) {
        break;
      }
      ThingCountClass? tc = placedThings[i];
      Thing? thing = tc?.thing;
      if (thing == null ||
          (!thing.Spawned &&
           (innerOwner == null || !innerOwner.Contains(thing))) ||
          thing.MapHeld != actorMap ||
          (!ignoreForbidden && thing.IsForbidden(actor))) {
        __result = true;
        return false;
      }
    }

    __result = false;
    return false;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static Map? GetActorMapSafe(Pawn actor) =>
    GetThingMapSafe(actor);

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static Map? GetThingMapSafe(Thing thing) {
    if (_thingMapIndexRef == null) {
      return thing.Map;
    }
    sbyte mapIdx = _thingMapIndexRef(thing);
    if (mapIdx < 0) {
      return null;
    }
    List<Map>? maps = Find.Maps;
    return maps != null && mapIdx < maps.Count ? maps[mapIdx] : null;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static Job? GetMatchingActiveJob(JobDriver driver) {
    if (driver.ended) {
      return null;
    }
    Job? job = driver.job;
    Pawn? pawn = driver.pawn;
    if (job == null || pawn == null) {
      return null;
    }
    Job? curJob = pawn.CurJob;
    return curJob == job ? curJob : null;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static void MaintainJobMoteSafe(JobDriver driver) {
    Job? job = driver.job;
    job?.mote?.Maintain();
  }

  private static IEnumerable<CodeInstruction> TranspileJobDriverDriverTick(
    IEnumerable<CodeInstruction> instructions,
    ILGenerator il) {
    return TranspileJobDriverTickCommon(
      instructions, il, isInterval: false);
  }

  private static IEnumerable<CodeInstruction>
    TranspileJobDriverDriverTickInterval(
      IEnumerable<CodeInstruction> instructions,
      ILGenerator il) {
    return TranspileJobDriverTickCommon(
      instructions, il, isInterval: true);
  }

  private static IEnumerable<CodeInstruction> TranspileJobDriverTickCommon(
    IEnumerable<CodeInstruction> instructions,
    ILGenerator il,
    bool isInterval) {
    List<CodeInstruction> codes = instructions.ToList();
    if (codes.Count == 0 || codes[^1].opcode != OpCodes.Ret) {
      return codes;
    }

    MethodInfo? getCurToil = AccessTools.PropertyGetter(
      typeof(JobDriver), "CurToil");
    MethodInfo? checkEndOrFail = AccessTools.Method(
      typeof(JobDriver), "CheckCurrentToilEndOrFail", Type.EmptyTypes);
    MethodInfo? getCurJob = AccessTools.PropertyGetter(
      typeof(Pawn), nameof(Pawn.CurJob));
    FieldInfo? pawnField = AccessTools.Field(typeof(JobDriver), "pawn");
    FieldInfo? jobField = AccessTools.Field(typeof(JobDriver), "job");
    FieldInfo? endedField = AccessTools.Field(typeof(JobDriver), "ended");
    FieldInfo? moteField = AccessTools.Field(typeof(Job), nameof(Job.mote));
    FieldInfo? defaultCompleteModeField = AccessTools.Field(
      typeof(Toil), nameof(Toil.defaultCompleteMode));
    FieldInfo? preTickField = AccessTools.Field(
      typeof(Toil),
      isInterval
        ? nameof(Toil.preTickIntervalActions)
        : nameof(Toil.preTickActions));
    FieldInfo? tickActionField = AccessTools.Field(
      typeof(Toil),
      isInterval
        ? nameof(Toil.tickIntervalAction)
        : nameof(Toil.tickAction));
    MethodInfo? moteMaintain = AccessTools.Method(
      typeof(Mote), nameof(Mote.Maintain), Type.EmptyTypes);

    if (getCurToil == null ||
        getCurJob == null ||
        pawnField == null ||
        jobField == null ||
        endedField == null ||
        preTickField == null ||
        tickActionField == null ||
        (!isInterval &&
         (checkEndOrFail == null ||
          defaultCompleteModeField == null ||
          moteField == null ||
          moteMaintain == null))) {
      return codes;
    }

    MethodInfo getMatchingActiveJob = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(GetMatchingActiveJob));
    MethodInfo maintainJobMoteSafe = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(MaintainJobMoteSafe));

    LocalBuilder curToilLocal = il.DeclareLocal(typeof(Toil));
    LocalBuilder jobLocal = il.DeclareLocal(typeof(Job));
    Label retLabel = il.DefineLabel();

    bool seenCheckEndOrFail = isInterval;
    bool pendingTickActionSnapshot = false;
    int snapshotCount = 0;
    int cachedLoadCount = 0;
    int jobCheckCount = 0;
    int moteCheckCount = 0;
    var output = new List<CodeInstruction>(codes.Count + 32);

    // Track original indices that receive continuation labels after a
    // startingJob stfld so jumps land cleanly without extra nop instructions.
    Label? pendingContinueLabel = null;

    for (int i = 0; i < codes.Count; i++) {
      CodeInstruction cur = codes[i];
      if (pendingContinueLabel.HasValue) {
        cur.labels.Add(pendingContinueLabel.Value);
        pendingContinueLabel = null;
      }

      if (!isInterval &&
          cur.opcode == OpCodes.Call &&
          Equals(cur.operand, checkEndOrFail)) {
        seenCheckEndOrFail = true;
        output.Add(cur);
        continue;
      }

      // Guard `startingJob = pawn.CurJob; startingJobId = startingJob.loadID;`
      // against mid-tick job end/replacement by another worker thread.
      if (i + 3 < codes.Count &&
          cur.opcode == OpCodes.Ldarg_0 &&
          codes[i + 1].opcode == OpCodes.Ldfld &&
          Equals(codes[i + 1].operand, pawnField) &&
          codes[i + 2].opcode == OpCodes.Callvirt &&
          Equals(codes[i + 2].operand, getCurJob) &&
          codes[i + 3].opcode == OpCodes.Stfld &&
          codes[i + 3].operand is FieldInfo stField &&
          stField.Name == "startingJob" &&
          HasNoLabelsOrBlocks(codes, i + 1, 3)) {
        var firstLdArg = new CodeInstruction(OpCodes.Ldarg_0);
        firstLdArg.labels.AddRange(cur.labels);
        firstLdArg.blocks.AddRange(cur.blocks);
        var callMatch = new CodeInstruction(
          OpCodes.Call, getMatchingActiveJob);
        var dupInstr = new CodeInstruction(OpCodes.Dup);
        var storeJob = new CodeInstruction(OpCodes.Stloc, jobLocal);
        var stfldInstr = codes[i + 3];
        var loadJob = new CodeInstruction(OpCodes.Ldloc, jobLocal);
        Label contLabel = il.DefineLabel();
        var brTrue = new CodeInstruction(OpCodes.Brtrue, contLabel);
        var leaveRet = new CodeInstruction(OpCodes.Leave, retLabel);

        output.Add(firstLdArg);
        output.Add(callMatch);
        output.Add(dupInstr);
        output.Add(storeJob);
        output.Add(stfldInstr);
        output.Add(loadJob);
        output.Add(brTrue);
        output.Add(leaveRet);
        pendingContinueLabel = contLabel;
        jobCheckCount++;
        i += 3;
        continue;
      }

      // Replace `if (job.mote != null) job.mote.Maintain();` with null-safe
      // helper to prevent races on job clearing at the end of DriverTick.
      if (!isInterval &&
          i + 7 < codes.Count &&
          cur.opcode == OpCodes.Ldarg_0 &&
          codes[i + 1].opcode == OpCodes.Ldfld &&
          Equals(codes[i + 1].operand, jobField) &&
          codes[i + 2].opcode == OpCodes.Ldfld &&
          Equals(codes[i + 2].operand, moteField) &&
          (codes[i + 3].opcode == OpCodes.Brfalse ||
           codes[i + 3].opcode == OpCodes.Brfalse_S) &&
          codes[i + 4].opcode == OpCodes.Ldarg_0 &&
          codes[i + 5].opcode == OpCodes.Ldfld &&
          Equals(codes[i + 5].operand, jobField) &&
          codes[i + 6].opcode == OpCodes.Ldfld &&
          Equals(codes[i + 6].operand, moteField) &&
          codes[i + 7].opcode == OpCodes.Callvirt &&
          Equals(codes[i + 7].operand, moteMaintain) &&
          HasNoLabelsOrBlocks(codes, i + 1, 7)) {
        var firstLdArg = new CodeInstruction(OpCodes.Ldarg_0);
        firstLdArg.labels.AddRange(cur.labels);
        firstLdArg.blocks.AddRange(cur.blocks);
        output.Add(firstLdArg);
        output.Add(new CodeInstruction(OpCodes.Call, maintainJobMoteSafe));
        moteCheckCount++;
        i += 7;
        continue;
      }

      // Replace CurToil reads after CheckCurrentToilEndOrFail with a single
      // snapshot per phase (leaving `CurToil != curToil` toil-change checks
      // intact so preTickActions transitions continue to behave identically).
      if (seenCheckEndOrFail &&
          i + 2 < codes.Count &&
          cur.opcode == OpCodes.Ldarg_0 &&
          codes[i + 1].opcode == OpCodes.Call &&
          Equals(codes[i + 1].operand, getCurToil) &&
          HasNoLabelsOrBlocks(codes, i + 1, 1)) {
        CodeInstruction next = codes[i + 2];
        bool isModeRead = !isInterval &&
          next.opcode == OpCodes.Ldfld &&
          Equals(next.operand, defaultCompleteModeField);
        bool isPreTickRead = next.opcode == OpCodes.Ldfld &&
          Equals(next.operand, preTickField);
        bool isPreTickStore = IsStlocOpcode(next.opcode);
        bool isTickActionRead = next.opcode == OpCodes.Ldfld &&
          Equals(next.operand, tickActionField);

        if (isModeRead ||
            isPreTickRead ||
            isPreTickStore ||
            isTickActionRead) {
          bool needSnapshot =
            snapshotCount == 0 ||
            (isTickActionRead && !pendingTickActionSnapshot);
          if (isTickActionRead) {
            pendingTickActionSnapshot = true;
          }

          if (needSnapshot) {
            EmitActiveCurToilSnapshot(
              output,
              cur,
              endedField,
              getCurToil,
              curToilLocal,
              retLabel,
              il);
            snapshotCount++;
          } else {
            var loadCached = new CodeInstruction(OpCodes.Ldloc, curToilLocal);
            loadCached.labels.AddRange(cur.labels);
            loadCached.blocks.AddRange(cur.blocks);
            output.Add(loadCached);
            cachedLoadCount++;
          }
          i += 1;
          continue;
        }
      }

      output.Add(cur);
    }

    bool valid = isInterval
      ? snapshotCount == 2 && cachedLoadCount >= 1 && jobCheckCount == 1
      : snapshotCount == 2 &&
        cachedLoadCount >= 6 &&
        jobCheckCount == 1 &&
        moteCheckCount == 1;
    if (!valid || pendingContinueLabel.HasValue) {
      Log.Warning(
        "[PerformanceEnhancer] Skipped JobDriver." +
        (isInterval ? nameof(JobDriver.DriverTickInterval)
                    : nameof(JobDriver.DriverTick)) +
        " transpiler due to unexpected IL pattern " +
        $"(snapshots={snapshotCount}, cached={cachedLoadCount}, " +
        $"jobs={jobCheckCount}, motes={moteCheckCount}).");
      return codes;
    }

    output[^1].labels.Add(retLabel);
    return output;
  }

  private static void EmitActiveCurToilSnapshot(
    List<CodeInstruction> output,
    CodeInstruction firstInstr,
    FieldInfo endedField,
    MethodInfo getCurToil,
    LocalBuilder curToilLocal,
    Label retLabel,
    ILGenerator il) {
    Label nullBranch = il.DefineLabel();
    Label readyBranch = il.DefineLabel();

    var loadThis = new CodeInstruction(OpCodes.Ldarg_0);
    loadThis.labels.AddRange(firstInstr.labels);
    loadThis.blocks.AddRange(firstInstr.blocks);
    output.Add(loadThis);
    output.Add(new CodeInstruction(OpCodes.Ldfld, endedField));
    output.Add(new CodeInstruction(OpCodes.Brtrue, nullBranch));
    output.Add(new CodeInstruction(OpCodes.Ldarg_0));
    output.Add(new CodeInstruction(OpCodes.Call, getCurToil));
    output.Add(new CodeInstruction(OpCodes.Dup));
    output.Add(new CodeInstruction(OpCodes.Stloc, curToilLocal));
    output.Add(new CodeInstruction(OpCodes.Brfalse, nullBranch));
    output.Add(new CodeInstruction(OpCodes.Br, readyBranch));
    var nullLeave = new CodeInstruction(OpCodes.Leave, retLabel);
    nullLeave.labels.Add(nullBranch);
    output.Add(nullLeave);
    var loadCached = new CodeInstruction(OpCodes.Ldloc, curToilLocal);
    loadCached.labels.Add(readyBranch);
    output.Add(loadCached);
  }

  private static bool HasNoLabelsOrBlocks(
    List<CodeInstruction> codes,
    int startIndex,
    int count) {
    for (int i = 0; i < count; i++) {
      CodeInstruction c = codes[startIndex + i];
      if (c.labels.Count > 0 || c.blocks.Count > 0) {
        return false;
      }
    }
    return true;
  }

  private static bool IsStlocOpcode(OpCode op) =>
    op == OpCodes.Stloc_0 ||
    op == OpCodes.Stloc_1 ||
    op == OpCodes.Stloc_2 ||
    op == OpCodes.Stloc_3 ||
    op == OpCodes.Stloc_S ||
    op == OpCodes.Stloc;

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
