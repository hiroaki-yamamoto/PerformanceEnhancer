using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Installs Harmony guards that isolate non-thread-safe RimWorld globals,
/// hazard sites, and main-thread-only APIs while
/// <see cref="ParallelTickContext.IsWorkerThread"/> is active. When executing
/// on the main thread outside parallel worker execution, every guard exits
/// on a single branch with zero locking or queuing overhead.
/// </summary>
internal static partial class ParallelHazardGuards {
  // Strict three-level lock DAG to maximize multi-core read/tick concurrency
  // while mathematically preventing AB-BA deadlocks:
  //
  //   Level 1: SimulationLock (reentrant; unifies cyclic simulation mutators
  //      and scratch-list subsystems such as Job commits, GenSpawn, Thing
  //      lifecycle, WealthWatcher, DesignationManager,
  //      RegionAndRoomUpdater rebuilds, MemoryThoughtHandler.TryGainMemory,
  //      and scratch-list MapPawns/Room accessors).
  //      Read-only job/graph searches (JobGiver, GenClosest, Reachability,
  //      RegionTraverser, Region.DangerFor) execute optimistically outside
  //      SimulationLock using thread-local BFS buffers and leaf locks.
  //
  //   Level 2: Subsystem-independent and reader-writer locks:
  //      - Per-instance PatherLocks (fast-path PatherTick without Level 1;
  //        mutators acquire Level 1 -> Level 2; fast path only calls into
  //        Level 3 ThingGridLock reads).
  //      - Per-PathFinder DataLock (RW; concurrent A* PathFinderJob.Execute
  //        holds Level 2 read only without Level 1; mapData gather and grid
  //        rebuilds acquire Level 1 -> Level 2 write).
  //      - Per-Pawn_WorkSettings DualListSnapshotCache gate (lock-free read
  //        fast paths for GetPriority and WorkGiversInOrder* snapshots;
  //        mutators acquire Level 1 -> per-instance BeginWrite/EndWrite).
  //      - MapPawnsSpawnedLock (RW): writers (including shamblers) acquire
  //        Level 1 -> Level 2e write; direct spawned backing-list and faction
  //        list reads return cached immutable ListSnapshotCache<Pawn> copies
  //        under Level 2e read; derived spawned MapPawns queries and spawned-
  //        only PawnsFinder queries release Level 2e read before filtering
  //        lock-free. Unspawned / world-level queries remain on Level 1.
  //      - ReservationLock (RW), CapacityCacheLock (RW), RoomStatsLock (RW),
  //        ListerMergeablesLock (RW), ResourceCounterLock (RW),
  //        ListerBuildingsLock (RW), per-mechanitor MechanitorSyncState:
  //        writers acquire Level 1 -> Level 2 write; pure/fast-path readers
  //        acquire Level 2 read only (ReservationLock readers may call
  //        Level 3 PhysicalReservationLock reads). Unspawned / world-level
  //        queries remain on Level 1.
  //      - Pure-leaf Level 2 locks: TaleManagerLock (RW), HiddenItemsLock
  //        (RW), EntityCodexLock (RW; sibling of HiddenItemsLock, never
  //        nested with it), RealtimeMoteLock.
  //
  //   Level 3: Pure leaf locks (never acquire Level 1, Level 2, or another
  //      Level 3 lock; writers that may trigger Level 1 callbacks acquire
  //      Level 1 before Level 3 write):
  //      - ThingGridLock (RW), ListerThingsLock (RW),
  //        PhysicalReservationLock (RW), AttackReservationLock (RW),
  //        AttackTargetsLock (RW; readers use lock-free snapshot hit path),
  //        DesignationLock (RW; AllDesignationsAt reads ThingGrid first),
  //        PawnDestReservationLock (RW; non-mutating TryGetValue readers),
  //        EnrouteLock (RW),
  //        JobPoolLock, PawnPathPoolLock, PathFinder QueueLock/PoolLock/
  //        DeltaLock, RegionTopologyLock (RW), ReachabilityCacheLock (RW),
  //        TickListLock, MapDrawerLock, BattleLogLock, LoopGuardReportedLock,
  //        HaulSourcesLock (RW), BillStackLock (RW),
  //        MessagesRepeatAvoiderLock, TileTempCacheLock,
  //        OmniDomeLock (RW; wait-free TryGetNetworkAt fast path),
  //        OmniInterceptorLock (RW; concurrent reads via read lock),
  //        RulePackCacheLock (cold-path lazy RulePackDef/RulePack init),
  //        per-handler SituationalThoughtCoordinator gate, per-handler
  //        MemoryThoughtHandler MemLock.
  private static readonly Lock SimulationLock = new();

  // Level 2 subsystem RW / leaf locks
  private static readonly ReaderWriterLockSlim ReservationLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim CapacityCacheLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim RoomStatsLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim MapPawnsSpawnedLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim ListerMergeablesLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim ResourceCounterLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim TaleManagerLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim HiddenItemsLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly Lock RealtimeMoteLock = new();

  // Level 3 pure leaf RW / mutex locks
  private static readonly ReaderWriterLockSlim ThingGridLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim ListerThingsLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim PhysicalReservationLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim AttackReservationLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim OmniDomeLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim OmniInterceptorLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly Lock JobPoolLock = new();
  private static readonly Lock TickListLock = new();
  private static readonly Lock MapDrawerLock = new();
  private static readonly Lock BattleLogLock = new();
  private static readonly Lock LoopGuardReportedLock = new();
  private static readonly Lock MessagesRepeatAvoiderLock = new();
  private static readonly Lock TileTempCacheLock = new();

  private static bool _defAssetsPreloaded;

  /// <summary>
  /// Applies all thread-safety guards required for parallel pawn ticking.
  /// </summary>
  /// <param name="harmony">Harmony host instance.</param>
  /// <returns>Total number of patched target methods.</returns>
  public static int ApplyAll(Harmony harmony) {
    int count = 0;
    count += PatchRandTls(harmony);
    count += PatchDeferredMainThreadApis(harmony);
    count += PatchAbilityWarmupSymbol(harmony);
    count += PatchInteractionAndMoteSafety(harmony);
    count += PatchSustainerMaintainNullSafety(harmony);
    count += PatchFleckManagerSafety(harmony);
    count += PatchBattleLogSafety(harmony);
    count += PatchTickListRegistration(harmony);
    // Isolate scratch buffers before hazard-site lock selection so
    // ReservationManager.CanReserve observes _reservationTmpReserversIsolated
    // and WorkGiver_DoBill lock selection observes _doBillScratchIsolated.
    count += PatchAllScratchBuffers(harmony);
    count += PatchGrammarResolverSafety(harmony);
    count += PatchWorkGiverDoBillSafety(harmony);
    count += PatchHazardSites(harmony);
    count += PatchMapAndPathSafety(harmony);
    count += PatchJobSearchOptimisticSafety(harmony);
    count += PatchJobAndResourceSafety(harmony);
    count += PatchSimplePoolSafety(harmony);
    count += PatchThoughtConcurrentSafety(harmony);
    count += PatchMechanitorAndRelationsSafety(harmony);
    count += PatchSectionBSafety(harmony);
    count += PatchForeignModSafety(harmony);
    return count;
  }

  /// <summary>
  /// Clears transient tracking caches on world/map reset.
  /// </summary>
  public static void OnWorldOrMapReset() {
    PendingAbilitySymbols.Clear();
    PendingInteractionSymbols.Clear();
    ClearConcurrentSnapshotCaches();
    ClearSearchAndCombatCaches();
    ClearMapPawnsCaches();
    ClearWorkSettingsCaches();
    ClearDoBillCaches();
    ClearPathFindingCaches();
    ClearJobSearchCaches();
    ClearThoughtCaches();
    ClearMechanitorAndBuildingCaches();
    ClearJobTickGates();
  }

  /// <summary>
  /// Clears thread-local scratch buffers owned by the calling worker thread
  /// so finished pawn ticks never retain stale references or stale state.
  /// </summary>
  public static void ClearWorkerBuffers() {
    ClearWorkerScratchBuffers();
    ClearWorkerGrammarResolver();
    ClearWorkerSearchAndCombatBuffers();
    ClearWorkerWorkSettingsBuffers();
    ClearWorkerDoBillBuffers();
    ClearWorkerPeekCells();
    ClearWorkerJobSearchBuffers();
    ClearWorkerThoughtBuffers();
    ClearWorkerMechanitorBuffers();
    ClearWorkerForeignBuffers();
  }

  /// <summary>
  /// Preloads lazy <see cref="AbilityDef.WarmupMoteSocialSymbol"/>,
  /// <see cref="InteractionDef"/> symbol textures, and
  /// <see cref="RecordDef.Worker"/> instances on the main thread before
  /// worker threads execute pawn ticks.
  /// </summary>
  public static void PreloadMainThreadDefAssets() {
    if (Volatile.Read(ref _defAssetsPreloaded) || !UnityData.IsInMainThread) {
      return;
    }
    Volatile.Write(ref _defAssetsPreloaded, true);

    if (_warmupMoteSymbolCachedRef != null) {
      List<AbilityDef> abilityDefs =
        DefDatabase<AbilityDef>.AllDefsListForReading;
      for (int i = 0; i < abilityDefs.Count; i++) {
        AbilityDef def = abilityDefs[i];
        if (def == null ||
            def.warmupMoteSocialSymbol.NullOrEmpty() ||
            _warmupMoteSymbolCachedRef(def) != null) {
          continue;
        }
        Texture2D? tex = ContentFinder<Texture2D>.Get(
          def.warmupMoteSocialSymbol, reportFailure: false);
        if (tex != null) {
          _warmupMoteSymbolCachedRef(def) = tex;
        }
      }
    }

    if (_interactionSymbolRef != null && _interactionSymbolTexRef != null) {
      List<InteractionDef> intDefs =
        DefDatabase<InteractionDef>.AllDefsListForReading;
      for (int i = 0; i < intDefs.Count; i++) {
        InteractionDef def = intDefs[i];
        if (def == null || _interactionSymbolTexRef(def) != null) {
          continue;
        }
        string path = _interactionSymbolRef(def);
        if (path.NullOrEmpty()) {
          continue;
        }
        Texture2D? tex = ContentFinder<Texture2D>.Get(
          path, reportFailure: false);
        if (tex != null) {
          _interactionSymbolTexRef(def) = tex;
        }
      }
    }

    // RecordDef.Worker lazily allocates workerInt before assigning .def, so
    // concurrent first reads can return a half-initialized RecordWorker.
    List<RecordDef> recordDefs =
      DefDatabase<RecordDef>.AllDefsListForReading;
    for (int i = 0; i < recordDefs.Count; i++) {
      RecordDef def = recordDefs[i];
      if (def != null) {
        _ = def.Worker;
      }
    }

    PreloadWorkGiverWorkers();
    PreloadThoughtDefs();
  }

  // ---- Shared Harmony guard patching shortcuts ----

  private static int PatchGuardByName(
    Harmony harmony,
    Type target,
    string name,
    Type[]? args,
    string prefix,
    string finalizer) {
    return HarmonyPatchHelper.PatchOptional(
      harmony, target, name, args, typeof(ParallelHazardGuards),
      prefix: prefix, finalizer: finalizer);
  }

  private static int PatchWrappedGuardByName(
    Harmony harmony,
    Type target,
    string name,
    Type[]? args,
    string prefix,
    string finalizer,
    string? postfix = null) {
    return HarmonyPatchHelper.PatchOptional(
      harmony, target, name, args, typeof(ParallelHazardGuards),
      prefix: prefix, postfix: postfix, finalizer: finalizer,
      prefixPriority: Priority.First, finalizerPriority: Priority.Last);
  }

  private static int PatchAllOverloads(
    Harmony harmony,
    Type target,
    string name,
    string prefix,
    string finalizer) {
    return HarmonyPatchHelper.PatchAllOverloads(
      harmony, target, name, typeof(ParallelHazardGuards),
      prefix: prefix, finalizer: finalizer);
  }

  private static int PatchAllWrappedGuard(
    Harmony harmony,
    Type target,
    string name,
    string prefix,
    string finalizer) {
    return HarmonyPatchHelper.PatchAllOverloads(
      harmony, target, name, typeof(ParallelHazardGuards),
      prefix: prefix, finalizer: finalizer,
      prefixPriority: Priority.First, finalizerPriority: Priority.Last);
  }

  private static int PatchMethodsWrappedGuard(
    Harmony harmony,
    Type target,
    string prefix,
    string finalizer,
    params ReadOnlySpan<string> methodNames) {
    int count = 0;
    for (int i = 0; i < methodNames.Length; i++) {
      count += PatchAllWrappedGuard(
        harmony, target, methodNames[i], prefix, finalizer);
    }
    return count;
  }

  private static int PatchSimulationLock(
    Harmony harmony,
    Type target,
    string name,
    Type[]? args) {
    return PatchGuardByName(
      harmony,
      target,
      name,
      args,
      nameof(EnterSimulationLock),
      nameof(ExitSimulationLock));
  }

  private static int PatchSimulationLockOverloads(
    Harmony harmony,
    Type target,
    string name) {
    return PatchAllOverloads(
      harmony,
      target,
      name,
      nameof(EnterSimulationLock),
      nameof(ExitSimulationLock));
  }

  private static int PatchWrappedSimulationLock(
    Harmony harmony,
    Type target,
    string name,
    Type[] args) =>
    PatchWrappedGuardByName(
      harmony,
      target,
      name,
      args,
      nameof(EnterSimulationLock),
      nameof(ExitSimulationLock));

  private static int PatchWrappedSimulationLockWithPostfix(
    Harmony harmony,
    Type target,
    string name,
    Type[] args,
    string postfix) =>
    PatchWrappedGuardByName(
      harmony,
      target,
      name,
      args,
      nameof(EnterSimulationLock),
      nameof(ExitSimulationLock),
      postfix: postfix);

  private static int PatchAllWrappedSimulationLock(
    Harmony harmony,
    Type target,
    string name) =>
    PatchAllWrappedGuard(
      harmony,
      target,
      name,
      nameof(EnterSimulationLock),
      nameof(ExitSimulationLock));

  private static int PatchMethodsWrappedSimulationLock(
    Harmony harmony,
    Type target,
    params ReadOnlySpan<string> methodNames) =>
    PatchMethodsWrappedGuard(
      harmony,
      target,
      nameof(EnterSimulationLock),
      nameof(ExitSimulationLock),
      methodNames);

  // ---- Shared lock-order acquisition primitives ----

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static void EnterLock(Lock gate, out bool acquired) {
    if (!ParallelTickContext.IsWorkerThread) {
      acquired = false;
      return;
    }
    gate.Enter();
    acquired = true;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static void ExitLock(Lock gate, bool acquired) {
    if (acquired) {
      gate.Exit();
    }
  }

  private static void EnterLevel1AndWrite(
    ReaderWriterLockSlim rw,
    out bool acquired) {
    if (!ParallelTickContext.IsWorkerThread) {
      acquired = false;
      return;
    }
    SimulationLock.Enter();
    try {
      rw.EnterWriteLock();
    } catch {
      SimulationLock.Exit();
      throw;
    }
    acquired = true;
  }

  private static void ExitLevel1AndWrite(
    ReaderWriterLockSlim rw,
    bool acquired) {
    if (!acquired) {
      return;
    }
    try {
      rw.ExitWriteLock();
    } finally {
      SimulationLock.Exit();
    }
  }

  private static void EnterRead(ReaderWriterLockSlim rw, out bool acquired) {
    if (!ParallelTickContext.IsWorkerThread) {
      acquired = false;
      return;
    }
    rw.EnterReadLock();
    acquired = true;
  }

  private static void ExitRead(ReaderWriterLockSlim rw, bool acquired) {
    if (acquired) {
      rw.ExitReadLock();
    }
  }

  private static void EnterWrite(ReaderWriterLockSlim rw, out bool acquired) {
    if (!ParallelTickContext.IsWorkerThread) {
      acquired = false;
      return;
    }
    rw.EnterWriteLock();
    acquired = true;
  }

  private static void ExitWrite(ReaderWriterLockSlim rw, bool acquired) {
    if (acquired) {
      rw.ExitWriteLock();
    }
  }

  // ---- Exception-safe lock/unlock handler pairs ----

  private static void EnterSimulationLock(out bool __state) =>
    EnterLock(SimulationLock, out __state);

  private static void ExitSimulationLock(bool __state) =>
    ExitLock(SimulationLock, __state);

  private static void EnterJobPoolLock(out bool __state) =>
    EnterLock(JobPoolLock, out __state);

  private static void ExitJobPoolLock(bool __state) =>
    ExitLock(JobPoolLock, __state);

  private static bool PrefixJobMakerReturnToPool(Job? job, out bool __state) {
    if (!ParallelTickContext.IsWorkerThread) {
      __state = false;
      return true;
    }
    __state = false;
    if (job != null) {
      // Defer Job.Clear() and pool return until after the parallel barrier
      // so no concurrent JobDriver.DriverTick can observe a cleared Job_-1.
      ParallelPawnTickModule.CommitQueue.Enqueue(
        () => JobMaker.ReturnToPool(job));
    }
    return false;
  }

  private static bool PrefixToilMakerReturnToPool(
    Toil? toil,
    out bool __state) {
    if (!ParallelTickContext.IsWorkerThread) {
      __state = false;
      return true;
    }
    __state = false;
    if (toil != null) {
      // Defer Toil.Clear() and pool return until after the parallel barrier
      // so no concurrent JobDriver tick can observe a cleared or reused Toil.
      ParallelPawnTickModule.CommitQueue.Enqueue(() => {
        if (!toil.inPool) {
          ToilMaker.ReturnToPool(toil);
        }
      });
    }
    return false;
  }

  private static void EnterTickListLock(out bool __state) =>
    EnterLock(TickListLock, out __state);

  private static void ExitTickListLock(bool __state) =>
    ExitLock(TickListLock, __state);

  private static void EnterMapDrawerLock(out bool __state) =>
    EnterLock(MapDrawerLock, out __state);

  private static void ExitMapDrawerLock(bool __state) =>
    ExitLock(MapDrawerLock, __state);

  private static void EnterBattleLogLock(out bool __state) =>
    EnterLock(BattleLogLock, out __state);

  private static void ExitBattleLogLock(bool __state) =>
    ExitLock(BattleLogLock, __state);

  private static void EnterRealtimeMoteLock(out bool __state) =>
    EnterLock(RealtimeMoteLock, out __state);

  private static void ExitRealtimeMoteLock(bool __state) =>
    ExitLock(RealtimeMoteLock, __state);
}
