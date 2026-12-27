using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Gilzoide.ManagedJobs;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using Unity.Collections;
using Unity.Jobs;
using Verse;
using Verse.AI;
using Coordinator = PerformanceEnhancer.Core.Parallel.
  PathFinderTaskCoordinator<object, object, object>;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Task-parallel pathfinding guards for <see cref="PathFinder"/>,
/// <see cref="PathFinderMapData"/>, and <see cref="PawnPathPool"/>.
/// Removes <see cref="PathFinder.PushRequest"/>,
/// <see cref="PawnPathPool"/>, and A* <see cref="PathFinderJob.Execute"/>
/// from the global Level 1 <c>SimulationLock</c> so concurrent requests
/// execute simultaneously across worker threads while preserving the strict
/// 3-level lock DAG.
/// </summary>
internal static partial class ParallelHazardGuards {
  private delegate bool TryPrepareFastDelegate(
    PathFinder pf,
    PathRequest req,
    object stateBox,
    object outputBox,
    object batchBox,
    int currentTick,
    out PathFinderJob job);

  private delegate void RefreshAndPrepareDelegate(
    PathFinder pf,
    PathRequest req,
    PathRequest[] singleReq,
    object stateBox,
    object outputBox,
    object batchBox,
    out PathFinderJob job);

  private delegate PawnPath EmitOrNotFoundDelegate(
    PathFinder pf,
    PathRequest req,
    object outputBox);

  // Per-PathFinder coordinators (Level 2 DataLock + Level 3 QueueLock /
  // PoolLock / DeltaLock).
  private static readonly ConditionalWeakTable<PathFinder, Coordinator>
    PathCoordinators = new();

  // Reverse map from PathFinderMapData -> owning PathFinder's DeltaLock so
  // Notify_CellDelta / Notify_MapDirtied share the exact same leaf lock.
  private static readonly ConditionalWeakTable<PathFinderMapData, Coordinator>
    MapDataCoordinators = new();

  // Level 3 pure leaf lock for PawnPathPool (never acquires Level 1 or 2).
  private static readonly Lock PawnPathPoolLock = new();

  [ThreadStatic]
  private static PathRequest[]? _workerSinglePathRequest;

  // Startup-bound PathFinder / PawnPathPool refs and compiled adapters.
  private static AccessTools.FieldRef<PawnPathPool, Map>? _pathPoolMapRef;
  private static AccessTools.FieldRef<PawnPathPool, int>?
    _pathPoolCreatedRef;
  private static AccessTools.FieldRef<PawnPathPool, Stack<PawnPath>>?
    _pathPoolStackRef;
  private static AccessTools.FieldRef<PawnPath, PawnPathPool>?
    _pawnPathPoolFieldRef;
  private static bool _pawnPathPoolFastPath;

  private static AccessTools.FieldRef<PathFinder, Map>? _pfMapRef;
  private static AccessTools.FieldRef<PathFinder, PathFinderMapData>?
    _pfMapDataRef;
  private static AccessTools.FieldRef<PathFinder, bool>? _pfDisposedRef;
  private static AccessTools.FieldRef<PathFinder, int>? _pfCachedTickRef;
  private static AccessTools.FieldRef<PathFinderMapData, int>?
    _mapDataLastGatherTickRef;
  private static AccessTools.FieldRef<PathFinderMapData, List<IntVec3>>?
    _mapDataCellDeltasRef;
  private static AccessTools.FieldRef<PathFinderMapData, List<CellRect>>?
    _mapDataCellRectDeltasRef;

  private static Func<int, object>? _allocBatch;
  private static Func<int, object>? _allocState;
  private static Func<int, object>? _allocOutput;
  private static TryPrepareFastDelegate? _tryPrepareFast;
  private static RefreshAndPrepareDelegate? _refreshAndPrepare;
  private static EmitOrNotFoundDelegate? _emitOrNotFound;
  private static bool _pathFinderTaskParallelEnabled;

  /// <summary>
  /// Gets peak concurrent A* searches observed across all active maps since
  /// the last reset (exposed for diagnostics and verification).
  /// </summary>
  public static int LastObservedPeakPathSearches {
    get => Volatile.Read(ref _lastObservedPeakPathSearches);
  }

  private static int _lastObservedPeakPathSearches;

  private static void ClearPathFindingCaches() {
    Volatile.Write(ref _lastObservedPeakPathSearches, 0);
  }

  private static Coordinator GetCoordinator(PathFinder pf) {
    Coordinator coord = PathCoordinators.GetOrCreateValue(pf);
    PathFinderMapData? mapData = _pfMapDataRef?.Invoke(pf);
    if (mapData != null) {
      MapDataCoordinators.AddOrUpdate(mapData, coord);
    }
    return coord;
  }

  private static int PatchPathFinderTaskParallelSafety(Harmony harmony) {
    int count = 0;
    count += PatchPawnPathPoolSafety(harmony);
    count += PatchPathFinderCoordinatorSafety(harmony);
    return count;
  }

  // ---- Level 3 pure leaf: PawnPathPool ----

  private static int PatchPawnPathPoolSafety(Harmony harmony) {
    Type poolType = typeof(PawnPathPool);
    MethodInfo? getPath = AccessTools.Method(
      poolType, nameof(PawnPathPool.GetPath), Type.EmptyTypes);
    MethodInfo? returnPath = AccessTools.Method(
      poolType, "ReturnPath", new[] { typeof(PawnPath) });

    if (getPath != null &&
        returnPath != null &&
        !HarmonyPatchHelper.HasForeignPatches(getPath) &&
        !HarmonyPatchHelper.HasForeignPatches(returnPath) &&
        TryBindPawnPathPoolFastPath(poolType)) {
      _pawnPathPoolFastPath = true;
      int patched = 0;
      patched += HarmonyPatchHelper.PatchRequired(
        harmony, poolType, nameof(PawnPathPool.GetPath), Type.EmptyTypes,
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixPawnPathPoolGetPath));
      patched += HarmonyPatchHelper.PatchRequired(
        harmony, poolType, "ReturnPath", new[] { typeof(PawnPath) },
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixPawnPathPoolReturnPath));
      return patched;
    }

    _pawnPathPoolFastPath = false;
    return PatchMethodsWrappedSimulationLock(
      harmony,
      poolType,
      nameof(PawnPathPool.GetPath),
      "ReturnPath");
  }

  private static bool TryBindPawnPathPoolFastPath(Type poolType) {
    if (AccessTools.Field(poolType, "map") == null ||
        AccessTools.Field(poolType, "pathsCreated") == null ||
        AccessTools.Field(poolType, "paths") == null ||
        AccessTools.Field(typeof(PawnPath), "pool") == null) {
      return false;
    }
    _pathPoolMapRef = AccessTools.FieldRefAccess<PawnPathPool, Map>("map");
    _pathPoolCreatedRef =
      AccessTools.FieldRefAccess<PawnPathPool, int>("pathsCreated");
    _pathPoolStackRef =
      AccessTools.FieldRefAccess<PawnPathPool, Stack<PawnPath>>("paths");
    _pawnPathPoolFieldRef =
      AccessTools.FieldRefAccess<PawnPath, PawnPathPool>("pool");
    return true;
  }

  private static bool PrefixPawnPathPoolGetPath(
    PawnPathPool __instance,
    ref PawnPath __result) {
    if (!_pawnPathPoolFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      return true;
    }

    PawnPath? path = null;
    int created = 0;
    Stack<PawnPath> stack = _pathPoolStackRef!(__instance);
    PawnPathPoolLock.Enter();
    try {
      if (!stack.TryPop(out path)) {
        created = ++_pathPoolCreatedRef!(__instance);
      }
    } finally {
      PawnPathPoolLock.Exit();
    }

    if (path != null) {
      __result = path;
      return false;
    }

    PawnPath fresh = new PawnPath();
    _pawnPathPoolFieldRef!(fresh) = __instance;
    __result = fresh;

    // Check leak threshold outside PawnPathPoolLock to keep Level 3 pure
    // (AllPawnsSpawnedCount acquires Level 2e read lock).
    Map? map = _pathPoolMapRef!(__instance);
    if (map?.mapPawns != null) {
      int limit = map.mapPawns.AllPawnsSpawnedCount + 4;
      if (created > limit) {
        string msg =
          $"Leak suspected in object pool for PawnPaths, created: " +
          $"{created}, expected less than {limit}. Dispose them so they " +
          "can be reused by the PawnPathPool.";
        ParallelPawnTickModule.CommitQueue.Enqueue(
          () => Log.ErrorOnce(msg, created ^ 0x41B9D3));
      }
    }
    return false;
  }

  private static bool PrefixPawnPathPoolReturnPath(
    PawnPathPool __instance,
    PawnPath path) {
    if (!_pawnPathPoolFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null ||
        path == null) {
      return true;
    }
    Stack<PawnPath> stack = _pathPoolStackRef!(__instance);
    PawnPathPoolLock.Enter();
    try {
      stack.Push(path);
    } finally {
      PawnPathPoolLock.Exit();
    }
    return false;
  }

  // ---- Task-parallel PathFinder ----

  private static int PatchPathFinderCoordinatorSafety(Harmony harmony) {
    Type pfType = typeof(PathFinder);
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    // Always try binding the field refs for QueueLock / DataLock / DeltaLock.
    bool refsBound = TryBindPathFinderFieldRefs(pfType);
    MethodInfo? findPathNow6 = AccessTools.Method(
      pfType,
      nameof(PathFinder.FindPathNow),
      new[] {
        typeof(IntVec3),
        typeof(LocalTargetInfo),
        typeof(TraverseParms),
        typeof(PathFinderCostTuning?),
        typeof(PathEndMode),
        typeof(PathRequest.IPathGridCustomizer)
      });

    if (refsBound &&
        findPathNow6 != null &&
        !HarmonyPatchHelper.HasForeignPatches(findPathNow6) &&
        TryCompilePathFinderAdapters(pfType)) {
      _pathFinderTaskParallelEnabled = true;

      // 6-arg FindPathNow executes pure A* concurrently under Level 2
      // DataLock read without holding Level 1 SimulationLock.
      harmony.Patch(
        findPathNow6,
        prefix: new HarmonyMethod(patch, nameof(PrefixFindPathNowTask)) {
          priority = Priority.First
        });
      count++;

      // 5-arg FindPathNow delegates directly to 6-arg FindPathNow; no
      // SimulationLock wrapper is needed on it.
      // PushRequest only touches workQueue -> Level 3 leaf QueueLock.
      count += PatchWrappedGuardByName(
        harmony, pfType, nameof(PathFinder.PushRequest),
        new[] { typeof(PathRequest) },
        nameof(EnterPathQueueLock), nameof(ExitPathQueueLock));
      count += PatchWrappedGuardByName(
        harmony, pfType, "ComputeWorkThisTick", Type.EmptyTypes,
        nameof(EnterPathQueueLock), nameof(ExitPathQueueLock));

      // PathFinderTick mutates mapData, gridJobLookup, and scheduled jobs.
      count += PatchWrappedGuardByName(
        harmony, pfType, nameof(PathFinder.PathFinderTick), Type.EmptyTypes,
        nameof(EnterPathFinderWrite), nameof(ExitPathFinderWrite));
      count += PatchWrappedGuardByName(
        harmony, pfType, nameof(PathFinder.Dispose), Type.EmptyTypes,
        nameof(PrefixPathFinderDispose), nameof(ExitPathFinderWrite));

      // Protect PathFinderMapData delta lists with Level 3 leaf DeltaLock.
      Type mapDataType = typeof(PathFinderMapData);
      count += PatchWrappedGuardByName(
        harmony, mapDataType, nameof(PathFinderMapData.Notify_CellDelta),
        new[] { typeof(IntVec3) },
        nameof(EnterMapDataDeltaLock), nameof(ExitMapDataDeltaLock));
      count += PatchWrappedGuardByName(
        harmony, mapDataType, nameof(PathFinderMapData.Notify_CellDelta),
        new[] { typeof(CellRect) },
        nameof(EnterMapDataDeltaLock), nameof(ExitMapDataDeltaLock));
      count += PatchWrappedGuardByName(
        harmony, mapDataType, "Notify_MapDirtied", Type.EmptyTypes,
        nameof(EnterMapDataDeltaLock), nameof(ExitMapDataDeltaLock));

      return count;
    }

    // Fallback: preserve exact serialized safety if RimWorld internals or
    // foreign patches prevent task-parallel FindPathNow binding.
    _pathFinderTaskParallelEnabled = false;
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      pfType,
      nameof(PathFinder.FindPathNow),
      nameof(PathFinder.PushRequest));
    return count;
  }

  private static bool TryBindPathFinderFieldRefs(Type pfType) {
    Type mdType = typeof(PathFinderMapData);
    if (AccessTools.Field(pfType, "map") == null ||
        AccessTools.Field(pfType, "mapData") == null ||
        AccessTools.Field(pfType, "disposed") == null ||
        AccessTools.Field(pfType, "cachedTick") == null ||
        AccessTools.Field(mdType, "lastGatherTick") == null ||
        AccessTools.Field(mdType, "cellDeltas") == null ||
        AccessTools.Field(mdType, "cellRectDeltas") == null) {
      return false;
    }
    _pfMapRef = AccessTools.FieldRefAccess<PathFinder, Map>("map");
    _pfMapDataRef =
      AccessTools.FieldRefAccess<PathFinder, PathFinderMapData>("mapData");
    _pfDisposedRef = AccessTools.FieldRefAccess<PathFinder, bool>("disposed");
    _pfCachedTickRef =
      AccessTools.FieldRefAccess<PathFinder, int>("cachedTick");
    _mapDataLastGatherTickRef =
      AccessTools.FieldRefAccess<PathFinderMapData, int>("lastGatherTick");
    _mapDataCellDeltasRef =
      AccessTools.FieldRefAccess<PathFinderMapData, List<IntVec3>>(
        "cellDeltas");
    _mapDataCellRectDeltasRef =
      AccessTools.FieldRefAccess<PathFinderMapData, List<CellRect>>(
        "cellRectDeltas");
    return true;
  }

  private static bool TryCompilePathFinderAdapters(Type pfType) {
    const BindingFlags nestedFlags =
      BindingFlags.Public | BindingFlags.NonPublic;
    Type? batchType = pfType.GetNestedType("JobBatchState", nestedFlags);
    Type? stateType = pfType.GetNestedType("PathUniqueState", nestedFlags);
    Type? outputType = pfType.GetNestedType("PathJobOutput", nestedFlags);
    Type? gridJobType = pfType.GetNestedType("ScheduledGridJob", nestedFlags);
    Type? mapGridReqType = pfType.GetNestedType("MapGridRequest", nestedFlags);
    if (batchType == null ||
        stateType == null ||
        outputType == null ||
        gridJobType == null ||
        mapGridReqType == null) {
      return false;
    }

    MethodInfo? allocBatch = AccessTools.Method(
      batchType, "AllocateNew", new[] { typeof(int) });
    MethodInfo? initState = AccessTools.Method(
      stateType, "Initialize", new[] { typeof(int) });
    MethodInfo? initOutput = AccessTools.Method(
      outputType, "Initialize", new[] { typeof(int) });
    FieldInfo? scheduledPathJobsField = AccessTools.Field(
      pfType, "scheduledPathJobs");
    FieldInfo? gridJobLookupField = AccessTools.Field(
      pfType, "gridJobLookup");
    FieldInfo? gridJobHandleField = AccessTools.Field(gridJobType, "handle");
    FieldInfo? outputPathField = AccessTools.Field(outputType, "path");
    MethodInfo? gridReqFor = AccessTools.Method(
      mapGridReqType, "For", new[] { typeof(PathRequest) });
    MethodInfo? forceComplete = AccessTools.Method(
      pfType, "ForceCompleteScheduledJobs", Type.EmptyTypes);
    MethodInfo? recycleGrid = AccessTools.Method(
      pfType, "RecycleGridJobData", Type.EmptyTypes);
    MethodInfo? scheduleGrid = AccessTools.Method(
      pfType, "ScheduleGridJob",
      new[] { typeof(PathRequest), typeof(JobHandle) });
    MethodInfo? ensureCached = AccessTools.Method(
      pfType, "EnsureDoorsPawnsCached", Type.EmptyTypes);
    MethodInfo? getDoorJob = AccessTools.Method(
      pfType, "GetDoorBlockedJob",
      new[] { typeof(PathRequest), stateType.MakeByRefType() });
    MethodInfo? paramPathJob = AccessTools.Method(
      pfType, "ParameterizePathJob",
      new[] {
        typeof(PathFinderJob).MakeByRefType(),
        mapGridReqType.MakeByRefType(),
        outputType.MakeByRefType(),
        stateType.MakeByRefType(),
        batchType.MakeByRefType(),
        gridJobType.MakeByRefType(),
        typeof(PathRequest)
      });
    MethodInfo? paramMapDataPathJob = AccessTools.Method(
      typeof(PathFinderMapData),
      nameof(PathFinderMapData.ParameterizePathJob),
      new[] { typeof(PathFinderJob).MakeByRefType() });
    MethodInfo? gatherData = AccessTools.Method(
      typeof(PathFinderMapData),
      nameof(PathFinderMapData.GatherData),
      new[] { typeof(IEnumerable<PathRequest>) });
    MethodInfo? emitPath = AccessTools.Method(
      pfType, "EmitPath", new[] { outputType.MakeByRefType() });
    MethodInfo? managedJobRun = AccessTools.Method(
      typeof(ManagedJob), nameof(ManagedJob.Run), Type.EmptyTypes);
    MethodInfo? jobComplete = AccessTools.Method(
      typeof(JobHandle), nameof(JobHandle.Complete), Type.EmptyTypes);
    MethodInfo? jobIsCompleted = AccessTools.PropertyGetter(
      typeof(JobHandle), nameof(JobHandle.IsCompleted));
    MethodInfo? schedListCount = scheduledPathJobsField != null
      ? AccessTools.PropertyGetter(scheduledPathJobsField.FieldType, "Count")
      : null;
    MethodInfo? lookupTryGet = gridJobLookupField != null
      ? AccessTools.Method(
          gridJobLookupField.FieldType,
          "TryGetValue",
          new[] { mapGridReqType, gridJobType.MakeByRefType() })
      : null;
    MethodInfo? pathLength = outputPathField != null
      ? AccessTools.PropertyGetter(outputPathField.FieldType, "Length")
      : null;
    MethodInfo? notFoundGetter = AccessTools.PropertyGetter(
      typeof(PawnPath), nameof(PawnPath.NotFound));
    MethodInfo? reqResolve = AccessTools.Method(
      typeof(PathRequest), nameof(PathRequest.Resolve),
      new[] { typeof(PawnPath) });
    FieldInfo? mapDataField = AccessTools.Field(pfType, "mapData");
    FieldInfo? cachedTickField = AccessTools.Field(pfType, "cachedTick");
    FieldInfo? lastGatherField = AccessTools.Field(
      typeof(PathFinderMapData), "lastGatherTick");
    MethodInfo? hasNoDeltasHelper = AccessTools.Method(
      typeof(ParallelHazardGuards), nameof(HasNoPendingMapDeltas),
      new[] { typeof(PathFinder), typeof(PathFinderMapData) });

    if (allocBatch == null ||
        initState == null ||
        initOutput == null ||
        scheduledPathJobsField == null ||
        gridJobLookupField == null ||
        gridJobHandleField == null ||
        outputPathField == null ||
        gridReqFor == null ||
        forceComplete == null ||
        recycleGrid == null ||
        scheduleGrid == null ||
        ensureCached == null ||
        getDoorJob == null ||
        paramPathJob == null ||
        paramMapDataPathJob == null ||
        gatherData == null ||
        emitPath == null ||
        managedJobRun == null ||
        jobComplete == null ||
        jobIsCompleted == null ||
        schedListCount == null ||
        lookupTryGet == null ||
        pathLength == null ||
        notFoundGetter == null ||
        reqResolve == null ||
        mapDataField == null ||
        cachedTickField == null ||
        lastGatherField == null ||
        hasNoDeltasHelper == null) {
      return false;
    }

    _allocBatch = BuildAllocStatic(batchType, allocBatch);
    _allocState = BuildAllocInstance(stateType, initState);
    _allocOutput = BuildAllocInstance(outputType, initOutput);

    _tryPrepareFast = BuildTryPrepareFast(
      pfType, batchType, stateType, outputType, gridJobType, mapGridReqType,
      mapDataField, cachedTickField, lastGatherField, scheduledPathJobsField,
      schedListCount, gridJobLookupField, lookupTryGet, gridJobHandleField,
      jobIsCompleted, gridReqFor, hasNoDeltasHelper, getDoorJob,
      managedJobRun, paramPathJob, paramMapDataPathJob);

    _refreshAndPrepare = BuildRefreshAndPrepare(
      pfType, batchType, stateType, outputType, gridJobType, mapGridReqType,
      mapDataField, gridJobLookupField, lookupTryGet, gridJobHandleField,
      jobComplete, gridReqFor, forceComplete, gatherData, recycleGrid,
      scheduleGrid, ensureCached, getDoorJob, managedJobRun, paramPathJob,
      paramMapDataPathJob);

    _emitOrNotFound = BuildEmitOrNotFound(
      outputType, outputPathField, pathLength, emitPath, notFoundGetter,
      reqResolve);

    return true;
  }

  private static Func<int, object> BuildAllocStatic(
    Type structType,
    MethodInfo allocNew) {
    var dm = new DynamicMethod(
      "PE_PF_AllocBatch",
      typeof(object),
      new[] { typeof(int) },
      typeof(ParallelHazardGuards).Module,
      skipVisibility: true);
    ILGenerator il = dm.GetILGenerator();
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Call, allocNew);
    il.Emit(OpCodes.Box, structType);
    il.Emit(OpCodes.Ret);
    return dm.CreateDelegate<Func<int, object>>();
  }

  private static Func<int, object> BuildAllocInstance(
    Type structType,
    MethodInfo initMethod) {
    var dm = new DynamicMethod(
      $"PE_PF_Alloc_{structType.Name}",
      typeof(object),
      new[] { typeof(int) },
      typeof(ParallelHazardGuards).Module,
      skipVisibility: true);
    ILGenerator il = dm.GetILGenerator();
    LocalBuilder loc = il.DeclareLocal(structType);
    il.Emit(OpCodes.Ldloca, loc);
    il.Emit(OpCodes.Initobj, structType);
    il.Emit(OpCodes.Ldloca, loc);
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Call, initMethod);
    il.Emit(OpCodes.Ldloc, loc);
    il.Emit(OpCodes.Box, structType);
    il.Emit(OpCodes.Ret);
    return dm.CreateDelegate<Func<int, object>>();
  }

  private static TryPrepareFastDelegate BuildTryPrepareFast(
    Type pfType,
    Type batchType,
    Type stateType,
    Type outputType,
    Type gridJobType,
    Type mapGridReqType,
    FieldInfo mapDataField,
    FieldInfo cachedTickField,
    FieldInfo lastGatherField,
    FieldInfo scheduledPathJobsField,
    MethodInfo schedListCount,
    FieldInfo gridJobLookupField,
    MethodInfo lookupTryGet,
    FieldInfo gridJobHandleField,
    MethodInfo jobIsCompleted,
    MethodInfo gridReqFor,
    MethodInfo hasNoDeltasHelper,
    MethodInfo getDoorJob,
    MethodInfo managedJobRun,
    MethodInfo paramPathJob,
    MethodInfo paramMapDataPathJob) {
    var dm = new DynamicMethod(
      "PE_PF_TryPrepareFast",
      typeof(bool),
      new[] {
        typeof(PathFinder),
        typeof(PathRequest),
        typeof(object),
        typeof(object),
        typeof(object),
        typeof(int),
        typeof(PathFinderJob).MakeByRefType()
      },
      typeof(ParallelHazardGuards).Module,
      skipVisibility: true);

    ILGenerator il = dm.GetILGenerator();
    LocalBuilder mapDataLoc = il.DeclareLocal(typeof(PathFinderMapData));
    LocalBuilder gridReqLoc = il.DeclareLocal(mapGridReqType);
    LocalBuilder gridJobLoc = il.DeclareLocal(gridJobType);
    LocalBuilder jobLoc = il.DeclareLocal(typeof(PathFinderJob));
    LocalBuilder doorJobLoc = il.DeclareLocal(typeof(ManagedJob));
    Label staleLabel = il.DefineLabel();

    // if (pf.cachedTick != currentTick) return false;
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldfld, cachedTickField);
    il.Emit(OpCodes.Ldarg_S, 5);
    il.Emit(OpCodes.Bne_Un, staleLabel);

    // mapData = pf.mapData;
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldfld, mapDataField);
    il.Emit(OpCodes.Stloc, mapDataLoc);

    // if (mapData.lastGatherTick != currentTick) return false;
    il.Emit(OpCodes.Ldloc, mapDataLoc);
    il.Emit(OpCodes.Ldfld, lastGatherField);
    il.Emit(OpCodes.Ldarg_S, 5);
    il.Emit(OpCodes.Bne_Un, staleLabel);

    // if (pf.scheduledPathJobs.Count != 0) return false;
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldfld, scheduledPathJobsField);
    il.Emit(OpCodes.Callvirt, schedListCount);
    il.Emit(OpCodes.Brtrue, staleLabel);

    // if (!HasNoPendingMapDeltas(pf, mapData)) return false;
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldloc, mapDataLoc);
    il.Emit(OpCodes.Call, hasNoDeltasHelper);
    il.Emit(OpCodes.Brfalse, staleLabel);

    // gridReq = MapGridRequest.For(req);
    il.Emit(OpCodes.Ldarg_1);
    il.Emit(OpCodes.Call, gridReqFor);
    il.Emit(OpCodes.Stloc, gridReqLoc);

    // if (!pf.gridJobLookup.TryGetValue(gridReq, out gridJob)) return false;
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldfld, gridJobLookupField);
    il.Emit(OpCodes.Ldloc, gridReqLoc);
    il.Emit(OpCodes.Ldloca, gridJobLoc);
    il.Emit(OpCodes.Callvirt, lookupTryGet);
    il.Emit(OpCodes.Brfalse, staleLabel);

    // if (!gridJob.handle.IsCompleted) return false;
    il.Emit(OpCodes.Ldloca, gridJobLoc);
    il.Emit(OpCodes.Ldflda, gridJobHandleField);
    il.Emit(OpCodes.Call, jobIsCompleted);
    il.Emit(OpCodes.Brfalse, staleLabel);

    // Run door/provider/pawn-block job into exclusive rented stateBox.
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldarg_1);
    il.Emit(OpCodes.Ldarg_2);
    il.Emit(OpCodes.Unbox, stateType);
    il.Emit(OpCodes.Call, getDoorJob);
    il.Emit(OpCodes.Stloc, doorJobLoc);
    il.Emit(OpCodes.Ldloca, doorJobLoc);
    il.Emit(OpCodes.Call, managedJobRun);

    // job = default;
    il.Emit(OpCodes.Ldloca, jobLoc);
    il.Emit(OpCodes.Initobj, typeof(PathFinderJob));

    // pf.ParameterizePathJob(ref job, ref gridReq, ref output, ref state,
    //   ref batch, ref gridJob, req);
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldloca, jobLoc);
    il.Emit(OpCodes.Ldloca, gridReqLoc);
    il.Emit(OpCodes.Ldarg_3);
    il.Emit(OpCodes.Unbox, outputType);
    il.Emit(OpCodes.Ldarg_2);
    il.Emit(OpCodes.Unbox, stateType);
    il.Emit(OpCodes.Ldarg_S, 4);
    il.Emit(OpCodes.Unbox, batchType);
    il.Emit(OpCodes.Ldloca, gridJobLoc);
    il.Emit(OpCodes.Ldarg_1);
    il.Emit(OpCodes.Call, paramPathJob);

    // mapData.ParameterizePathJob(ref job);
    il.Emit(OpCodes.Ldloc, mapDataLoc);
    il.Emit(OpCodes.Ldloca, jobLoc);
    il.Emit(OpCodes.Callvirt, paramMapDataPathJob);

    // out job = jobLoc; return true;
    il.Emit(OpCodes.Ldarg_S, 6);
    il.Emit(OpCodes.Ldloc, jobLoc);
    il.Emit(OpCodes.Stobj, typeof(PathFinderJob));
    il.Emit(OpCodes.Ldc_I4_1);
    il.Emit(OpCodes.Ret);

    il.MarkLabel(staleLabel);
    il.Emit(OpCodes.Ldarg_S, 6);
    il.Emit(OpCodes.Initobj, typeof(PathFinderJob));
    il.Emit(OpCodes.Ldc_I4_0);
    il.Emit(OpCodes.Ret);

    return dm.CreateDelegate<TryPrepareFastDelegate>();
  }

  private static RefreshAndPrepareDelegate BuildRefreshAndPrepare(
    Type pfType,
    Type batchType,
    Type stateType,
    Type outputType,
    Type gridJobType,
    Type mapGridReqType,
    FieldInfo mapDataField,
    FieldInfo gridJobLookupField,
    MethodInfo lookupTryGet,
    FieldInfo gridJobHandleField,
    MethodInfo jobComplete,
    MethodInfo gridReqFor,
    MethodInfo forceComplete,
    MethodInfo gatherData,
    MethodInfo recycleGrid,
    MethodInfo scheduleGrid,
    MethodInfo ensureCached,
    MethodInfo getDoorJob,
    MethodInfo managedJobRun,
    MethodInfo paramPathJob,
    MethodInfo paramMapDataPathJob) {
    var dm = new DynamicMethod(
      "PE_PF_RefreshAndPrepare",
      typeof(void),
      new[] {
        typeof(PathFinder),
        typeof(PathRequest),
        typeof(PathRequest[]),
        typeof(object),
        typeof(object),
        typeof(object),
        typeof(PathFinderJob).MakeByRefType()
      },
      typeof(ParallelHazardGuards).Module,
      skipVisibility: true);

    ILGenerator il = dm.GetILGenerator();
    LocalBuilder mapDataLoc = il.DeclareLocal(typeof(PathFinderMapData));
    LocalBuilder gridReqLoc = il.DeclareLocal(mapGridReqType);
    LocalBuilder gridJobLoc = il.DeclareLocal(gridJobType);
    LocalBuilder defaultHandleLoc = il.DeclareLocal(typeof(JobHandle));
    LocalBuilder jobLoc = il.DeclareLocal(typeof(PathFinderJob));
    LocalBuilder doorJobLoc = il.DeclareLocal(typeof(ManagedJob));
    Label noRecycleLabel = il.DefineLabel();
    Label haveGridLabel = il.DefineLabel();

    // pf.ForceCompleteScheduledJobs();
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Call, forceComplete);

    // mapData = pf.mapData;
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldfld, mapDataField);
    il.Emit(OpCodes.Stloc, mapDataLoc);

    // if (mapData.GatherData(singleReq)) pf.RecycleGridJobData();
    il.Emit(OpCodes.Ldloc, mapDataLoc);
    il.Emit(OpCodes.Ldarg_2);
    il.Emit(OpCodes.Callvirt, gatherData);
    il.Emit(OpCodes.Brfalse, noRecycleLabel);
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Call, recycleGrid);
    il.MarkLabel(noRecycleLabel);

    // gridReq = MapGridRequest.For(req);
    il.Emit(OpCodes.Ldarg_1);
    il.Emit(OpCodes.Call, gridReqFor);
    il.Emit(OpCodes.Stloc, gridReqLoc);

    // if (!pf.gridJobLookup.TryGetValue(gridReq, out gridJob))
    //   gridJob = pf.ScheduleGridJob(req, default);
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldfld, gridJobLookupField);
    il.Emit(OpCodes.Ldloc, gridReqLoc);
    il.Emit(OpCodes.Ldloca, gridJobLoc);
    il.Emit(OpCodes.Callvirt, lookupTryGet);
    il.Emit(OpCodes.Brtrue, haveGridLabel);

    il.Emit(OpCodes.Ldloca, defaultHandleLoc);
    il.Emit(OpCodes.Initobj, typeof(JobHandle));
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldarg_1);
    il.Emit(OpCodes.Ldloc, defaultHandleLoc);
    il.Emit(OpCodes.Call, scheduleGrid);
    il.Emit(OpCodes.Stloc, gridJobLoc);

    il.MarkLabel(haveGridLabel);
    // gridJob.handle.Complete();
    il.Emit(OpCodes.Ldloca, gridJobLoc);
    il.Emit(OpCodes.Ldflda, gridJobHandleField);
    il.Emit(OpCodes.Call, jobComplete);

    // pf.EnsureDoorsPawnsCached();
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Call, ensureCached);

    // Run door/provider/pawn-block job into exclusive rented stateBox.
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldarg_1);
    il.Emit(OpCodes.Ldarg_3);
    il.Emit(OpCodes.Unbox, stateType);
    il.Emit(OpCodes.Call, getDoorJob);
    il.Emit(OpCodes.Stloc, doorJobLoc);
    il.Emit(OpCodes.Ldloca, doorJobLoc);
    il.Emit(OpCodes.Call, managedJobRun);

    // job = default;
    il.Emit(OpCodes.Ldloca, jobLoc);
    il.Emit(OpCodes.Initobj, typeof(PathFinderJob));

    // pf.ParameterizePathJob(ref job, ref gridReq, ref output, ref state,
    //   ref batch, ref gridJob, req);
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldloca, jobLoc);
    il.Emit(OpCodes.Ldloca, gridReqLoc);
    il.Emit(OpCodes.Ldarg_S, 4);
    il.Emit(OpCodes.Unbox, outputType);
    il.Emit(OpCodes.Ldarg_3);
    il.Emit(OpCodes.Unbox, stateType);
    il.Emit(OpCodes.Ldarg_S, 5);
    il.Emit(OpCodes.Unbox, batchType);
    il.Emit(OpCodes.Ldloca, gridJobLoc);
    il.Emit(OpCodes.Ldarg_1);
    il.Emit(OpCodes.Call, paramPathJob);

    // mapData.ParameterizePathJob(ref job);
    il.Emit(OpCodes.Ldloc, mapDataLoc);
    il.Emit(OpCodes.Ldloca, jobLoc);
    il.Emit(OpCodes.Callvirt, paramMapDataPathJob);

    il.Emit(OpCodes.Ldarg_S, 6);
    il.Emit(OpCodes.Ldloc, jobLoc);
    il.Emit(OpCodes.Stobj, typeof(PathFinderJob));
    il.Emit(OpCodes.Ret);

    return dm.CreateDelegate<RefreshAndPrepareDelegate>();
  }

  private static EmitOrNotFoundDelegate BuildEmitOrNotFound(
    Type outputType,
    FieldInfo outputPathField,
    MethodInfo pathLength,
    MethodInfo emitPath,
    MethodInfo notFoundGetter,
    MethodInfo reqResolve) {
    var dm = new DynamicMethod(
      "PE_PF_EmitOrNotFound",
      typeof(PawnPath),
      new[] { typeof(PathFinder), typeof(PathRequest), typeof(object) },
      typeof(ParallelHazardGuards).Module,
      skipVisibility: true);
    ILGenerator il = dm.GetILGenerator();
    Label foundLabel = il.DefineLabel();

    // if (output.path.Length == 0) {
    //   req.Resolve(PawnPath.NotFound);
    //   return PawnPath.NotFound;
    // }
    il.Emit(OpCodes.Ldarg_2);
    il.Emit(OpCodes.Unbox, outputType);
    il.Emit(OpCodes.Ldflda, outputPathField);
    il.Emit(OpCodes.Call, pathLength);
    il.Emit(OpCodes.Brtrue, foundLabel);

    il.Emit(OpCodes.Ldarg_1);
    il.Emit(OpCodes.Call, notFoundGetter);
    il.Emit(OpCodes.Callvirt, reqResolve);
    il.Emit(OpCodes.Call, notFoundGetter);
    il.Emit(OpCodes.Ret);

    // return pf.EmitPath(ref output);
    il.MarkLabel(foundLabel);
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldarg_2);
    il.Emit(OpCodes.Unbox, outputType);
    il.Emit(OpCodes.Call, emitPath);
    il.Emit(OpCodes.Ret);

    return dm.CreateDelegate<EmitOrNotFoundDelegate>();
  }

  private static bool HasNoPendingMapDeltas(
    PathFinder pf,
    PathFinderMapData mapData) {
    Coordinator coord = GetCoordinator(pf);
    coord.DeltaLock.Enter();
    try {
      return _mapDataCellDeltasRef!(mapData).Count == 0 &&
        _mapDataCellRectDeltasRef!(mapData).Count == 0;
    } finally {
      coord.DeltaLock.Exit();
    }
  }

  private static bool PrefixFindPathNowTask(
    PathFinder __instance,
    IntVec3 start,
    LocalTargetInfo dest,
    TraverseParms traverseParms,
    PathFinderCostTuning? tuning,
    PathEndMode peMode,
    PathRequest.IPathGridCustomizer? customizer,
    ref PawnPath __result) {
    if (!_pathFinderTaskParallelEnabled ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      return true;
    }

    if (_pfDisposedRef!(__instance)) {
      __result = PawnPath.NotFound;
      return false;
    }

    PathRequest req = __instance.CreateRequest(
      start, dest, null, traverseParms, tuning, peMode,
      traverseParms.pawn, customizer);
    if (!req.Validate()) {
      __result = PawnPath.NotFound;
      return false;
    }

    Map map = _pfMapRef!(__instance);
    int numCells = map.cellIndices.NumGridCells;
    Coordinator coord = GetCoordinator(__instance);
    int currentTick = GenTicks.TicksGame;

    using var lease = coord.Rent(
      () => _allocBatch!(numCells),
      () => _allocState!(numCells),
      () => _allocOutput!(numCells));

    PathFinderJob job = default;
    bool holdingDataRead = false;
    bool holdingSimLock = false;
    try {
      // Strict lock order: Level 1 (SimulationLock) -> Level 2 (DataLock).
      SimulationLock.Enter();
      holdingSimLock = true;
      coord.DataLock.EnterReadLock();
      holdingDataRead = true;

      bool prepared = _tryPrepareFast!(
        __instance, req, lease.State, lease.Output, lease.Batch,
        currentTick, out job);

      if (prepared) {
        coord.RecordReadFastPathHit();
      } else {
        // Stale snapshot or uncached cost grid: refresh under Level 1 ->
        // Level 2 write lock, then step back down to Level 2 read lock.
        coord.DataLock.ExitReadLock();
        holdingDataRead = false;

        PathRequest[] singleReq =
          _workerSinglePathRequest ??= new PathRequest[1];
        singleReq[0] = req;
        coord.DataLock.EnterWriteLock();
        try {
          _refreshAndPrepare!(
            __instance, req, singleReq, lease.State, lease.Output,
            lease.Batch, out job);
          coord.RecordPrepRefresh();
        } finally {
          singleReq[0] = null!;
          coord.DataLock.ExitWriteLock();
        }

        coord.DataLock.EnterReadLock();
        holdingDataRead = true;
      }

      // Release Level 1 BEFORE running A* so multiple worker threads execute
      // PathFinderJob.Execute() concurrently across cores under Level 2 read.
      SimulationLock.Exit();
      holdingSimLock = false;

      coord.RecordSearchStart();
      try {
        job.Execute();
      } finally {
        coord.RecordSearchEnd();
      }

      int peak = coord.PeakConcurrentSearches;
      while (true) {
        int observed = Volatile.Read(ref _lastObservedPeakPathSearches);
        if (peak <= observed) {
          break;
        }
        if (Interlocked.CompareExchange(
            ref _lastObservedPeakPathSearches, peak, observed) == observed) {
          break;
        }
      }
    } finally {
      if (holdingDataRead) {
        coord.DataLock.ExitReadLock();
      }
      if (holdingSimLock) {
        SimulationLock.Exit();
      }
    }

    // EmitPath allocates PawnPath via Level 3 PawnPathPoolLock with no
    // Level 1 or Level 2 lock held.
    __result = _emitOrNotFound!(__instance, req, lease.Output);
    return false;
  }

  // ---- Lock handlers for queue, tick, dispose, and delta lists ----

  private static void EnterPathQueueLock(
    PathFinder __instance,
    out Lock? __state) {
    if ((!ParallelTickContext.IsWorkerThread &&
         !ParallelTickContext.InParallelPhase) ||
        __instance == null) {
      __state = null;
      return;
    }
    Lock gate = GetCoordinator(__instance).QueueLock;
    gate.Enter();
    __state = gate;
  }

  private static void ExitPathQueueLock(Lock? __state) {
    __state?.Exit();
  }

  private static void EnterPathFinderWrite(
    PathFinder __instance,
    out Coordinator? __state) {
    if ((!ParallelTickContext.IsWorkerThread &&
         !ParallelTickContext.InParallelPhase) ||
        __instance == null) {
      __state = null;
      return;
    }
    Coordinator coord = GetCoordinator(__instance);
    SimulationLock.Enter();
    try {
      coord.DataLock.EnterWriteLock();
    } catch {
      SimulationLock.Exit();
      throw;
    }
    __state = coord;
  }

  private static void ExitPathFinderWrite(Coordinator? __state) {
    if (__state == null) {
      return;
    }
    try {
      __state.DataLock.ExitWriteLock();
    } finally {
      SimulationLock.Exit();
    }
  }

  private static void PrefixPathFinderDispose(
    PathFinder __instance,
    out Coordinator? __state) {
    if (__instance == null) {
      __state = null;
      return;
    }
    if (!PathCoordinators.TryGetValue(__instance, out Coordinator? coord)) {
      __state = null;
      return;
    }
    SimulationLock.Enter();
    try {
      coord.DataLock.EnterWriteLock();
    } catch {
      SimulationLock.Exit();
      throw;
    }
    coord.DrainAndDispose();
    __state = coord;
  }

  private static void EnterMapDataDeltaLock(
    PathFinderMapData __instance,
    out Lock? __state) {
    if ((!ParallelTickContext.IsWorkerThread &&
         !ParallelTickContext.InParallelPhase) ||
        __instance == null ||
        !MapDataCoordinators.TryGetValue(
          __instance, out Coordinator? coord)) {
      __state = null;
      return;
    }
    coord.DeltaLock.Enter();
    __state = coord.DeltaLock;
  }

  private static void ExitMapDataDeltaLock(Lock? __state) {
    __state?.Exit();
  }
}
