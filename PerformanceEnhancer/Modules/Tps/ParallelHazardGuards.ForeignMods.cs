using System.Collections;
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
/// Thread-safety interoperability guards for third-party mods that maintain
/// non-thread-safe caches or recursion guards touched during parallel pawn
/// ticks.
/// </summary>
internal static partial class ParallelHazardGuards {
  private const int AutoTurretsLoopGuardLimit = 40;
  private static HashSet<MethodBase>? _autoTurretsReported;

  private static FieldInfo? _mgBeautyCurPawnField;
  private static AccessTools.FieldRef<Pawn?>? _mgBeautyCurPawnRef;
  private static FieldInfo? _bulkLoadUnloadFlagField;
  private static AccessTools.FieldRef<bool>? _bulkLoadUnloadFlagRef;
  private static AccessTools.FieldRef<Thing, sbyte>? _thingMapIndexRef;
  private static Action<Pawn, ITrader>? _findAndTradeDoTrade;
  private static Action<Pawn>? _findAndTradeDoTradeShips;

  [ThreadStatic]
  private static Pawn? _workerBeautyCurPawn;

  [ThreadStatic]
  private static bool _workerBulkLoadUnloadFlag;

  [ThreadStatic]
  private static Dictionary<MethodBase, int>? _workerLoopGuardDepth;

  private static FieldInfo? _omniDomeLastMapField;
  private static FieldInfo? _omniDomeLastManagerField;
  private static Type? _omniDomeManagerType;
  private static AccessTools.FieldRef<Map?>? _omniDomeLastMapRef;
  private static Func<object?>? _omniDomeLastManagerGetter;
  private static Action<object?>? _omniDomeLastManagerSetter;
  private static Func<object, ICollection?>? _getOmniDomeNetworks;
  private static Func<object, Array?>? _getOmniDomeNetworkCache;
  private static Func<object, IntVec3>? _getOmniDomeCacheSize;

  private static Func<object, bool>? _getOmniIntCacheDirty;
  private static Func<object, Array?>? _getOmniIntCellCache;

  [ThreadStatic]
  private static Map? _workerOmniDomeLastMap;

  [ThreadStatic]
  private static object? _workerOmniDomeLastManager;

  private static int PatchForeignModSafety(Harmony harmony) {
    int count = 0;
    count += PatchMissileGirlTempCacheSafety(harmony);
    count += PatchMissileGirlBeautyCurPawnSafety(harmony);
    count += PatchForeignCombatTargetingSafety(harmony);
    count += PatchMvcfManagedVerbSafety(harmony);
    count += PatchAutoTurretsLoopGuardSafety(harmony);
    count += PatchOmniCrafterSightSafety(harmony);
    count += PatchOmniCrafterDomeAndInterceptorSafety(harmony);
    count += PatchPickUpAndHaulSafety(harmony);
    count += PatchReplaceStuffSafety(harmony);
    count += PatchWorkRolesSafety(harmony);
    count += PatchPuahSharedStorageSafety(harmony);
    count += PatchMoreMechanoidsWorkModesSafety(harmony);
    count += PatchFindAndTradeSafety(harmony);
    count += PatchBulkLoadForTransportersSafety(harmony);
    count += PatchUltimateGeneMachineSafety(harmony);
    return count;
  }

  private static void ClearWorkerForeignBuffers() {
    _workerBeautyCurPawn = null;
    _workerBulkLoadUnloadFlag = false;
    _workerOmniDomeLastMap = null;
    _workerOmniDomeLastManager = null;
    Dictionary<MethodBase, int>? depths = _workerLoopGuardDepth;
    if (depths != null && depths.Count > 0) {
      depths.Clear();
    }
  }

  // ---- Missile Girl (vr.missilegirl): non-thread-safe temp dictionary ----

  private static int PatchMissileGirlTempCacheSafety(Harmony harmony) {
    Type? mgTemp = AccessTools.TypeByName(
      "MissileGirl.Optimizations.GenTemperature_Patch");
    if (mgTemp == null) {
      return 0;
    }
    return PatchWrappedSimulationLock(
      harmony,
      typeof(GenTemperature),
      nameof(GenTemperature.ComfortableTemperatureRange),
      new[] { typeof(Pawn) });
  }

  // ---- Missile Girl (vr.missilegirl): BeautyUtility_Patch.curPawn ----

  private static int PatchMissileGirlBeautyCurPawnSafety(Harmony harmony) {
    Type? beautyPatch = AccessTools.TypeByName(
      "MissileGirl.Patches.BeautyUtility_Patch");
    if (beautyPatch == null) {
      return 0;
    }

    FieldInfo? curPawnField = AccessTools.Field(beautyPatch, "curPawn");
    if (curPawnField == null ||
        !curPawnField.IsStatic ||
        curPawnField.FieldType != typeof(Pawn)) {
      return 0;
    }

    const BindingFlags nestedFlags =
      BindingFlags.Public | BindingFlags.NonPublic;
    Type? fillPatch = beautyPatch.GetNestedType(
      "BeautyUtility_FillBeautyRelevantCells_Patch", nestedFlags);
    Type? needsPatch = beautyPatch.GetNestedType(
      "Pawn_NeedsTracker_Patch", nestedFlags);
    if (fillPatch == null || needsPatch == null) {
      return 0;
    }

    MethodInfo? getSample = AccessTools.Method(
      fillPatch, "GetSampleNumCells", Type.EmptyTypes);
    MethodInfo? prefix = AccessTools.Method(
      needsPatch, "Prefix", new[] { typeof(Pawn_NeedsTracker) });
    MethodInfo? finalizer = AccessTools.Method(
      needsPatch, "Finalizer", new[] { typeof(Exception) });
    if (getSample == null || prefix == null || finalizer == null) {
      return 0;
    }

    _mgBeautyCurPawnField = curPawnField;
    _mgBeautyCurPawnRef =
      AccessTools.StaticFieldRefAccess<Pawn?>(curPawnField);

    // Isolate MissileGirl's static curPawn per worker thread so concurrent
    // NeedsTrackerTickInterval Finalizers cannot null it between
    // GetSampleNumCells's null check and curPawn.InBed().
    var transpiler = new HarmonyMethod(
      typeof(ParallelHazardGuards),
      nameof(TranspileMissileGirlBeautyCurPawn));
    harmony.Patch(getSample, transpiler: transpiler);
    harmony.Patch(prefix, transpiler: transpiler);
    harmony.Patch(finalizer, transpiler: transpiler);
    return 3;
  }

  private static IEnumerable<CodeInstruction>
    TranspileMissileGirlBeautyCurPawn(
      IEnumerable<CodeInstruction> instructions) {
    FieldInfo field = _mgBeautyCurPawnField!;
    MethodInfo getter = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(GetMissileGirlBeautyCurPawn));
    MethodInfo setter = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(SetMissileGirlBeautyCurPawn));
    foreach (CodeInstruction instr in instructions) {
      if (instr.opcode == OpCodes.Ldsfld && Equals(instr.operand, field)) {
        yield return new CodeInstruction(OpCodes.Call, getter) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      if (instr.opcode == OpCodes.Stsfld && Equals(instr.operand, field)) {
        yield return new CodeInstruction(OpCodes.Call, setter) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
  }

  private static Pawn? GetMissileGirlBeautyCurPawn() =>
    ParallelTickContext.IsWorkerThread
      ? _workerBeautyCurPawn
      : _mgBeautyCurPawnRef!();

  private static void SetMissileGirlBeautyCurPawn(Pawn? pawn) {
    if (ParallelTickContext.IsWorkerThread) {
      _workerBeautyCurPawn = pawn;
      return;
    }
    _mgBeautyCurPawnRef!() = pawn;
  }

  // ---- VEF / MVCF auto-attack & target-finder state ----

  private static int PatchForeignCombatTargetingSafety(Harmony harmony) {
    Type? mvcf = AccessTools.TypeByName("MVCF.Utilities.TargetFinder");
    Type? vefHostility = AccessTools.TypeByName(
      "VEF.Weapons.VanillaExpandedFramework_" +
      "JobGiver_ConfigurableHostilityResponse_" +
      "TryGetAttackNearbyEnemyJob_Patch");
    Type? vefWait = AccessTools.TypeByName(
      "VEF.Weapons.VanillaExpandedFramework_" +
      "JobDriver_Wait_CheckForAutoAttack_Patch");
    if (mvcf == null && vefHostility == null && vefWait == null) {
      return 0;
    }

    int count = 0;
    FieldInfo? mapIndexField = AccessTools.Field(
      typeof(Thing), "mapIndexOrState");
    if (_thingMapIndexRef == null &&
        mapIndexField != null &&
        mapIndexField.FieldType == typeof(sbyte)) {
      _thingMapIndexRef =
        AccessTools.FieldRefAccess<Thing, sbyte>("mapIndexOrState");
    }

    // Note: JobGiver_ConfigurableHostilityResponse.TryGetAttackNearbyEnemyJob
    // is already wrapped unconditionally in PatchStaticAiFindersSafety.
    // Validate pawn/driver/job state lock-free before acquiring
    // SimulationLock, then re-validate under the lock so concurrent Kill,
    // DeSpawn, Destroy, or job transitions between DriverTickInterval's
    // lock-free staleness check and CheckForAutoAttack never throw NREs
    // on torn-down components (e.g. pawn.stances, pawn.Map, driver.job).
    count += PatchWrappedGuardByName(
      harmony,
      typeof(JobDriver_Wait),
      "CheckForAutoAttack",
      Type.EmptyTypes,
      nameof(PrefixCheckForAutoAttack),
      nameof(ExitSimulationLock));
    if (mvcf != null) {
      count += PatchMethodsWrappedSimulationLock(
        harmony,
        mvcf,
        "BestAttackTarget",
        "BestAttackTarget_Replacement",
        "BestShootTargetFromCurrentPosition_Replacement");
    }
    return count;
  }

  private static bool PrefixCheckForAutoAttack(
    JobDriver_Wait? __instance,
    out bool __state) {
    if (!ParallelTickContext.IsWorkerThread) {
      __state = false;
      return true;
    }

    // Lock-free fast exit so dead, despawned, torn-down, or stale-job
    // pawns never contend on SimulationLock.
    if (!IsAutoAttackDriverValid(__instance, requireMapCheck: false)) {
      __state = false;
      return false;
    }

    SimulationLock.Enter();
    __state = true;
    // Re-validate under SimulationLock to close the TOCTOU window
    // against concurrent Kill/DeSpawn/Destroy/StartJob/EndCurrentJob.
    if (!IsAutoAttackDriverValid(__instance, requireMapCheck: true)) {
      return false;
    }
    return true;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static bool IsAutoAttackDriverValid(
    JobDriver_Wait? driver,
    bool requireMapCheck) {
    if (driver == null || driver.ended) {
      return false;
    }
    Job? job = driver.job;
    Pawn? pawn = driver.pawn;
    if (job == null || pawn == null) {
      return false;
    }

    // Read mapIndexOrState once outside SimulationLock to avoid
    // Thing.get_Map()'s double-read ArgumentOutOfRangeException race.
    if (_thingMapIndexRef != null && _thingMapIndexRef(pawn) < 0) {
      return false;
    }
    if (requireMapCheck && (!pawn.Spawned || pawn.Map == null)) {
      return false;
    }

    Pawn_HealthTracker? health = pawn.health;
    Pawn_StanceTracker? stances = pawn.stances;
    if (health == null ||
        health.hediffSet == null ||
        health.Dead ||
        pawn.kindDef == null ||
        stances == null ||
        stances.stunner == null ||
        stances.curStance == null) {
      return false;
    }

    return pawn.CurJob == job;
  }

  // ---- MVCF.Utilities.ManagedVerbUtility.ManagedVerb ----

  private static int PatchMvcfManagedVerbSafety(Harmony harmony) {
    Type? util = AccessTools.TypeByName("MVCF.Utilities.ManagedVerbUtility");
    if (util == null) {
      return 0;
    }
    return PatchWrappedSimulationLock(
      harmony, util, "ManagedVerb", new[] { typeof(Verb) });
  }

  // ---- AutoTurrets.LoopGuard non-thread-safe recursion dictionary ----

  private static int PatchAutoTurretsLoopGuardSafety(Harmony harmony) {
    Type? loopGuard = AccessTools.TypeByName("AutoTurrets.LoopGuard");
    if (loopGuard == null) {
      return 0;
    }
    FieldInfo? reportedField = AccessTools.Field(loopGuard, "reported");
    _autoTurretsReported =
      reportedField?.GetValue(null) as HashSet<MethodBase>
      ?? new HashSet<MethodBase>();

    Type patch = typeof(ParallelHazardGuards);
    int count = 0;
    count += HarmonyPatchHelper.PatchOptional(
      harmony, loopGuard, "Prefix", new[] { typeof(MethodBase) }, patch,
      prefix: nameof(PrefixAutoTurretsLoopGuard));
    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      loopGuard,
      "Finalizer",
      new[] { typeof(MethodBase), typeof(Exception) },
      patch,
      prefix: nameof(PrefixAutoTurretsLoopGuardFinalizer));
    return count;
  }

  private static bool PrefixAutoTurretsLoopGuard(
    MethodBase __0,
    ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread || __0 == null) {
      return true;
    }
    Dictionary<MethodBase, int> depths =
      _workerLoopGuardDepth ??= new Dictionary<MethodBase, int>();
    depths.TryGetValue(__0, out int depth);
    depth++;
    depths[__0] = depth;
    if (depth <= AutoTurretsLoopGuardLimit) {
      __result = true;
      return false;
    }
    if (depth == AutoTurretsLoopGuardLimit + 1) {
      bool shouldReport;
      LoopGuardReportedLock.Enter();
      try {
        shouldReport = _autoTurretsReported!.Add(__0);
      } finally {
        LoopGuardReportedLock.Exit();
      }
      if (shouldReport) {
        string stack = Environment.StackTrace;
        if (stack.Length > 6000) {
          stack = stack.Substring(0, 6000);
        }
        string owner = __0.DeclaringType?.Name ?? "";
        string msg =
          $"[Auto Turrets] endless loop stopped in {owner}." +
          $"{__0.Name} – the game would have crashed. " +
          $"Please send this to Bolek98:\n{stack}";
        ParallelPawnTickModule.CommitQueue.Enqueue(() => Log.Error(msg));
      }
    }
    __result = false;
    return false;
  }

  private static bool PrefixAutoTurretsLoopGuardFinalizer(
    MethodBase __0,
    Exception __1,
    ref Exception __result) {
    if (!ParallelTickContext.IsWorkerThread || __0 == null) {
      return true;
    }
    Dictionary<MethodBase, int>? depths = _workerLoopGuardDepth;
    if (depths != null && depths.TryGetValue(__0, out int depth)) {
      if (depth <= 1) {
        depths.Remove(__0);
      } else {
        depths[__0] = depth - 1;
      }
    }
    __result = __1;
    return false;
  }

  // ---- FullyAutomaticOmniCrafter.PhantomWallSightHelper ----

  private static int PatchOmniCrafterSightSafety(Harmony harmony) {
    Type? helper = AccessTools.TypeByName(
      "FullyAutomaticOmniCrafter.PhantomWallSightHelper");
    if (helper == null) {
      return 0;
    }
    int count = 0;
    count += PatchSimulationLockOverloads(harmony, helper, "CanSeeThrough");
    count += PatchSimulationLockOverloads(
      harmony, helper, "TryFindShootLineThrough");
    return count;
  }

  // ---- FullyAutomaticOmniCrafter dome/interceptor cache concurrency ----

  private static int PatchOmniCrafterDomeAndInterceptorSafety(
    Harmony harmony) {
    int count = 0;
    count += PatchOmniDomeNetworkManagerSafety(harmony);
    count += PatchOmniInterceptorTrackerSafety(harmony);
    return count;
  }

  private static int PatchOmniDomeNetworkManagerSafety(Harmony harmony) {
    Type? manager = AccessTools.TypeByName(
      "FullyAutomaticOmniCrafter.OmniForceFieldDomeNetworkManager");
    if (manager == null) {
      return 0;
    }

    int count = 0;

    // Replace static lastMap/lastManager cache with per-worker TLS so
    // concurrent multi-map CanHitTargetFrom postfixes stay wait-free and
    // never observe another map's dome manager.
    FieldInfo? lastMapField = AccessTools.Field(manager, "lastMap");
    FieldInfo? lastManagerField = AccessTools.Field(manager, "lastManager");
    MethodInfo? getInstance = AccessTools.Method(
      manager, "GetInstance", new[] { typeof(Map) });
    if (lastMapField != null &&
        lastMapField.IsStatic &&
        lastMapField.FieldType == typeof(Map) &&
        lastManagerField != null &&
        lastManagerField.IsStatic &&
        lastManagerField.FieldType == manager &&
        getInstance != null) {
      _omniDomeLastMapField = lastMapField;
      _omniDomeLastManagerField = lastManagerField;
      _omniDomeManagerType = manager;
      _omniDomeLastMapRef =
        AccessTools.StaticFieldRefAccess<Map?>(lastMapField);
      _omniDomeLastManagerGetter =
        CreateStaticObjectFieldGetter(lastManagerField);
      _omniDomeLastManagerSetter =
        CreateStaticObjectFieldSetter(lastManagerField);
      harmony.Patch(
        getInstance,
        transpiler: new HarmonyMethod(
          typeof(ParallelHazardGuards),
          nameof(TranspileOmniDomeGetInstance)));
      count++;
    }

    // Writers acquire Level 1 -> Level 3 write lock because
    // RebuildRegionsAndRooms calls RegionAndRoomUpdater.
    count += PatchMethodsWrappedGuard(
      harmony,
      manager,
      nameof(EnterSimAndOmniDomeWrite),
      nameof(ExitSimAndOmniDomeWrite),
      "Register",
      "Deregister",
      "RebuildNetworks",
      "RebuildRegionsAndRooms");

    FieldInfo? networksField = AccessTools.Field(manager, "networks");
    FieldInfo? cacheField = AccessTools.Field(manager, "networkCache");
    FieldInfo? cacheSizeField = AccessTools.Field(manager, "cacheSize");
    MethodInfo? tryGet = AccessTools.Method(manager, "TryGetNetworkAt");
    if (tryGet != null) {
      if (networksField != null &&
          cacheField != null &&
          cacheSizeField != null &&
          typeof(ICollection).IsAssignableFrom(networksField.FieldType) &&
          cacheField.FieldType.IsArray &&
          cacheSizeField.FieldType == typeof(IntVec3)) {
        _getOmniDomeNetworks =
          CreateTypedFieldGetter<ICollection?>(manager, networksField);
        _getOmniDomeNetworkCache =
          CreateTypedFieldGetter<Array?>(manager, cacheField);
        _getOmniDomeCacheSize =
          CreateTypedFieldGetter<IntVec3>(manager, cacheSizeField);
        harmony.Patch(
          tryGet,
          prefix: new HarmonyMethod(
            typeof(ParallelHazardGuards),
            nameof(PrefixOmniDomeTryGetNetworkAt)) {
            priority = Priority.First
          },
          finalizer: new HarmonyMethod(
            typeof(ParallelHazardGuards),
            nameof(ExitSimAndOmniDomeWrite)) {
            priority = Priority.Last
          });
        count++;
      } else {
        harmony.Patch(
          tryGet,
          prefix: new HarmonyMethod(
            typeof(ParallelHazardGuards),
            nameof(EnterSimAndOmniDomeWrite)) {
            priority = Priority.First
          },
          finalizer: new HarmonyMethod(
            typeof(ParallelHazardGuards),
            nameof(ExitSimAndOmniDomeWrite)) {
            priority = Priority.Last
          });
        count++;
      }
    }

    return count;
  }

  private static int PatchOmniInterceptorTrackerSafety(Harmony harmony) {
    Type? tracker = AccessTools.TypeByName(
      "FullyAutomaticOmniCrafter.OmniInterceptorTracker");
    if (tracker == null) {
      return 0;
    }

    int count = 0;

    // Pure Level 3 leaf writers (never acquire Level 1 or Level 2 locks).
    count += PatchMethodsWrappedGuard(
      harmony,
      tracker,
      nameof(EnterOmniInterceptorWrite),
      nameof(ExitOmniInterceptorWrite),
      "Register",
      "Deregister",
      "RebuildCache");

    FieldInfo? dirtyField = AccessTools.Field(tracker, "cacheDirty");
    FieldInfo? cellCacheField = AccessTools.Field(tracker, "cellCache");
    MethodInfo? isCellProtected = AccessTools.Method(
      tracker, "IsCellProtectedInternal");
    if (isCellProtected != null) {
      if (dirtyField != null &&
          dirtyField.FieldType == typeof(bool) &&
          cellCacheField != null &&
          cellCacheField.FieldType.IsArray) {
        _getOmniIntCacheDirty =
          CreateTypedFieldGetter<bool>(tracker, dirtyField);
        _getOmniIntCellCache =
          CreateTypedFieldGetter<Array?>(tracker, cellCacheField);
        harmony.Patch(
          isCellProtected,
          prefix: new HarmonyMethod(
            typeof(ParallelHazardGuards),
            nameof(PrefixOmniInterceptorIsCellProtectedInternal)) {
            priority = Priority.First
          },
          finalizer: new HarmonyMethod(
            typeof(ParallelHazardGuards),
            nameof(ExitOmniInterceptorLock)) {
            priority = Priority.Last
          });
        count++;
      } else {
        harmony.Patch(
          isCellProtected,
          prefix: new HarmonyMethod(
            typeof(ParallelHazardGuards),
            nameof(EnterOmniInterceptorWrite)) {
            priority = Priority.First
          },
          finalizer: new HarmonyMethod(
            typeof(ParallelHazardGuards),
            nameof(ExitOmniInterceptorWrite)) {
            priority = Priority.Last
          });
        count++;
      }
    }

    return count;
  }

  private static IEnumerable<CodeInstruction> TranspileOmniDomeGetInstance(
    IEnumerable<CodeInstruction> instructions) {
    FieldInfo mapField = _omniDomeLastMapField!;
    FieldInfo mgrField = _omniDomeLastManagerField!;
    Type mgrType = _omniDomeManagerType!;
    MethodInfo getMap = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(GetOmniDomeLastMap));
    MethodInfo setMap = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(SetOmniDomeLastMap));
    MethodInfo getMgr = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(GetOmniDomeLastManager));
    MethodInfo setMgr = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(SetOmniDomeLastManager));
    foreach (CodeInstruction instr in instructions) {
      if (instr.opcode == OpCodes.Ldsfld && Equals(instr.operand, mapField)) {
        yield return new CodeInstruction(OpCodes.Call, getMap) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      if (instr.opcode == OpCodes.Stsfld && Equals(instr.operand, mapField)) {
        yield return new CodeInstruction(OpCodes.Call, setMap) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      if (instr.opcode == OpCodes.Ldsfld && Equals(instr.operand, mgrField)) {
        yield return new CodeInstruction(OpCodes.Call, getMgr) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        yield return new CodeInstruction(OpCodes.Castclass, mgrType);
        continue;
      }
      if (instr.opcode == OpCodes.Stsfld && Equals(instr.operand, mgrField)) {
        yield return new CodeInstruction(OpCodes.Call, setMgr) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
  }

  private static Map? GetOmniDomeLastMap() =>
    ParallelTickContext.IsWorkerThread
      ? _workerOmniDomeLastMap
      : _omniDomeLastMapRef!();

  private static void SetOmniDomeLastMap(Map? map) {
    if (ParallelTickContext.IsWorkerThread) {
      _workerOmniDomeLastMap = map;
      return;
    }
    _omniDomeLastMapRef!() = map;
  }

  private static object? GetOmniDomeLastManager() =>
    ParallelTickContext.IsWorkerThread
      ? _workerOmniDomeLastManager
      : _omniDomeLastManagerGetter!();

  private static void SetOmniDomeLastManager(object? manager) {
    if (ParallelTickContext.IsWorkerThread) {
      _workerOmniDomeLastManager = manager;
      return;
    }
    _omniDomeLastManagerSetter!(manager);
  }

  private static void EnterSimAndOmniDomeWrite(out bool __state) =>
    EnterLevel1AndWrite(OmniDomeLock, out __state);

  private static void ExitSimAndOmniDomeWrite(bool __state) =>
    ExitLevel1AndWrite(OmniDomeLock, __state);

  private static void PrefixOmniDomeTryGetNetworkAt(
    MapComponent? __instance,
    out bool __state) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      __state = false;
      return;
    }
    // Wait-free fast path: RebuildNetworks swaps in freshly populated
    // arrays, so steady-state reads require no lock once initialized.
    ICollection? networks = _getOmniDomeNetworks!(__instance);
    if (networks == null || networks.Count == 0) {
      __state = false;
      return;
    }
    Map? map = __instance.map;
    Array? cache = _getOmniDomeNetworkCache!(__instance);
    if (map != null &&
        cache != null &&
        _getOmniDomeCacheSize!(__instance) == map.Size) {
      __state = false;
      return;
    }
    EnterLevel1AndWrite(OmniDomeLock, out __state);
  }

  private static void EnterOmniInterceptorWrite(out bool __state) =>
    EnterWrite(OmniInterceptorLock, out __state);

  private static void ExitOmniInterceptorWrite(bool __state) =>
    ExitWrite(OmniInterceptorLock, __state);

  private static void PrefixOmniInterceptorIsCellProtectedInternal(
    MapComponent? __instance,
    out int __state) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      __state = 0;
      return;
    }
    Map? map = __instance.map;
    if (map == null) {
      __state = 0;
      return;
    }
    // Acquire read lock first so concurrent shooters run in parallel;
    // escalate to write lock (never upgrading in-place) only when dirty.
    OmniInterceptorLock.EnterReadLock();
    bool ready;
    try {
      int expectedCells = map.cellIndices.NumGridCells;
      Array? cache = _getOmniIntCellCache!(__instance);
      ready = !_getOmniIntCacheDirty!(__instance) &&
        cache != null &&
        cache.Length == expectedCells;
    } catch {
      OmniInterceptorLock.ExitReadLock();
      throw;
    }
    if (ready) {
      __state = 1;
      return;
    }
    OmniInterceptorLock.ExitReadLock();
    OmniInterceptorLock.EnterWriteLock();
    __state = 2;
  }

  private static void ExitOmniInterceptorLock(int __state) {
    if (__state == 1) {
      OmniInterceptorLock.ExitReadLock();
    } else if (__state == 2) {
      OmniInterceptorLock.ExitWriteLock();
    }
  }

  private static Func<object, TField> CreateTypedFieldGetter<TField>(
    Type ownerType,
    FieldInfo field) {
    var dm = new DynamicMethod(
      $"PE_Get_{ownerType.Name}_{field.Name}",
      typeof(TField),
      new[] { typeof(object) },
      typeof(ParallelHazardGuards).Module,
      skipVisibility: true);
    ILGenerator il = dm.GetILGenerator();
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Castclass, ownerType);
    il.Emit(OpCodes.Ldfld, field);
    il.Emit(OpCodes.Ret);
    return dm.CreateDelegate<Func<object, TField>>();
  }

  private static Func<object?> CreateStaticObjectFieldGetter(
    FieldInfo field) {
    var dm = new DynamicMethod(
      $"PE_GetStatic_{field.DeclaringType?.Name}_{field.Name}",
      typeof(object),
      Type.EmptyTypes,
      typeof(ParallelHazardGuards).Module,
      skipVisibility: true);
    ILGenerator il = dm.GetILGenerator();
    il.Emit(OpCodes.Ldsfld, field);
    il.Emit(OpCodes.Ret);
    return dm.CreateDelegate<Func<object?>>();
  }

  private static Action<object?> CreateStaticObjectFieldSetter(
    FieldInfo field) {
    var dm = new DynamicMethod(
      $"PE_SetStatic_{field.DeclaringType?.Name}_{field.Name}",
      typeof(void),
      new[] { typeof(object) },
      typeof(ParallelHazardGuards).Module,
      skipVisibility: true);
    ILGenerator il = dm.GetILGenerator();
    il.Emit(OpCodes.Ldarg_0);
    if (field.FieldType != typeof(object)) {
      il.Emit(OpCodes.Castclass, field.FieldType);
    }
    il.Emit(OpCodes.Stsfld, field);
    il.Emit(OpCodes.Ret);
    return dm.CreateDelegate<Action<object?>>();
  }

  // ---- PickUpAndHaul static scratch arrays/lists/dicts ----

  private static int PatchPickUpAndHaulSafety(Harmony harmony) {
    int count = 0;

    // JobDriver_HaulToInventory.FindMoreWork mutates static nearbyThings
    // and nearbyDistances arrays (Resize/Sort/Clear) inside a toil action.
    Type? haulDriver = AccessTools.TypeByName(
      "PickUpAndHaul.JobDriver_HaulToInventory");
    if (haulDriver != null) {
      count += PatchAllWrappedSimulationLock(
        harmony, haulDriver, "FindMoreWork");
    }

    // WorkGiver_HaulToInventory mutates static distanceKeys, skipCells,
    // skipThings, HaulablesBuffer, and WayCandidates.
    Type? haulGiver = AccessTools.TypeByName(
      "PickUpAndHaul.WorkGiver_HaulToInventory");
    if (haulGiver != null) {
      count += PatchMethodsWrappedSimulationLock(
        harmony,
        haulGiver,
        "JobOnThing",
        "PotentialWorkThingsGlobal",
        "TryFindBestBetterStorageFor",
        "TryFindBestBetterStoreCellFor");
    }

    // JobDriver_UnloadYourHauledInventory mutates static staleThings and
    // destinationDistances collections.
    Type? unloadDriver = AccessTools.TypeByName(
      "PickUpAndHaul.JobDriver_UnloadYourHauledInventory");
    if (unloadDriver != null) {
      count += PatchAllWrappedSimulationLock(
        harmony, unloadDriver, "FirstUnloadableThing");
    }

    return count;
  }

  // ---- Replace_Stuff static non-thread-safe replacement caches ----

  private static int PatchReplaceStuffSafety(Harmony harmony) {
    Type? ntr = AccessTools.TypeByName(
      "Replace_Stuff.NewThing.NewThingReplacement");
    if (ntr == null) {
      return 0;
    }
    return PatchMethodsWrappedSimulationLock(
      harmony,
      ntr,
      "CanReplace",
      "IsNewThingReplacement",
      "FinalizeNewThingReplace",
      "BeingReplacedByNewThing",
      "CacheCleanup");
  }

  // ---- WorkRoles (mnmr.workroles): non-thread-safe static caches ----

  private static int PatchWorkRolesSafety(Harmony harmony) {
    int count = 0;

    Type? compiledOrders = AccessTools.TypeByName(
      "WorkRoles.CompiledJobOrders");
    if (compiledOrders != null) {
      count += PatchMethodsWrappedSimulationLock(
        harmony,
        compiledOrders,
        "For",
        "EnsureFresh",
        "NormalFor",
        "EmergencyFor",
        "CombinedFor",
        "PriorityFor",
        "TryPriorityForManaged",
        "MirrorFreshVanillaFallback",
        "Invalidate",
        "InvalidateAssignments",
        "InvalidateBatch",
        "ReconcileInFlightWork",
        "ReconcileAll",
        "DrainPendingReconciles",
        "DrainWorldPendingReconciles",
        "DrainContextPendingReconciles");
    }

    Type? roleStore = AccessTools.TypeByName("WorkRoles.RoleStore");
    if (roleStore != null) {
      count += PatchMethodsWrappedSimulationLock(
        harmony,
        roleStore,
        "get_Current",
        "RoleById",
        "IsManaged");
    }

    Type? multiFloors = AccessTools.TypeByName(
      "WorkRoles.Patches.Patch_MultiFloorsWorkScan");
    if (multiFloors != null) {
      count += PatchMethodsWrappedSimulationLock(
        harmony,
        multiFloors,
        "MarkDirtyPrefix",
        "RebuildLanesPrefix");
    }

    return count;
  }

  // ---- PUAHSharedStorage: static scope flags & shared claimant buffer ----

  private static int PatchPuahSharedStorageSafety(Harmony harmony) {
    Type? limiter = AccessTools.TypeByName(
      "PUAHSharedStorage.FreeSpaceLimiter");
    Type? diag = AccessTools.TypeByName("PUAHSharedStorage.Diag");
    if (limiter == null && diag == null) {
      return 0;
    }

    int count = 0;
    if (limiter != null) {
      count += PatchAllWrappedSimulationLock(harmony, limiter, "Apply");
    }
    if (diag != null) {
      count += PatchMethodsWrappedSimulationLock(
        harmony, diag, "LogThrottled", "NoteScanFault");
    }

    // Wrap every non-ReservationManager target patched by PUAHSharedStorage
    // (including compiler-generated pickup toil actions) at First/Last
    // priority so static scope fields (scopedPawn, suppressed,
    // sharedPickupPawn, suppressSharedSource, search) never overlap across
    // concurrent worker threads.
    // Skip PickUpAndHaul.WorkGiver_HaulToInventory.Stackable:
    // PUAHSharedStorage attaches a closed-generic nested Adapter<,>.Postfix
    // over PickUpAndHaul types, and re-patching it with a prefix/finalizer
    // in Harmony 3.0.0-rc.11 breaks wrapper generation (TypeLoadException /
    // InvalidProgramException). Stackable is only reached from JobOnThing
    // (already locked by PatchPickUpAndHaulSafety), and Adapter<,>.Postfix
    // uses only init-only refs and a ConditionalWeakTable.
    var prefix = new HarmonyMethod(
      typeof(ParallelHazardGuards), nameof(EnterSimulationLock)) {
      priority = Priority.First
    };
    var finalizer = new HarmonyMethod(
      typeof(ParallelHazardGuards), nameof(ExitSimulationLock)) {
      priority = Priority.Last
    };

    foreach (MethodBase method in Harmony.GetAllPatchedMethods()) {
      Type? declaringType = method.DeclaringType;
      if (declaringType == typeof(ReservationManager) ||
          (method.Name == "Stackable" &&
           declaringType?.FullName ==
             "PickUpAndHaul.WorkGiver_HaulToInventory")) {
        continue;
      }
      Patches? info = Harmony.GetPatchInfo(method);
      if (info == null ||
          !HarmonyPatchHelper.HasOwnerPrefix(
            info, "sugarcube.puahsharedstorage")) {
        continue;
      }
      harmony.Patch(method, prefix: prefix, finalizer: finalizer);
      count++;
    }

    return count;
  }

  // ---- More Mechanoids Work Modes (WVC_WorkModes): static caches ----

  private static int PatchMoreMechanoidsWorkModesSafety(Harmony harmony) {
    int count = 0;

    Type? charger = AccessTools.TypeByName(
      "WVC_WorkModes.JobGiver_GetEnergy_Charger");
    if (charger != null) {
      count += PatchMethodsWrappedSimulationLock(
        harmony, charger, "AnyMechWithLowEnergyOnSameMap", "ResetCache");
    }

    Type? shutdown = AccessTools.TypeByName(
      "WVC_WorkModes.JobGiver_GoToShutdownZone");
    if (shutdown != null) {
      count += PatchAllWrappedSimulationLock(
        harmony, shutdown, "get_PossibleRooms");
    }

    return count;
  }

  // ---- Find / Trade (Memegoddess.FindAndTrade): main-thread trade runs ----

  private static int PatchFindAndTradeSafety(Harmony harmony) {
    Type? processor = AccessTools.TypeByName("MGAutoSell.TradeDealProcessor");
    if (processor == null) {
      return 0;
    }

    int count = 0;
    MethodInfo? doTrade = AccessTools.Method(
      processor, "DoTrade", new[] { typeof(Pawn), typeof(ITrader) });
    if (doTrade != null &&
        doTrade.IsStatic &&
        doTrade.ReturnType == typeof(void)) {
      _findAndTradeDoTrade =
        doTrade.CreateDelegate<Action<Pawn, ITrader>>();
      harmony.Patch(
        doTrade,
        prefix: new HarmonyMethod(
          typeof(ParallelHazardGuards),
          nameof(PrefixFindAndTradeDoTrade)) {
          priority = Priority.First
        });
      count++;
    }

    MethodInfo? doTradeShips = AccessTools.Method(
      processor, "DoTradeShips", new[] { typeof(Pawn) });
    if (doTradeShips != null &&
        doTradeShips.IsStatic &&
        doTradeShips.ReturnType == typeof(void)) {
      _findAndTradeDoTradeShips =
        doTradeShips.CreateDelegate<Action<Pawn>>();
      harmony.Patch(
        doTradeShips,
        prefix: new HarmonyMethod(
          typeof(ParallelHazardGuards),
          nameof(PrefixFindAndTradeDoTradeShips)) {
          priority = Priority.First
        });
      count++;
    }

    return count;
  }

  private static bool PrefixFindAndTradeDoTrade(
    Pawn socialPawn,
    ITrader trader) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (socialPawn == null || trader == null) {
      return false;
    }
    // Defer automated trading to the main thread after the parallel barrier
    // because TradeSession and third-party patches (e.g. GTGTraderCore) use
    // non-thread-safe global static session state and ThingDef overrides.
    ParallelPawnTickModule.CommitQueue.Enqueue(() => {
      if (socialPawn.Destroyed ||
          socialPawn.Dead ||
          !socialPawn.Spawned ||
          socialPawn.Map == null) {
        return;
      }
      if (trader is Thing { Destroyed: true } || !trader.CanTradeNow) {
        return;
      }
      _findAndTradeDoTrade!(socialPawn, trader);
    });
    return false;
  }

  private static bool PrefixFindAndTradeDoTradeShips(Pawn socialPawn) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (socialPawn == null) {
      return false;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() => {
      if (socialPawn.Destroyed ||
          socialPawn.Dead ||
          !socialPawn.Spawned ||
          socialPawn.Map == null ||
          socialPawn.Map.passingShipManager == null) {
        return;
      }
      _findAndTradeDoTradeShips!(socialPawn);
    });
    return false;
  }

  // ---- Bulk Load For Transporters (Ilarion.BulkLoadForTransporters) ----

  private static int PatchBulkLoadForTransportersSafety(Harmony harmony) {
    int count = 0;

    Type? adapter = AccessTools.TypeByName(
      "BulkLoadForTransporters.Core.Adapters.LoadTransportersAdapter");
    if (adapter != null) {
      count += PatchAllWrappedSimulationLock(
        harmony, adapter, "GetTransferables");
    }

    Type? util = AccessTools.TypeByName(
      "BulkLoadForTransporters.Core.Utils.WorkGiver_Utility");
    if (util != null) {
      count += PatchMethodsWrappedSimulationLock(
        harmony, util, "HasPotentialBulkWork", "TryGiveBulkJob");
    }

    Type? manager = AccessTools.TypeByName(
      "BulkLoadForTransporters.Core.CentralLoadManager");
    if (manager != null) {
      count += PatchMethodsWrappedSimulationLock(
        harmony,
        manager,
        "RegisterOrUpdateTask",
        "ClaimItems",
        "Notify_ItemLoaded",
        "ReleaseClaimsForPawn",
        "ReleaseClaimsForPawnFromTask",
        "GetAvailableToClaim",
        "HasWork",
        "AnyClaimsInProgress",
        "IsTaskActive",
        "IsIdle",
        "GetAllActiveWorkers",
        "Notify_MapRemoved");
    }

    // Detect BulkLoad presence before patching vanilla subtract/deposit paths.
    Type? globalUtil = AccessTools.TypeByName(
      "BulkLoadForTransporters.Core.Utils.Global_Utility");
    if (adapter == null && util == null && manager == null &&
        globalUtil == null) {
      return count;
    }

    count += PatchAllWrappedSimulationLock(
      harmony, typeof(CompTransporter), "SubtractFromToLoadList");
    count += PatchAllWrappedSimulationLock(
      harmony, typeof(MapPortal), "SubtractFromToLoadList");

    count += PatchBulkLoadBeginUnloadSessions(harmony);
    count += PatchBulkLoadManagedUnloadFlag(harmony, globalUtil);

    return count;
  }

  private static int PatchBulkLoadBeginUnloadSessions(Harmony harmony) {
    Type? driverBase = AccessTools.TypeByName(
      "BulkLoadForTransporters.Jobs.JobDriver_BulkLoadBase");
    FieldInfo? unloadField = driverBase == null
      ? null
      : AccessTools.Field(driverBase, "_unloadTransferables");
    if (unloadField == null) {
      return 0;
    }

    var simPrefix = new HarmonyMethod(
      typeof(ParallelHazardGuards), nameof(EnterSimulationLock)) {
      priority = Priority.First
    };
    var simFinalizer = new HarmonyMethod(
      typeof(ParallelHazardGuards), nameof(ExitSimulationLock)) {
      priority = Priority.Last
    };

    int count = 0;
    string[] sessionTypes = {
      "BulkLoadForTransporters.Toils_LoadTransporters." +
        "Toil_BeginUnloadSessionForTransporters",
      "BulkLoadForTransporters.Toils_LoadPortal.Toil_BeginUnloadSession"
    };
    for (int i = 0; i < sessionTypes.Length; i++) {
      Type? toilType = AccessTools.TypeByName(sessionTypes[i]);
      if (toilType == null) {
        continue;
      }
      count += PatchBulkLoadClosuresReferencingField(
        harmony,
        toilType,
        unloadField,
        prefix: simPrefix,
        finalizer: simFinalizer);
    }
    return count;
  }

  private static int PatchBulkLoadManagedUnloadFlag(
    Harmony harmony,
    Type? globalUtil) {
    FieldInfo? flagField = globalUtil == null
      ? null
      : AccessTools.Field(globalUtil, "IsExecutingManagedUnload");
    if (flagField == null ||
        !flagField.IsStatic ||
        flagField.FieldType != typeof(bool)) {
      return 0;
    }

    _bulkLoadUnloadFlagField = flagField;
    _bulkLoadUnloadFlagRef =
      AccessTools.StaticFieldRefAccess<bool>(flagField);

    var transpiler = new HarmonyMethod(
      typeof(ParallelHazardGuards),
      nameof(TranspileBulkLoadUnloadFlag));
    var simPrefix = new HarmonyMethod(
      typeof(ParallelHazardGuards), nameof(EnterSimulationLock)) {
      priority = Priority.First
    };
    var simFinalizer = new HarmonyMethod(
      typeof(ParallelHazardGuards), nameof(ExitSimulationLock)) {
      priority = Priority.Last
    };

    int count = 0;

    // Isolate the static IsExecutingManagedUnload flag per worker thread so
    // concurrent vanilla SubtractFromToLoadList calls never observe another
    // worker's managed unload scope.
    string[] subtractPatchTypes = {
      "BulkLoadForTransporters.HarmonyPatches.LoadTransporters." +
        "SmartSubtraction_Patch",
      "BulkLoadForTransporters.HarmonyPatches.LoadPortal." +
        "MapPortal_SubtractFromToLoadList_Patch"
    };
    for (int i = 0; i < subtractPatchTypes.Length; i++) {
      Type? patchType = AccessTools.TypeByName(subtractPatchTypes[i]);
      MethodInfo? prefix = patchType == null
        ? null
        : AccessTools.Method(patchType, "Prefix");
      if (prefix == null) {
        continue;
      }
      harmony.Patch(prefix, transpiler: transpiler);
      count++;
    }

    // Serialize deposit toil actions under SimulationLock to match
    // GetTransferables / HasPotentialBulkWork / GenPlace / TryDropCarriedThing
    // and prevent concurrent innerContainer, leftToLoad, and
    // CentralLoadManager mutations (e.g. CountInContainer Collection-modified
    // exceptions and double-subtracted manifest counts).
    string[] depositToilTypes = {
      "BulkLoadForTransporters.Toils_LoadTransporters.Toil_DepositItem",
      "BulkLoadForTransporters.Toils_LoadPortal.Toil_DepositItemForPortal"
    };
    for (int i = 0; i < depositToilTypes.Length; i++) {
      Type? toilType = AccessTools.TypeByName(depositToilTypes[i]);
      if (toilType == null) {
        continue;
      }
      count += PatchBulkLoadClosuresReferencingField(
        harmony,
        toilType,
        flagField,
        prefix: simPrefix,
        finalizer: simFinalizer,
        transpiler: transpiler);
    }

    return count;
  }

  private static int PatchBulkLoadClosuresReferencingField(
    Harmony harmony,
    Type ownerType,
    FieldInfo targetField,
    HarmonyMethod? prefix = null,
    HarmonyMethod? finalizer = null,
    HarmonyMethod? transpiler = null) {
    int count = 0;
    Type[] nested = ownerType.GetNestedTypes(
      BindingFlags.NonPublic | BindingFlags.Public);
    for (int i = 0; i < nested.Length; i++) {
      foreach (MethodInfo method in AccessTools.GetDeclaredMethods(
          nested[i])) {
        if (method.IsStatic ||
            method.IsAbstract ||
            method.IsGenericMethodDefinition ||
            method.ReturnType != typeof(void) ||
            method.GetParameters().Length != 0 ||
            method.GetMethodBody() == null) {
          continue;
        }
        if (!MethodReferencesField(method, targetField)) {
          continue;
        }
        harmony.Patch(
          method,
          prefix: prefix,
          finalizer: finalizer,
          transpiler: transpiler);
        count++;
      }
    }
    return count;
  }

  private static bool MethodReferencesField(
    MethodInfo method,
    FieldInfo targetField) {
    List<CodeInstruction> instructions =
      PatchProcessor.GetOriginalInstructions(method);
    for (int i = 0; i < instructions.Count; i++) {
      CodeInstruction instr = instructions[i];
      if ((instr.opcode == OpCodes.Ldsfld ||
           instr.opcode == OpCodes.Stsfld ||
           instr.opcode == OpCodes.Ldfld ||
           instr.opcode == OpCodes.Stfld) &&
          Equals(instr.operand, targetField)) {
        return true;
      }
    }
    return false;
  }

  private static IEnumerable<CodeInstruction> TranspileBulkLoadUnloadFlag(
    IEnumerable<CodeInstruction> instructions) {
    FieldInfo field = _bulkLoadUnloadFlagField!;
    MethodInfo getter = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(GetBulkLoadUnloadFlag));
    MethodInfo setter = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(SetBulkLoadUnloadFlag));
    foreach (CodeInstruction instr in instructions) {
      if (instr.opcode == OpCodes.Ldsfld && Equals(instr.operand, field)) {
        yield return new CodeInstruction(OpCodes.Call, getter) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      if (instr.opcode == OpCodes.Stsfld && Equals(instr.operand, field)) {
        yield return new CodeInstruction(OpCodes.Call, setter) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
  }

  private static bool GetBulkLoadUnloadFlag() =>
    ParallelTickContext.IsWorkerThread
      ? _workerBulkLoadUnloadFlag
      : _bulkLoadUnloadFlagRef!();

  private static void SetBulkLoadUnloadFlag(bool value) {
    if (ParallelTickContext.IsWorkerThread) {
      _workerBulkLoadUnloadFlag = value;
      return;
    }
    _bulkLoadUnloadFlagRef!() = value;
  }

  // ---- UltimateGeneMachine (BuBuGarlic.UltimateGeneMachine) ----

  private static int PatchUltimateGeneMachineSafety(Harmony harmony) {
    Type? spawnGuard = AccessTools.TypeByName(
      "UltimateGeneMachine.UGMSpawnGuard");
    if (spawnGuard == null) {
      return 0;
    }
    // Push/Pop/MoveCratesAside run inside GenSpawn.Wipe*, which is already
    // wrapped in SimulationLock; guard IsGuarded so external crate placement
    // predicates cannot read the shared static stack list concurrently.
    return PatchWrappedSimulationLock(
      harmony,
      spawnGuard,
      "IsGuarded",
      new[] { typeof(Map), typeof(IntVec3) });
  }
}
