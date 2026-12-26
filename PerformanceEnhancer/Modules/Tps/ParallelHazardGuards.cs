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
  // Strict lock hierarchy to prevent deadlocks:
  //   1. JobStartLock (reentrant; Pawn_JobTracker.TryFindAndStartJob
  //      serializes singleton WorkGivers and CanReserve->Reserve atomicity)
  //   2. PathFinderLock (never acquires JobStartLock)
  //   3. ThoughtStripes (per-handler striped lock; thought workers query
  //      MapPawns, PawnsFinder, Reachability, and ReservationManager)
  //   4. MapMutationLock (reentrant; covers map/grid/lister/reservation/
  //      reachability/regionTraverser/room/mapPawns/pawnsFinder/doBill/
  //      genPlace/attackTargetsCache/dijkstra/phantomWallSight)
  //   Leaf locks (never call back into levels 1-4):
  //     JobPoolLock, TickListLock, ThingOwnerLock, MapDrawerLock,
  //     WealthLock, RenderTreeLock, BattleLogLock, PathPoolLock,
  //     MvcfManagedVerbLock, LoopGuardReportedLock.
  private static readonly Lock JobStartLock = new();
  private static readonly Lock PathFinderLock = new();
  private static readonly Lock MapMutationLock = new();
  private static readonly Lock JobPoolLock = new();
  private static readonly Lock TickListLock = new();
  private static readonly Lock ThingOwnerLock = new();
  private static readonly Lock MapDrawerLock = new();
  private static readonly Lock WealthLock = new();
  private static readonly Lock RenderTreeLock = new();
  private static readonly Lock BattleLogLock = new();
  private static readonly Lock PathPoolLock = new();
  private static readonly Lock MvcfManagedVerbLock = new();
  private static readonly Lock LoopGuardReportedLock = new();
  private static readonly KeyedLockStripes ThoughtStripes = new(64);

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

  private static int PatchWrappedMapMutation(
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
      prefix: nameof(EnterMapMutationLock),
      finalizer: nameof(ExitMapMutationLock),
      prefixPriority: Priority.First,
      finalizerPriority: Priority.Last);
  }

  private static int PatchAllWrappedMapMutation(
    Harmony harmony,
    Type target,
    string name) {
    return HarmonyPatchHelper.PatchAllOverloads(
      harmony,
      target,
      name,
      typeof(ParallelHazardGuards),
      prefix: nameof(EnterMapMutationLock),
      finalizer: nameof(ExitMapMutationLock),
      prefixPriority: Priority.First,
      finalizerPriority: Priority.Last);
  }

  // ---- Exception-safe lock/unlock handler pairs ----

  private static void EnterJobStartLock(out bool __state) {
    if (ParallelTickContext.IsWorkerThread) {
      JobStartLock.Enter();
      __state = true;
      return;
    }
    __state = false;
  }

  private static void ExitJobStartLock(bool __state) {
    if (__state) {
      JobStartLock.Exit();
    }
  }

  private static void EnterPathFinderLock(out bool __state) {
    if (ParallelTickContext.IsWorkerThread) {
      PathFinderLock.Enter();
      __state = true;
      return;
    }
    __state = false;
  }

  private static void ExitPathFinderLock(bool __state) {
    if (__state) {
      PathFinderLock.Exit();
    }
  }

  private static void EnterMapMutationLock(out bool __state) {
    if (ParallelTickContext.IsWorkerThread) {
      MapMutationLock.Enter();
      __state = true;
      return;
    }
    __state = false;
  }

  private static void ExitMapMutationLock(bool __state) {
    if (__state) {
      MapMutationLock.Exit();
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

  private static void EnterThingOwnerLock(out bool __state) {
    if (ParallelTickContext.IsWorkerThread) {
      ThingOwnerLock.Enter();
      __state = true;
      return;
    }
    __state = false;
  }

  private static void ExitThingOwnerLock(bool __state) {
    if (__state) {
      ThingOwnerLock.Exit();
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

  private static void EnterWealthLock(out bool __state) {
    if (ParallelTickContext.IsWorkerThread) {
      WealthLock.Enter();
      __state = true;
      return;
    }
    __state = false;
  }

  private static void ExitWealthLock(bool __state) {
    if (__state) {
      WealthLock.Exit();
    }
  }

  private static void EnterRenderTreeLock(out bool __state) {
    if (ParallelTickContext.IsWorkerThread) {
      RenderTreeLock.Enter();
      __state = true;
      return;
    }
    __state = false;
  }

  private static void ExitRenderTreeLock(bool __state) {
    if (__state) {
      RenderTreeLock.Exit();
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

  private static void EnterPathPoolLock(out bool __state) {
    if (ParallelTickContext.IsWorkerThread) {
      PathPoolLock.Enter();
      __state = true;
      return;
    }
    __state = false;
  }

  private static void ExitPathPoolLock(bool __state) {
    if (__state) {
      PathPoolLock.Exit();
    }
  }

  private static void EnterThoughtStripe(
    object __instance, out Lock? __state) {
    if (ParallelTickContext.IsWorkerThread && __instance != null) {
      Lock stripe = ThoughtStripes.GetLock(__instance);
      stripe.Enter();
      __state = stripe;
      return;
    }
    __state = null;
  }

  private static void ExitThoughtStripe(Lock? __state) {
    __state?.Exit();
  }
}
