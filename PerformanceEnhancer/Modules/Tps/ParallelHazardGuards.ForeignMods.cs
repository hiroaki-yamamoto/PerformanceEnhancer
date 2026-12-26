using System.Reflection;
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

  [ThreadStatic]
  private static Dictionary<MethodBase, int>? _workerLoopGuardDepth;

  private static int PatchForeignModSafety(Harmony harmony) {
    int count = 0;
    count += PatchMissileGirlTempCacheSafety(harmony);
    count += PatchForeignCombatTargetingSafety(harmony);
    count += PatchMvcfManagedVerbSafety(harmony);
    count += PatchAutoTurretsLoopGuardSafety(harmony);
    count += PatchOmniCrafterSightSafety(harmony);
    return count;
  }

  private static void ClearWorkerForeignBuffers() {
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
    return PatchWrappedMapMutation(
      harmony,
      typeof(GenTemperature),
      nameof(GenTemperature.ComfortableTemperatureRange),
      new[] { typeof(Pawn) });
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
    count += PatchAllWrappedMapMutation(
      harmony,
      typeof(JobGiver_ConfigurableHostilityResponse),
      "TryGetAttackNearbyEnemyJob");
    count += PatchAllWrappedMapMutation(
      harmony,
      typeof(JobDriver_Wait),
      "CheckForAutoAttack");
    if (mvcf != null) {
      count += PatchAllWrappedMapMutation(
        harmony, mvcf, "BestAttackTarget");
      count += PatchAllWrappedMapMutation(
        harmony, mvcf, "BestAttackTarget_Replacement");
      count += PatchAllWrappedMapMutation(
        harmony, mvcf, "BestShootTargetFromCurrentPosition_Replacement");
    }
    return count;
  }

  // ---- MVCF.Utilities.ManagedVerbUtility.ManagedVerb ----

  private static int PatchMvcfManagedVerbSafety(Harmony harmony) {
    Type? util = AccessTools.TypeByName("MVCF.Utilities.ManagedVerbUtility");
    if (util == null) {
      return 0;
    }
    return PatchGuardByName(
      harmony, util, "ManagedVerb", new[] { typeof(Verb) },
      nameof(EnterMvcfManagedVerbLock), nameof(ExitMvcfManagedVerbLock));
  }

  private static void EnterMvcfManagedVerbLock(out bool __state) {
    if (ParallelTickContext.IsWorkerThread) {
      MvcfManagedVerbLock.Enter();
      __state = true;
      return;
    }
    __state = false;
  }

  private static void ExitMvcfManagedVerbLock(bool __state) {
    if (__state) {
      MvcfManagedVerbLock.Exit();
    }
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
    count += PatchAllOverloads(
      harmony, helper, "CanSeeThrough",
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchAllOverloads(
      harmony, helper, "TryFindShootLineThrough",
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    return count;
  }
}
