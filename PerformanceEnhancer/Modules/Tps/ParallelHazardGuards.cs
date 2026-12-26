using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using RimWorld;
using UnityEngine;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Installs Harmony guards that isolate non-thread-safe RimWorld globals,
/// hazard sites, and main-thread-only APIs while
/// <see cref="ParallelTickContext.IsWorkerThread"/> is active. When executing
/// on the main thread outside parallel worker execution, every guard exits
/// on a single branch with zero locking or queuing overhead.
/// </summary>
internal static partial class ParallelHazardGuards {
  // Strict two-level lock hierarchy to eliminate AB-BA deadlocks:
  //   1. SimulationLock (reentrant; unifies JobStartLock, PathFinderLock,
  //      ThoughtStripes, MapMutationLock, WealthLock, ThingOwnerLock,
  //      PathPoolLock, RenderTreeLock, and MvcfManagedVerbLock because
  //      RimWorld's call graph contains mutual cycles across them, e.g.
  //      ReservationManager.Reserve -> EndCurrentJob -> TryFindAndStartJob,
  //      GenSpawn.Spawn -> TryRecoverFromUnwalkablePosition ->
  //      PathFinder.PushRequest, Room.Notify_RoomShapeChanged ->
  //      MemoryThoughtHandler.RemoveMemory, WealthWatcher.ForceRecount ->
  //      MapPawns/ThingOwnerUtility, PawnPathPool.GetPath -> MapPawns, and
  //      SituationalThoughtHandler -> MemoryThoughtHandler across stripes).
  //   2. Pure leaf locks (never call back into SimulationLock):
  //      JobPoolLock, TickListLock, MapDrawerLock, BattleLogLock,
  //      LoopGuardReportedLock.
  private static readonly Lock SimulationLock = new();
  private static readonly Lock JobPoolLock = new();
  private static readonly Lock TickListLock = new();
  private static readonly Lock MapDrawerLock = new();
  private static readonly Lock BattleLogLock = new();
  private static readonly Lock LoopGuardReportedLock = new();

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
    count += PatchMeditationSustainerNullSafety(harmony);
    count += PatchFleckManagerSafety(harmony);
    count += PatchBattleLogSafety(harmony);
    count += PatchTickListRegistration(harmony);
    count += PatchHazardSites(harmony);
    count += PatchMapAndPathSafety(harmony);
    count += PatchJobAndResourceSafety(harmony);
    count += PatchAllScratchBuffers(harmony);
    count += PatchSimplePoolSafety(harmony);
    count += PatchForeignModSafety(harmony);
    return count;
  }

  /// <summary>
  /// Clears transient tracking caches on world/map reset.
  /// </summary>
  public static void OnWorldOrMapReset() {
    PendingAbilitySymbols.Clear();
    PendingInteractionSymbols.Clear();
  }

  /// <summary>
  /// Clears thread-local scratch buffers owned by the calling worker thread
  /// so finished pawn ticks never retain stale references or stale state.
  /// </summary>
  public static void ClearWorkerBuffers() {
    ClearWorkerScratchBuffers();
    ClearWorkerPeekCells();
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
    Type[] args) {
    return HarmonyPatchHelper.PatchOptional(
      harmony,
      target,
      name,
      args,
      typeof(ParallelHazardGuards),
      prefix: nameof(EnterSimulationLock),
      finalizer: nameof(ExitSimulationLock),
      prefixPriority: Priority.First,
      finalizerPriority: Priority.Last);
  }

  private static int PatchWrappedSimulationLockWithPostfix(
    Harmony harmony,
    Type target,
    string name,
    Type[] args,
    string postfix) {
    return HarmonyPatchHelper.PatchOptional(
      harmony,
      target,
      name,
      args,
      typeof(ParallelHazardGuards),
      prefix: nameof(EnterSimulationLock),
      postfix: postfix,
      finalizer: nameof(ExitSimulationLock),
      prefixPriority: Priority.First,
      finalizerPriority: Priority.Last);
  }

  private static int PatchAllWrappedSimulationLock(
    Harmony harmony,
    Type target,
    string name) {
    return HarmonyPatchHelper.PatchAllOverloads(
      harmony,
      target,
      name,
      typeof(ParallelHazardGuards),
      prefix: nameof(EnterSimulationLock),
      finalizer: nameof(ExitSimulationLock),
      prefixPriority: Priority.First,
      finalizerPriority: Priority.Last);
  }

  private static int PatchMethodsWrappedSimulationLock(
    Harmony harmony,
    Type target,
    params ReadOnlySpan<string> methodNames) {
    int count = 0;
    for (int i = 0; i < methodNames.Length; i++) {
      count += PatchAllWrappedSimulationLock(harmony, target, methodNames[i]);
    }
    return count;
  }

  // ---- Exception-safe lock/unlock handler pairs ----

  private static void EnterSimulationLock(out bool __state) {
    if (ParallelTickContext.IsWorkerThread) {
      SimulationLock.Enter();
      __state = true;
      return;
    }
    __state = false;
  }

  private static void ExitSimulationLock(bool __state) {
    if (__state) {
      SimulationLock.Exit();
    }
  }

  private static void EnterJobPoolLock(out bool __state) {
    if (ParallelTickContext.IsWorkerThread) {
      JobPoolLock.Enter();
      __state = true;
      return;
    }
    __state = false;
  }

  private static void ExitJobPoolLock(bool __state) {
    if (__state) {
      JobPoolLock.Exit();
    }
  }

  private static void EnterTickListLock(out bool __state) {
    if (ParallelTickContext.IsWorkerThread) {
      TickListLock.Enter();
      __state = true;
      return;
    }
    __state = false;
  }

  private static void ExitTickListLock(bool __state) {
    if (__state) {
      TickListLock.Exit();
    }
  }

  private static void EnterMapDrawerLock(out bool __state) {
    if (ParallelTickContext.IsWorkerThread) {
      MapDrawerLock.Enter();
      __state = true;
      return;
    }
    __state = false;
  }

  private static void ExitMapDrawerLock(bool __state) {
    if (__state) {
      MapDrawerLock.Exit();
    }
  }

  private static void EnterBattleLogLock(out bool __state) {
    if (ParallelTickContext.IsWorkerThread) {
      BattleLogLock.Enter();
      __state = true;
      return;
    }
    __state = false;
  }

  private static void ExitBattleLogLock(bool __state) {
    if (__state) {
      BattleLogLock.Exit();
    }
  }
}
