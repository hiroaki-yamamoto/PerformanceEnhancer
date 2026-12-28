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
/// Thread-local read-only search phases for <see cref="RegionTraverser"/>,
/// <see cref="Reachability"/>, <see cref="Region.DangerFor"/>, and
/// <see cref="GenClosest"/>, plus optimistic search-then-commit guards for
/// <see cref="Pawn_JobTracker"/> job selection.
/// </summary>
internal static partial class ParallelHazardGuards {
  private delegate ThinkResult DetermineNextJobDelegate(
    Pawn_JobTracker tracker,
    out ThinkTreeDef? thinkTree,
    bool ignoreQueue);

  // Level 3 pure leaf RW locks (never acquire Level 1, Level 2, or another
  // Level 3 lock; never held across user/mod callbacks).
  private static readonly ReaderWriterLockSlim RegionTopologyLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim ReachabilityCacheLock =
    new(LockRecursionPolicy.SupportsRecursion);

  // Lock-free telemetry for optimistic job search / commit execution.
  public static readonly OptimisticSearchCoordinator JobSearchStats = new();

  // Startup-bound FieldRefs and delegates (zero hot-path reflection).
  private static AccessTools.FieldRef<Reachability, Map>? _reachMapRef;
  private static AccessTools.FieldRef<Reachability, ReachabilityCache>?
    _reachCacheRef;
  private static AccessTools.FieldRef<Pawn_JobTracker, Pawn>? _jobPawnRef;
  private static AccessTools.FieldRef<Pawn_JobTracker, bool>?
    _jobDeterminingRef;

  private static DetermineNextJobDelegate? _determineNextJob;
  private static Action<Pawn_JobTracker, ThinkResult>? _checkLeaveLord;
  private static Func<Pawn_JobTracker, ThinkResult, bool>? _shouldStartJob;

  private static bool _regionTlsEnabled;
  private static bool _reachabilityTlsEnabled;
  private static bool _optimisticJobSearchEnabled;

  // Per-worker TLS per-tick Region.DangerFor caches (cleared after each
  // pawn tick so finished workers never retain stale Pawn/Region refs).
  [ThreadStatic]
  private static int _workerDangerTick;
  [ThreadStatic]
  private static Dictionary<Pawn, FloatRange>? _workerSafeTempCache;
  [ThreadStatic]
  private static Dictionary<(Region, Pawn), Danger>? _workerRegionDangerCache;

  private static void ClearJobSearchCaches() {
    JobSearchStats.ResetStats();
    ThreadLocalBfsState<Region>.ClearThreadPool();
  }

  private static void ClearWorkerJobSearchBuffers() {
    _workerDangerTick = -1;
    Dictionary<Pawn, FloatRange>? safeTemps = _workerSafeTempCache;
    if (safeTemps != null && safeTemps.Count > 0) {
      safeTemps.Clear();
    }
    Dictionary<(Region, Pawn), Danger>? dangers = _workerRegionDangerCache;
    if (dangers != null && dangers.Count > 0) {
      dangers.Clear();
    }
    // Note: ThreadLocalBfsState frames are cleared on Return(), so keeping
    // the empty frames pooled avoids per-pawn-tick allocations while
    // retaining zero stale Region references.
  }

  private static int PatchJobSearchOptimisticSafety(Harmony harmony) {
    int count = 0;
    count += PatchRegionTopologyAndDangerSafety(harmony);
    count += PatchRegionTraverserTls(harmony);
    count += PatchReachabilityTls(harmony);
    count += PatchStaticAiFindersSafety(harmony);
    count += PatchOptimisticJobTracker(harmony);
    return count;
  }

  // ---- Static-state AI finders / JobGivers / WorkGivers ----

  private static int PatchStaticAiFindersSafety(Harmony harmony) {
    int count = 0;

    // CastPositionFinder stores 16 mutable static search fields (req, verb,
    // bestSpot, etc.) and mutates Region.mark via MarkRegionsBFS. Use
    // First/Last wrapping so foreign prefixes (e.g. VEF) remain intact.
    count += PatchWrappedSimulationLock(
      harmony,
      typeof(CastPositionFinder),
      nameof(CastPositionFinder.TryFindCastPosition),
      new[] { typeof(CastPositionRequest), typeof(IntVec3).MakeByRefType() });

    // WorkGiver_ConstructDeliverResources mutates static resourcesAvailable,
    // missingResources, noReachableResourceCache, and its tick stamp.
    count += PatchAllWrappedSimulationLock(
      harmony,
      typeof(WorkGiver_ConstructDeliverResources),
      "ResourceDeliverJobFor");

    // JobGiver_SeekSafeTemperature mutates static tmpWorkingCellList.
    count += PatchAllWrappedSimulationLock(
      harmony,
      typeof(JobGiver_SeekSafeTemperature),
      nameof(JobGiver_SeekSafeTemperature.TryGetAllowedCellInRegion));

    // JobGiver_OptimizeApparel mutates static wornApparelScores,
    // tmpApparelList, tmpQueueDye, tmpQueueApparel, and tmpApparelToRecolor.
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(JobGiver_OptimizeApparel), "TryGiveJob");
    count += PatchAllWrappedSimulationLock(
      harmony,
      typeof(JobGiver_OptimizeApparel),
      nameof(JobGiver_OptimizeApparel.TryCreateRecolorJob));

    // LoadTransportersJobUtility and EnterPortalUtility both mutate static
    // neededThings / tmpAlreadyLoading collections (and First/Last wrapping
    // also covers BulkLoadForTransporters' HasJobOnTransporter prefix).
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(LoadTransportersJobUtility),
      nameof(LoadTransportersJobUtility.HasJobOnTransporter),
      nameof(LoadTransportersJobUtility.FindThingToLoad));
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(EnterPortalUtility),
      nameof(EnterPortalUtility.HasJobOnPortal),
      nameof(EnterPortalUtility.FindThingToLoad));

    // Additional JobGivers / WorkGivers with mutable static scratch
    // collections identified in RimWorld 1.7 Assembly-CSharp.dll.
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(JobGiver_AICastAnimalWarcall), "TryGiveJob");
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(JobGiver_AIJumpEscapeEnemies), "TryGiveJob");
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(JobGiver_AIResurrectTarget), "TryGiveJob");
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(JobGiver_AITrashBuildingsDistant), "TryGiveJob");
    count += PatchAllWrappedSimulationLock(
      harmony,
      typeof(JobGiver_ConfigurableHostilityResponse),
      "TryGetAttackNearbyEnemyJob");
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(JobGiver_EnterTransporter), "TryGiveJob");
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(JobGiver_FindOxygen), "TryGiveJob");
    Type? fireSpree = AccessTools.TypeByName(
      "RimWorld.JobGiver_FireStartingSpree");
    if (fireSpree != null) {
      count += PatchAllWrappedSimulationLock(harmony, fireSpree, "TryGiveJob");
    }
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(JobGiver_FleeAllPawns), "TryGiveJob");
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(JobGiver_Learn), "TryGiveJob");
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(JobGiver_LoadTransporters), "TryGiveJob");
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(JobGiver_NociosphereSkip), "TryGiveJob");
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(JobGiver_SatifyChemicalDependency), "TryGiveJob");
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(JobGiver_SatisfyChemicalNeed), "TryGiveJob");
    count += PatchAllWrappedSimulationLock(
      harmony,
      typeof(JobGiver_WanderInRoofedCellsInPen),
      "GetWanderRoot");
    count += PatchAllWrappedSimulationLock(
      harmony,
      typeof(WorkGiver_FeedBabyManually),
      "AutoBreastfeederAvailable");
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(WorkGiver_PaintBuilding),
      nameof(WorkGiver_PaintBuilding.HasJobOnThing),
      nameof(WorkGiver_PaintBuilding.JobOnThing));
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(WorkGiver_PaintFloor),
      nameof(WorkGiver_PaintFloor.HasJobOnCell),
      nameof(WorkGiver_PaintFloor.JobOnCell));

    // RCellFinder, FleeUtility, CellFinder, and SpectatorCellFinder share
    // mutable static scratch collections (regions, tmpThings, workingCells,
    // etc.). Guard all methods that touch them so concurrent wander/flee/
    // cell searches never corrupt lists or pass null Things into GetRoom.
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(RCellFinder),
      nameof(RCellFinder.FindBestAngleAvoidingSpots),
      nameof(RCellFinder.RandomWanderDestFor),
      nameof(RCellFinder.TryFindAllowedUnroofedSpotOutsideColony),
      nameof(RCellFinder.TryFindEdgeCellFromPositionAvoidingColony),
      nameof(RCellFinder.TryFindEdgeCellWithPathToPositionAvoidingColony),
      nameof(RCellFinder.TryFindGatheringSpot),
      nameof(RCellFinder.TryFindRandomSpotNearAvoidingHostilePawns));
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(FleeUtility), nameof(FleeUtility.FleeJob));
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(CellFinder),
      nameof(CellFinder.FindNoWipeSpawnLocNear),
      nameof(CellFinder.RandomRegionNear),
      nameof(CellFinder.TryFindRandomAdjacentCell),
      nameof(CellFinder.TryFindRandomCell),
      nameof(CellFinder.TryFindRandomCellInRegion),
      nameof(CellFinder.TryFindRandomCellInsideWith),
      nameof(CellFinder.TryFindRandomCellNear),
      nameof(CellFinder.TryFindRandomEdgeCellWith),
      nameof(CellFinder.TryFindRandomReachableCellNearPosition),
      nameof(CellFinder.TryFindRandomReachableNearbyCell));
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(SpectatorCellFinder), "FindSingleBestSide");

    // WorkGiver_DoBill.JobOnThing invokes StartOrResumeBillJob which mutates
    // static missingIngredients / tmpMissingUniqueIngredients outside
    // TryFindBestIngredientsHelper. Wrapping JobOnThing also keeps each
    // bill check atomic without nested lock churn.
    count += PatchAllWrappedSimulationLock(
      harmony,
      typeof(WorkGiver_DoBill),
      nameof(WorkGiver_DoBill.JobOnThing));

    // RecipeWorkerCounter.CountProducts / GetCarriedCount inspect carried
    // items (and OuterrealmStorage prefixes CountProducts). Serialize
    // CountProducts with First/Last and harden GetCarriedCount against
    // null/empty MinifiedThing inner containers during concurrent ticks.
    count += PatchAllWrappedSimulationLock(
      harmony,
      typeof(RecipeWorkerCounter),
      nameof(RecipeWorkerCounter.CountProducts));
    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(RecipeWorkerCounter),
      "GetCarriedCount",
      new[] { typeof(Bill_Production), typeof(ThingDef) },
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixRecipeWorkerGetCarriedCount),
      prefixPriority: Priority.First);

    // Under optimistic parallel JobGiver_Work scanning, another pawn can
    // legitimately reserve a target between HasJobOnX and JobOnX. Silence
    // the false-positive desync Log.ErrorOnce only on worker threads and
    // count it as an optimistic conflict instead.
    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(JobGiver_Work),
      nameof(JobGiver_Work.TryIssueJobPackage),
      new[] { typeof(Pawn), typeof(JobIssueParams) },
      typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileJobGiverWorkDesyncLog));

    return count;
  }

  private static IEnumerable<CodeInstruction> TranspileJobGiverWorkDesyncLog(
    IEnumerable<CodeInstruction> instructions) {
    MethodInfo? errorOnce = AccessTools.Method(
      typeof(Log),
      nameof(Log.ErrorOnce),
      new[] { typeof(string), typeof(int) });
    MethodInfo replacement = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards),
      nameof(LogWorkGiverDesyncOrCountConflict));

    foreach (CodeInstruction instr in instructions) {
      if (errorOnce != null &&
          instr.opcode == OpCodes.Call &&
          Equals(instr.operand, errorOnce)) {
        yield return new CodeInstruction(OpCodes.Call, replacement) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
  }

  private static void LogWorkGiverDesyncOrCountConflict(
    string text,
    int key) {
    if (ParallelTickContext.IsWorkerThread && key == 6112651) {
      JobSearchStats.RecordConflict();
      return;
    }
    Log.ErrorOnce(text, key);
  }

  private static bool PrefixRecipeWorkerGetCarriedCount(
    RecipeWorkerCounter __instance,
    Bill_Production? bill,
    ThingDef? prodDef,
    ref int __result) {
    if (!ParallelTickContext.IsWorkerThread ||
        __instance == null ||
        bill?.Map?.mapPawns == null ||
        prodDef == null) {
      return true;
    }

    int total = 0;
    List<Pawn>? pawns = bill.Map.mapPawns.SpawnedPawnsInFaction(
      Faction.OfPlayer);
    if (pawns != null) {
      for (int i = 0; i < pawns.Count; i++) {
        Pawn? p = pawns[i];
        Thing? carried = p?.carryTracker?.CarriedThing;
        if (carried == null || carried.Destroyed) {
          continue;
        }
        int stackCount = carried.stackCount;
        Thing? inner = carried.GetInnerIfMinified();
        if (inner == null) {
          continue;
        }
        if (__instance.CountValidThing(inner, bill, prodDef)) {
          total += stackCount;
        }
      }
    }

    __result = total;
    return false;
  }

  // ---- Region topology leaf lock & TLS Region.DangerFor ----

  private static int PatchRegionTopologyAndDangerSafety(Harmony harmony) {
    int count = 0;

    // RegionAndRoomUpdater rebuilds dirty regions/rooms under Level 1.
    count += PatchWrappedSimulationLock(
      harmony,
      typeof(RegionAndRoomUpdater),
      nameof(RegionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms),
      Type.EmptyTypes);

    // RegionLink mutations take Level 3 pure-leaf write lock.
    Type rl = typeof(RegionLink);
    count += PatchWrappedGuardByName(
      harmony, rl, nameof(RegionLink.Register), new[] { typeof(Region) },
      nameof(EnterRegionTopologyWrite), nameof(ExitRegionTopologyWrite));
    count += PatchWrappedGuardByName(
      harmony, rl, nameof(RegionLink.Deregister), new[] { typeof(Region) },
      nameof(EnterRegionTopologyWrite), nameof(ExitRegionTopologyWrite));

    // Guard newReg.links.Add(regionLink) in RegionMaker with the same leaf
    // write lock so workers copying region.links never race with resizing.
    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(RegionMaker),
      "SweepInTwoDirectionsAndTryToCreateLink",
      new[] { typeof(Rot4), typeof(IntVec3) },
      typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileRegionLinksAdd));

    // Region.DangerFor: pure TLS per-tick memoization when unpatched by mods.
    MethodInfo? dangerFor = AccessTools.Method(
      typeof(Region), nameof(Region.DangerFor), new[] { typeof(Pawn) });
    if (dangerFor != null &&
        !HarmonyPatchHelper.HasForeignPatches(dangerFor)) {
      count += HarmonyPatchHelper.PatchOptional(
        harmony,
        typeof(Region),
        nameof(Region.DangerFor),
        new[] { typeof(Pawn) },
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixRegionDangerFor),
        prefixPriority: Priority.First);
    } else {
      count += PatchWrappedSimulationLock(
        harmony,
        typeof(Region),
        nameof(Region.DangerFor),
        new[] { typeof(Pawn) });
    }

    return count;
  }

  private static IEnumerable<CodeInstruction> TranspileRegionLinksAdd(
    IEnumerable<CodeInstruction> instructions) {
    MethodInfo? listAdd = AccessTools.Method(
      typeof(List<RegionLink>), nameof(List<RegionLink>.Add),
      new[] { typeof(RegionLink) });
    MethodInfo lockedAdd = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(AddRegionLinkLocked));

    foreach (CodeInstruction instr in instructions) {
      if (listAdd != null &&
          (instr.opcode == OpCodes.Callvirt || instr.opcode == OpCodes.Call) &&
          Equals(instr.operand, listAdd)) {
        yield return new CodeInstruction(OpCodes.Call, lockedAdd) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
  }

  private static void AddRegionLinkLocked(
    List<RegionLink> links,
    RegionLink link) {
    if (!ParallelTickContext.IsWorkerThread) {
      links.Add(link);
      return;
    }
    RegionTopologyLock.EnterWriteLock();
    try {
      links.Add(link);
    } finally {
      RegionTopologyLock.ExitWriteLock();
    }
  }

  private static void EnterRegionTopologyWrite(out bool __state) =>
    EnterWrite(RegionTopologyLock, out __state);

  private static void ExitRegionTopologyWrite(bool __state) =>
    ExitWrite(RegionTopologyLock, __state);

  private static void CopyRegionNeighbors(
    Region region,
    List<Region> outNeighbors) {
    RegionTopologyLock.EnterReadLock();
    try {
      if (!region.valid) {
        return;
      }
      List<RegionLink> links = region.links;
      int linkCount = links.Count;
      for (int i = 0; i < linkCount; i++) {
        RegionLink link = links[i];
        if (link == null) {
          continue;
        }
        Region[] pair = link.regions;
        Region? r0 = pair[0];
        if (r0 != null && r0 != region) {
          outNeighbors.Add(r0);
        }
        Region? r1 = pair[1];
        if (r1 != null && r1 != region) {
          outNeighbors.Add(r1);
        }
      }
    } finally {
      RegionTopologyLock.ExitReadLock();
    }
  }

  private static bool PrefixRegionDangerFor(
    Region __instance,
    Pawn p,
    ref Danger __result) {
    if (!ParallelTickContext.IsWorkerThread ||
        __instance == null ||
        p == null) {
      return true;
    }

    Room? room = __instance.Room;
    if (room == null) {
      return true;
    }

    int tick = GenTicks.TicksGame;
    bool playing = Current.ProgramState == ProgramState.Playing;
    Dictionary<Pawn, FloatRange>? safeTemps = null;
    Dictionary<(Region, Pawn), Danger>? dangers = null;

    if (playing) {
      if (_workerDangerTick != tick) {
        _workerDangerTick = tick;
        _workerSafeTempCache?.Clear();
        _workerRegionDangerCache?.Clear();
      }
      dangers = _workerRegionDangerCache
        ??= new Dictionary<(Region, Pawn), Danger>(32);
      if (dangers.TryGetValue((__instance, p), out Danger cachedDanger)) {
        __result = cachedDanger;
        return false;
      }
      safeTemps = _workerSafeTempCache ??= new Dictionary<Pawn, FloatRange>(4);
    }

    float temperature = room.Temperature;
    FloatRange safeRange;
    if (safeTemps != null && safeTemps.TryGetValue(p, out safeRange)) {
      // Cache hit in worker TLS.
    } else {
      safeRange = p.SafeTemperatureRange();
      if (safeTemps != null) {
        safeTemps[p] = safeRange;
      }
    }

    Danger danger = safeRange.Includes(temperature)
      ? Danger.None
      : safeRange.ExpandedBy(80f).Includes(temperature)
        ? Danger.Some
        : Danger.Deadly;

    // Avoid calling Room.Vacuum (SimulationLock) on non-vacuum biomes.
    Map? map = room.Map;
    if (map?.Biome != null &&
        map.Biome.inVacuum &&
        room.Vacuum > 0.5f &&
        p.ConcernedByVacuum) {
      danger = Danger.Deadly;
    }

    if (dangers != null) {
      dangers[(__instance, p)] = danger;
    }
    __result = danger;
    return false;
  }

  // ---- RegionTraverser: thread-local BFS without SimulationLock ----

  private static int PatchRegionTraverserTls(Harmony harmony) {
    Type rt = typeof(RegionTraverser);
    int count = 0;

    MethodInfo? bft = AccessTools.Method(
      rt,
      nameof(RegionTraverser.BreadthFirstTraverse),
      new[] {
        typeof(Region),
        typeof(RegionEntryPredicate),
        typeof(RegionProcessor),
        typeof(int),
        typeof(RegionType)
      });

    if (bft != null && !HarmonyPatchHelper.HasForeignPatches(bft)) {
      _regionTlsEnabled = true;
      count += HarmonyPatchHelper.PatchOptional(
        harmony,
        rt,
        nameof(RegionTraverser.BreadthFirstTraverse),
        new[] {
          typeof(Region),
          typeof(RegionEntryPredicate),
          typeof(RegionProcessor),
          typeof(int),
          typeof(RegionType)
        },
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixBreadthFirstTraverse),
        prefixPriority: Priority.First);
    } else {
      _regionTlsEnabled = false;
      count += PatchWrappedSimulationLock(
        harmony,
        rt,
        nameof(RegionTraverser.BreadthFirstTraverse),
        new[] {
          typeof(Region),
          typeof(RegionEntryPredicate),
          typeof(RegionProcessor),
          typeof(int),
          typeof(RegionType)
        });
    }

    // Mutating RegionTraverser helpers stay serialized under Level 1.
    count += PatchSimulationLock(
      harmony, rt, nameof(RegionTraverser.RecreateWorkers), Type.EmptyTypes);
    count += PatchAllWrappedSimulationLock(
      harmony, rt, nameof(RegionTraverser.FloodAndSetDistricts));
    count += PatchAllWrappedSimulationLock(
      harmony, rt, nameof(RegionTraverser.FloodAndSetNewRegionIndex));
    count += PatchAllWrappedSimulationLock(
      harmony, rt, nameof(RegionTraverser.MarkRegionsBFS));

    return count;
  }

  private static bool PrefixBreadthFirstTraverse(
    Region root,
    RegionEntryPredicate? entryCondition,
    RegionProcessor? regionProcessor,
    int maxRegions,
    RegionType traversableRegionTypes) {
    if (!_regionTlsEnabled || !ParallelTickContext.IsWorkerThread) {
      return true;
    }

    if (root == null) {
      Log.Error("BreadthFirstTraverse with null root region.");
      return false;
    }
    if ((root.type & traversableRegionTypes) == 0) {
      return false;
    }

    ThreadLocalBfsState<Region>.Frame frame =
      ThreadLocalBfsState<Region>.Rent();
    try {
      int numRegionsProcessed = 0;
      frame.Open.Enqueue(root);
      frame.Visited.Add(root);

      while (frame.Open.Count > 0) {
        Region region = frame.Open.Dequeue();
        if (regionProcessor != null && regionProcessor(region)) {
          return false;
        }
        if (RegionTraverser.ShouldCountRegion(region)) {
          numRegionsProcessed++;
        }
        if (numRegionsProcessed >= maxRegions) {
          return false;
        }

        frame.Neighbors.Clear();
        CopyRegionNeighbors(region, frame.Neighbors);
        int neighborCount = frame.Neighbors.Count;
        for (int i = 0; i < neighborCount; i++) {
          Region next = frame.Neighbors[i];
          if (frame.Visited.Contains(next) ||
              (next.type & traversableRegionTypes) == 0) {
            continue;
          }
          if (entryCondition != null && !entryCondition(region, next)) {
            continue;
          }
          if (frame.Visited.Add(next)) {
            frame.Open.Enqueue(next);
          }
        }
      }
    } catch (Exception ex) {
      Log.Error("Exception in BreadthFirstTraverse: " + ex);
    } finally {
      ThreadLocalBfsState<Region>.Return(frame);
    }

    return false;
  }

  // ---- ReachabilityCache leaf RW lock & Reachability TLS BFS ----

  private static int PatchReachabilityTls(Harmony harmony) {
    int count = 0;

    // Level 3 pure-leaf RW lock around ReachabilityCache.
    Type rc = typeof(ReachabilityCache);
    count += PatchWrappedGuardByName(
      harmony,
      rc,
      nameof(ReachabilityCache.CachedResultFor),
      new[] { typeof(District), typeof(District), typeof(TraverseParms) },
      nameof(EnterReachabilityCacheRead),
      nameof(ExitReachabilityCacheRead));
    count += PatchWrappedGuardByName(
      harmony,
      rc,
      nameof(ReachabilityCache.AddCachedResult),
      new[] {
        typeof(District),
        typeof(District),
        typeof(TraverseParms),
        typeof(bool)
      },
      nameof(EnterReachabilityCacheWrite),
      nameof(ExitReachabilityCacheWrite));
    count += PatchWrappedGuardByName(
      harmony,
      rc,
      nameof(ReachabilityCache.Clear),
      Type.EmptyTypes,
      nameof(EnterReachabilityCacheWrite),
      nameof(ExitReachabilityCacheWrite));
    count += PatchWrappedGuardByName(
      harmony,
      rc,
      nameof(ReachabilityCache.ClearFor),
      new[] { typeof(Pawn) },
      nameof(EnterReachabilityCacheWrite),
      nameof(ExitReachabilityCacheWrite));
    // ClearForHostile invokes pawn.HostileTo, so take Level 1 -> Level 3.
    count += PatchWrappedGuardByName(
      harmony,
      rc,
      nameof(ReachabilityCache.ClearForHostile),
      new[] { typeof(Thing) },
      nameof(EnterSimAndReachabilityCacheWrite),
      nameof(ExitSimAndReachabilityCacheWrite));

    Type reach = typeof(Reachability);
    MethodInfo? canReach = AccessTools.Method(
      reach,
      nameof(Reachability.CanReach),
      new[] {
        typeof(IntVec3),
        typeof(LocalTargetInfo),
        typeof(PathEndMode),
        typeof(TraverseParms)
      });

    if (AccessTools.Field(reach, "map") != null &&
        AccessTools.Field(reach, "cache") != null &&
        canReach != null &&
        !HarmonyPatchHelper.HasForeignPatches(canReach)) {
      _reachMapRef = AccessTools.FieldRefAccess<Reachability, Map>("map");
      _reachCacheRef =
        AccessTools.FieldRefAccess<Reachability, ReachabilityCache>("cache");
      _reachabilityTlsEnabled = true;

      count += HarmonyPatchHelper.PatchOptional(
        harmony,
        reach,
        nameof(Reachability.CanReach),
        new[] {
          typeof(IntVec3),
          typeof(LocalTargetInfo),
          typeof(PathEndMode),
          typeof(TraverseParms)
        },
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixCanReachTls),
        finalizer: nameof(ExitSimulationLock),
        prefixPriority: Priority.First,
        finalizerPriority: Priority.Last);
    } else {
      _reachabilityTlsEnabled = false;
      count += PatchWrappedSimulationLock(
        harmony,
        reach,
        nameof(Reachability.CanReach),
        new[] {
          typeof(IntVec3),
          typeof(LocalTargetInfo),
          typeof(PathEndMode),
          typeof(TraverseParms)
        });
    }

    // CanReachMapEdge / CanReachUnfogged delegate directly to
    // RegionTraverser.BreadthFirstTraverse, so only lock if TLS is disabled.
    if (!_regionTlsEnabled) {
      count += PatchSimulationLock(
        harmony,
        reach,
        nameof(Reachability.CanReachMapEdge),
        new[] { typeof(IntVec3), typeof(TraverseParms) });
      count += PatchSimulationLock(
        harmony,
        reach,
        nameof(Reachability.CanReachUnfogged),
        new[] { typeof(IntVec3), typeof(TraverseParms) });
    }

    return count;
  }

  private static void EnterReachabilityCacheRead(out bool __state) =>
    EnterRead(ReachabilityCacheLock, out __state);

  private static void ExitReachabilityCacheRead(bool __state) =>
    ExitRead(ReachabilityCacheLock, __state);

  private static void EnterReachabilityCacheWrite(out bool __state) =>
    EnterWrite(ReachabilityCacheLock, out __state);

  private static void ExitReachabilityCacheWrite(bool __state) =>
    ExitWrite(ReachabilityCacheLock, __state);

  private static void EnterSimAndReachabilityCacheWrite(out bool __state) =>
    EnterLevel1AndWrite(ReachabilityCacheLock, out __state);

  private static void ExitSimAndReachabilityCacheWrite(bool __state) =>
    ExitLevel1AndWrite(ReachabilityCacheLock, __state);

  private static bool IsCellBasedTraverseMode(TraverseMode mode) =>
    mode == TraverseMode.PassAllDestroyableThings ||
    mode == TraverseMode.PassAllDestroyablePlayerOwnedThings ||
    mode == TraverseMode.PassAllDestroyableThingsNotWater ||
    mode == TraverseMode.NoPassClosedDoorsOrWater;

  private static bool CanUseReachabilityCache(TraverseMode mode) =>
    mode != TraverseMode.PassAllDestroyableThingsNotWater &&
    mode != TraverseMode.NoPassClosedDoorsOrWater;

  private static bool PrefixCanReachTls(
    Reachability __instance,
    IntVec3 start,
    LocalTargetInfo dest,
    PathEndMode peMode,
    TraverseParms traverseParams,
    ref bool __result,
    out bool __state) {
    if (!_reachabilityTlsEnabled ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      __state = false;
      return true;
    }

    // Cell-based traverse modes share map.floodFiller and stay serialized.
    if (IsCellBasedTraverseMode(traverseParams.mode)) {
      EnterLock(SimulationLock, out __state);
      return true;
    }

    __state = false;
    Map? map = _reachMapRef!(__instance);
    if (map == null) {
      __result = false;
      return false;
    }

    Pawn? pawn = traverseParams.pawn;
    if (pawn != null) {
      if (!pawn.Spawned) {
        __result = false;
        return false;
      }
      if (pawn.Map != map) {
        Log.Error(
          "Called CanReach() with a pawn spawned not on this map. pawn=" +
          pawn + " pawn.Map=" + pawn.Map + " map=" + map);
        __result = false;
        return false;
      }
    }

    if (ReachabilityImmediate.CanReachImmediate(
        start, dest, map, peMode, pawn)) {
      __result = true;
      return false;
    }
    if (!dest.IsValid) {
      __result = false;
      return false;
    }
    if (dest.HasThing && (dest.Thing == null || dest.Thing.MapHeld != map)) {
      __result = false;
      return false;
    }
    if (!start.InBounds(map) || !dest.Cell.InBounds(map)) {
      __result = false;
      return false;
    }

    if (peMode == PathEndMode.OnCell ||
        peMode == PathEndMode.Touch ||
        peMode == PathEndMode.ClosestTouch) {
      District? startDistrict =
        RegionAndRoomQuery.DistirctAtFast(start, map);
      if (startDistrict != null &&
          startDistrict == RegionAndRoomQuery.DistirctAtFast(dest.Cell, map)) {
        __result = true;
        return false;
      }
    }

    dest = (LocalTargetInfo)GenPath.ResolvePathMode(
      pawn, dest.ToTargetInfo(map), ref peMode);
    PathGrid pathGrid = map.pathing.For(traverseParams).pathGrid;
    RegionGrid regionGrid = map.regionGrid;
    ReachabilityCache cache = _reachCacheRef!(__instance);
    bool useCache = CanUseReachabilityCache(traverseParams.mode);

    ThreadLocalBfsState<Region>.Frame frame =
      ThreadLocalBfsState<Region>.Rent();
    try {
      List<Region> destRegions = frame.DestNodes;
      switch (peMode) {
        case PathEndMode.OnCell: {
          Region? destReg = dest.Cell.GetRegion(map);
          if (destReg != null &&
              destReg.Allows(traverseParams, isDestination: true)) {
            destRegions.Add(destReg);
          }
          break;
        }
        case PathEndMode.Touch:
          TouchPathEndModeUtility.AddAllowedAdjacentRegions(
            dest, traverseParams, map, destRegions);
          break;
      }
      if (destRegions.Count == 0) {
        __result = false;
        return false;
      }
      destRegions.RemoveDuplicates();

      List<Region> startRegions = frame.StartNodes;
      if (pathGrid.WalkableFast(start)) {
        Region? startReg = regionGrid.GetValidRegionAt(start);
        if (startReg != null) {
          frame.Open.Enqueue(startReg);
          frame.Visited.Add(startReg);
          startRegions.Add(startReg);
        }
      } else {
        for (int i = 0; i < 8; i++) {
          IntVec3 adj = start + GenAdj.AdjacentCells[i];
          if (!adj.InBounds(map) || !pathGrid.WalkableFast(adj)) {
            continue;
          }
          Region? adjReg = regionGrid.GetValidRegionAt(adj);
          if (adjReg != null && frame.Visited.Add(adjReg)) {
            frame.Open.Enqueue(adjReg);
            startRegions.Add(adjReg);
          }
        }
      }

      if (startRegions.Count == 0) {
        __result = false;
        return false;
      }

      if (useCache) {
        bool anyUnknown = false;
        for (int i = 0; i < startRegions.Count; i++) {
          Region sr = startRegions[i];
          District? sd = sr.District;
          for (int j = 0; j < destRegions.Count; j++) {
            Region dr = destRegions[j];
            if (dr == sr) {
              __result = true;
              return false;
            }
            District? dd = dr.District;
            if (sd == null || dd == null) {
              anyUnknown = true;
              continue;
            }
            BoolUnknown cached = cache.CachedResultFor(sd, dd, traverseParams);
            if (cached == BoolUnknown.True) {
              __result = true;
              return false;
            }
            if (cached == BoolUnknown.Unknown) {
              anyUnknown = true;
            }
          }
        }
        if (!anyUnknown) {
          __result = false;
          return false;
        }
      }

      while (frame.Open.Count > 0) {
        Region current = frame.Open.Dequeue();
        frame.Neighbors.Clear();
        CopyRegionNeighbors(current, frame.Neighbors);
        int neighborCount = frame.Neighbors.Count;
        for (int i = 0; i < neighborCount; i++) {
          Region next = frame.Neighbors[i];
          if (frame.Visited.Contains(next) ||
              !next.type.Passable() ||
              !next.Allows(traverseParams, isDestination: false)) {
            continue;
          }
          if (destRegions.Contains(next)) {
            if (useCache && next.District != null) {
              for (int k = 0; k < startRegions.Count; k++) {
                District? sd = startRegions[k].District;
                if (sd != null) {
                  cache.AddCachedResult(
                    sd, next.District, traverseParams, reachable: true);
                }
              }
            }
            __result = true;
            return false;
          }
          if (frame.Visited.Add(next)) {
            frame.Open.Enqueue(next);
          }
        }
      }

      if (useCache) {
        for (int i = 0; i < startRegions.Count; i++) {
          District? sd = startRegions[i].District;
          if (sd == null) {
            continue;
          }
          for (int j = 0; j < destRegions.Count; j++) {
            District? dd = destRegions[j].District;
            if (dd != null) {
              cache.AddCachedResult(sd, dd, traverseParams, reachable: false);
            }
          }
        }
      }
      __result = false;
      return false;
    } finally {
      ThreadLocalBfsState<Region>.Return(frame);
    }
  }

  // ---- Optimistic Pawn_JobTracker search & short commit lock ----

  private static int PatchOptimisticJobTracker(Harmony harmony) {
    Type jt = typeof(Pawn_JobTracker);
    int count = 0;

    bool bound = TryBindJobTrackerHelpers(jt);
    MethodInfo? tryFind = AccessTools.Method(
      jt, "TryFindAndStartJob", Type.EmptyTypes);
    MethodInfo? checkOverride = AccessTools.Method(
      jt,
      nameof(Pawn_JobTracker.CheckForJobOverride),
      new[] { typeof(float), typeof(bool) });
    MethodInfo? detConst = AccessTools.Method(
      jt, "DetermineNextConstantThinkTreeJob", Type.EmptyTypes);

    if (bound &&
        tryFind != null &&
        checkOverride != null &&
        !HarmonyPatchHelper.HasForeignPatches(tryFind) &&
        !HarmonyPatchHelper.HasForeignPatches(checkOverride)) {
      _optimisticJobSearchEnabled = true;

      count += HarmonyPatchHelper.PatchOptional(
        harmony,
        jt,
        "TryFindAndStartJob",
        Type.EmptyTypes,
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixTryFindAndStartJobOptimistic),
        prefixPriority: Priority.First);
      count += HarmonyPatchHelper.PatchOptional(
        harmony,
        jt,
        nameof(Pawn_JobTracker.CheckForJobOverride),
        new[] { typeof(float), typeof(bool) },
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixCheckForJobOverrideOptimistic),
        prefixPriority: Priority.First);

      if (detConst != null && HarmonyPatchHelper.HasForeignPatches(detConst)) {
        count += PatchAllWrappedSimulationLock(
          harmony, jt, "DetermineNextConstantThinkTreeJob");
      }
    } else {
      _optimisticJobSearchEnabled = false;
      count += PatchWrappedSimulationLock(
        harmony, jt, "TryFindAndStartJob", Type.EmptyTypes);
      count += PatchWrappedSimulationLock(
        harmony,
        jt,
        nameof(Pawn_JobTracker.CheckForJobOverride),
        new[] { typeof(float), typeof(bool) });
      count += PatchAllWrappedSimulationLock(
        harmony, jt, "DetermineNextConstantThinkTreeJob");
    }

    return count;
  }

  private static bool TryBindJobTrackerHelpers(Type jt) {
    if (AccessTools.Field(jt, "pawn") == null ||
        AccessTools.Field(jt, "determiningNextJob") == null) {
      return false;
    }

    MethodInfo? detNext = AccessTools.Method(
      jt,
      "DetermineNextJob",
      new[] { typeof(ThinkTreeDef).MakeByRefType(), typeof(bool) });
    MethodInfo? checkLord = AccessTools.Method(
      jt,
      "CheckLeaveJoinableLordBecauseJobIssued",
      new[] { typeof(ThinkResult) });
    MethodInfo? shouldStart = AccessTools.Method(
      jt,
      "ShouldStartJobFromThinkTree",
      new[] { typeof(ThinkResult) });
    if (detNext == null || checkLord == null || shouldStart == null) {
      return false;
    }

    _jobPawnRef = AccessTools.FieldRefAccess<Pawn_JobTracker, Pawn>("pawn");
    _jobDeterminingRef =
      AccessTools.FieldRefAccess<Pawn_JobTracker, bool>("determiningNextJob");
    _determineNextJob = detNext.CreateDelegate<DetermineNextJobDelegate>();
    _checkLeaveLord =
      checkLord.CreateDelegate<Action<Pawn_JobTracker, ThinkResult>>();
    _shouldStartJob =
      shouldStart.CreateDelegate<Func<Pawn_JobTracker, ThinkResult, bool>>();
    return true;
  }

  private static void DiscardCandidateJob(
    Pawn_JobTracker tracker,
    Pawn pawn,
    Job? job) {
    if (job == null) {
      return;
    }
    pawn.ClearReservationsForJob(job);
    if (job != tracker.curJob && !tracker.jobQueue.Contains(job)) {
      JobMaker.ReturnToPool(job);
    }
  }

  private static bool IsPawnEligibleForJobCommit(Pawn? pawn) =>
    pawn != null &&
    !pawn.Destroyed &&
    !pawn.Dead &&
    pawn.Spawned &&
    pawn.mindState != null &&
    pawn.mindState.Active;

  private static bool PrefixTryFindAndStartJobOptimistic(
    Pawn_JobTracker __instance) {
    if (!_optimisticJobSearchEnabled ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null ||
        SimulationLock.IsHeldByCurrentThread) {
      return true;
    }

    Pawn? pawn = _jobPawnRef!(__instance);
    if (pawn == null || pawn.thinker == null || __instance.curJob != null) {
      return true;
    }
    if (_jobDeterminingRef!(__instance)) {
      return false;
    }

    // Phase 1: optimistic lock-free search across all CPU cores.
    JobSearchStats.RecordSearch();
    ThinkResult result = _determineNextJob!(__instance, out ThinkTreeDef? tree,
      false);
    if (!result.IsValid || result.Job == null) {
      JobSearchStats.RecordNoJob();
      return false;
    }

    // Phase 2: short serialized commit under Level 1 SimulationLock.
    bool needFallback = false;
    SimulationLock.Enter();
    try {
      if (!IsPawnEligibleForJobCommit(pawn) || __instance.curJob != null) {
        DiscardCandidateJob(__instance, pawn, result.Job);
        JobSearchStats.RecordConflict();
        return false;
      }

      bool reserved = result.Job.TryMakePreToilReservations(
        pawn, errorOnFailed: false);
      if (reserved) {
        _checkLeaveLord!(__instance, result);
        __instance.StartJob(
          result.Job,
          JobCondition.None,
          result.SourceNode,
          resumeCurJobAfterwards: false,
          cancelBusyStances: false,
          tree,
          result.Tag,
          result.FromQueue);
        JobSearchStats.RecordCommit();
        return false;
      }

      DiscardCandidateJob(__instance, pawn, result.Job);
      JobSearchStats.RecordConflict();
      JobSearchStats.RecordSerializedFallback();
      needFallback = true;
    } finally {
      if (needFallback) {
        // Still holding SimulationLock: run one vanilla search-and-commit
        // pass directly so concurrent contention cannot livelock.
        try {
          ExecuteSerializedTryFind(__instance, pawn);
        } finally {
          SimulationLock.Exit();
        }
      } else {
        SimulationLock.Exit();
      }
    }

    return false;
  }

  private static void ExecuteSerializedTryFind(
    Pawn_JobTracker tracker,
    Pawn pawn) {
    if (!IsPawnEligibleForJobCommit(pawn) || tracker.curJob != null) {
      return;
    }
    ThinkResult retry = _determineNextJob!(tracker, out ThinkTreeDef? tree,
      false);
    if (retry.IsValid && retry.Job != null) {
      _checkLeaveLord!(tracker, retry);
      tracker.StartJob(
        retry.Job,
        JobCondition.None,
        retry.SourceNode,
        resumeCurJobAfterwards: false,
        cancelBusyStances: false,
        tree,
        retry.Tag,
        retry.FromQueue);
    }
  }

  private static bool PrefixCheckForJobOverrideOptimistic(
    Pawn_JobTracker __instance,
    float minPriority,
    bool ignoreQueue) {
    if (!_optimisticJobSearchEnabled ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null ||
        SimulationLock.IsHeldByCurrentThread) {
      return true;
    }

    Pawn? pawn = _jobPawnRef!(__instance);
    if (pawn == null || pawn.thinker == null) {
      return true;
    }
    if (_jobDeterminingRef!(__instance)) {
      return false;
    }

    // Phase 1: optimistic lock-free search across all CPU cores.
    JobSearchStats.RecordSearch();
    ThinkResult result = _determineNextJob!(__instance, out ThinkTreeDef? tree,
      ignoreQueue);
    if (!result.IsValid || result.Job == null) {
      JobSearchStats.RecordNoJob();
      return false;
    }

    // Phase 2: short serialized commit under Level 1 SimulationLock.
    bool needFallback = false;
    SimulationLock.Enter();
    try {
      if (!IsPawnEligibleForJobCommit(pawn)) {
        DiscardCandidateJob(__instance, pawn, result.Job);
        JobSearchStats.RecordConflict();
        return false;
      }

      bool allowed = _shouldStartJob!(__instance, result) &&
        (minPriority == 0f ||
         (result.SourceNode != null &&
          result.SourceNode.TryGetPriority(pawn, out float prio) &&
          prio >= minPriority));
      if (!allowed) {
        if (result.Job != __instance.curJob &&
            !__instance.jobQueue.Contains(result.Job)) {
          JobMaker.ReturnToPool(result.Job);
        }
        return false;
      }

      // Check reservations BEFORE StartJob so the pawn's existing curJob is
      // never disrupted if another pawn claimed the target first.
      bool reserved = result.Job.TryMakePreToilReservations(
        pawn, errorOnFailed: false);
      if (reserved) {
        _checkLeaveLord!(__instance, result);
        __instance.StartJob(
          result.Job,
          JobCondition.InterruptOptional,
          result.SourceNode,
          resumeCurJobAfterwards: false,
          cancelBusyStances: false,
          tree,
          result.Tag,
          result.FromQueue);
        JobSearchStats.RecordCommit();
        return false;
      }

      DiscardCandidateJob(__instance, pawn, result.Job);
      JobSearchStats.RecordConflict();
      JobSearchStats.RecordSerializedFallback();
      needFallback = true;
    } finally {
      if (needFallback) {
        try {
          ExecuteSerializedOverride(
            __instance, pawn, minPriority, ignoreQueue);
        } finally {
          SimulationLock.Exit();
        }
      } else {
        SimulationLock.Exit();
      }
    }

    return false;
  }

  private static void ExecuteSerializedOverride(
    Pawn_JobTracker tracker,
    Pawn pawn,
    float minPriority,
    bool ignoreQueue) {
    if (!IsPawnEligibleForJobCommit(pawn)) {
      return;
    }
    ThinkResult retry = _determineNextJob!(tracker, out ThinkTreeDef? tree,
      ignoreQueue);
    if (!retry.IsValid || retry.Job == null) {
      return;
    }
    bool allowed = _shouldStartJob!(tracker, retry) &&
      (minPriority == 0f ||
       (retry.SourceNode != null &&
        retry.SourceNode.TryGetPriority(pawn, out float prio) &&
        prio >= minPriority));
    if (allowed) {
      _checkLeaveLord!(tracker, retry);
      tracker.StartJob(
        retry.Job,
        JobCondition.InterruptOptional,
        retry.SourceNode,
        resumeCurJobAfterwards: false,
        cancelBusyStances: false,
        tree,
        retry.Tag,
        retry.FromQueue);
    } else if (retry.Job != tracker.curJob &&
        !tracker.jobQueue.Contains(retry.Job)) {
      JobMaker.ReturnToPool(retry.Job);
    }
  }
}
