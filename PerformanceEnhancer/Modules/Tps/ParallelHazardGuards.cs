using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;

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
  private static readonly List<Thing> WorkerEmptyThingList = new(0);

  private static FieldInfo? _tmpHediffsField;
  private static FieldInfo? _tmpRemovedHediffsField;
  private static List<Hediff>? _vanillaTmpHediffs;
  private static HashSet<Hediff>? _vanillaTmpRemovedHediffs;

  private static AccessTools.FieldRef<AbilityDef, Texture2D>?
    _warmupMoteSymbolCachedRef;
  private static readonly ConcurrentDictionary<AbilityDef, byte>
    PendingAbilitySymbols = new();
  private static AccessTools.FieldRef<InteractionDef, string>?
    _interactionSymbolRef;
  private static AccessTools.FieldRef<InteractionDef, Texture2D>?
    _interactionSymbolTexRef;
  private static readonly ConcurrentDictionary<InteractionDef, byte>
    PendingInteractionSymbols = new();
  private static bool _defAssetsPreloaded;

  [ThreadStatic]
  private static List<Hediff>? _workerTmpHediffs;

  [ThreadStatic]
  private static HashSet<Hediff>? _workerTmpRemovedHediffs;

  [ThreadStatic]
  private static int _mapPawnsReadDepth;

  [ThreadStatic]
  private static int _roomReadDepth;

  [ThreadStatic]
  private static List<IntVec3>? _workerTmpPeekCells;

  /// <summary>
  /// Applies all thread-safety guards required for parallel pawn ticking.
  /// </summary>
  /// <param name="harmony">Harmony host instance.</param>
  /// <returns>Total number of patched target methods.</returns>
  public static int ApplyAll(Harmony harmony) {
    int count = 0;
    count += PatchRandTls(harmony);
    count += PatchDeferredMainThreadApis(harmony);
    count += PatchTickListRegistration(harmony);
    count += PatchHealthTrackerScratchBuffers(harmony);
    count += PatchAbilityWarmupSymbol(harmony);
    count += PatchInteractionAndMoteSafety(harmony);
    count += PatchMeditationSustainerNullSafety(harmony);
    count += PatchHazardSites(harmony);
    count += PatchMapAndPathSafety(harmony);
    count += PatchJobAndForeignCacheSafety(harmony);
    count += PatchCombatAndScratchSafety(harmony);
    return count;
  }

  /// <summary>
  /// Preloads lazy <see cref="AbilityDef.WarmupMoteSocialSymbol"/> and
  /// <see cref="InteractionDef"/> symbol textures on the main thread before
  /// worker threads execute pawn ability or interaction ticks.
  /// </summary>
  public static void PreloadMainThreadDefAssets() {
    if (Volatile.Read(ref _defAssetsPreloaded)) {
      return;
    }
    if (!UnityData.IsInMainThread) {
      return;
    }
    Volatile.Write(ref _defAssetsPreloaded, true);

    if (_warmupMoteSymbolCachedRef != null) {
      List<AbilityDef> abilityDefs =
        DefDatabase<AbilityDef>.AllDefsListForReading;
      for (int i = 0; i < abilityDefs.Count; i++) {
        AbilityDef def = abilityDefs[i];
        if (def == null || def.warmupMoteSocialSymbol.NullOrEmpty()) {
          continue;
        }
        if (_warmupMoteSymbolCachedRef(def) != null) {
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

  private static int PatchInteractionAndMoteSafety(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    if (AccessTools.Field(typeof(InteractionDef), "symbol") != null &&
        AccessTools.Field(typeof(InteractionDef), "symbolTex") != null) {
      _interactionSymbolRef =
        AccessTools.FieldRefAccess<InteractionDef, string>("symbol");
      _interactionSymbolTexRef =
        AccessTools.FieldRefAccess<InteractionDef, Texture2D>("symbolTex");
      count += HarmonyPatchHelper.PatchOptional(
        harmony, typeof(InteractionDef), "get_Symbol", Type.EmptyTypes,
        patch, prefix: nameof(PrefixInteractionDefGetSymbol));
    }

    // MoteBubble.SetupMoteBubble calls MaterialPool.MatFrom (main-thread).
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(MoteMaker), nameof(MoteMaker.MakeInteractionBubble),
      new[] {
        typeof(Pawn),
        typeof(Pawn),
        typeof(ThingDef),
        typeof(Texture2D),
        typeof(Color?)
      },
      patch, prefix: nameof(PrefixMakeInteractionBubble));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(MoteMaker), nameof(MoteMaker.MakeSpeechBubble),
      new[] { typeof(Pawn), typeof(Texture2D) },
      patch, prefix: nameof(PrefixMakeSpeechBubble));

    return count;
  }

  private static int PatchMeditationSustainerNullSafety(Harmony harmony) {
    // PrefixTrySpawnSustainer returns null on worker threads, but
    // JobDriver_Meditate.MeditationTick calls sustainer.Maintain() directly.
    return HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(JobDriver_Meditate),
      "MeditationTick",
      Type.EmptyTypes,
      typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileMeditationTickMaintain));
  }

  private static IEnumerable<CodeInstruction>
    TranspileMeditationTickMaintain(
      IEnumerable<CodeInstruction> instructions) {
    MethodInfo? origMaintain = AccessTools.Method(
      typeof(Sustainer), nameof(Sustainer.Maintain), Type.EmptyTypes);
    MethodInfo safeMaintain = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(MaintainIfNotNull));
    foreach (CodeInstruction instr in instructions) {
      if (origMaintain != null &&
          instr.opcode == OpCodes.Callvirt &&
          Equals(instr.operand, origMaintain)) {
        yield return new CodeInstruction(OpCodes.Call, safeMaintain) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
  }

  private static void MaintainIfNotNull(Sustainer? sustainer) {
    sustainer?.Maintain();
  }

  private static int PatchAbilityWarmupSymbol(Harmony harmony) {
    if (AccessTools.Field(
          typeof(AbilityDef), "warmupMoteSocialSymbolCached") == null) {
      return 0;
    }
    _warmupMoteSymbolCachedRef =
      AccessTools.FieldRefAccess<AbilityDef, Texture2D>(
        "warmupMoteSocialSymbolCached");
    return HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(AbilityDef),
      "get_WarmupMoteSocialSymbol",
      Type.EmptyTypes,
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixAbilityWarmupMoteSocialSymbol));
  }

  private static int PatchRandTls(Harmony harmony) {
    Type rand = typeof(Rand);
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    count += HarmonyPatchHelper.PatchRequired(
      harmony, rand, "set_Seed", new[] { typeof(int) }, patch,
      prefix: nameof(PrefixRandSetSeed));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, rand, "get_Value", Type.EmptyTypes, patch,
      prefix: nameof(PrefixRandGetValue));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, rand, "get_Int", Type.EmptyTypes, patch,
      prefix: nameof(PrefixRandGetInt));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, rand, "get_StateCompressed", Type.EmptyTypes, patch,
      prefix: nameof(PrefixRandGetStateCompressed));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, rand, "set_StateCompressed", new[] { typeof(ulong) }, patch,
      prefix: nameof(PrefixRandSetStateCompressed));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, rand, nameof(Rand.EnsureStateStackEmpty), Type.EmptyTypes,
      patch, prefix: nameof(PrefixRandEnsureStateStackEmpty));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, rand, nameof(Rand.PushState), Type.EmptyTypes, patch,
      prefix: nameof(PrefixRandPushState));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, rand, nameof(Rand.PopState), Type.EmptyTypes, patch,
      prefix: nameof(PrefixRandPopState));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, rand, nameof(Rand.TryRangeInclusiveWhere),
      new[] {
        typeof(int),
        typeof(int),
        typeof(Predicate<int>),
        typeof(int).MakeByRefType()
      },
      patch,
      prefix: nameof(PrefixRandTryRangeInclusiveWhere));

    return count;
  }

  private static int PatchDeferredMainThreadApis(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    Type sound = typeof(SoundStarter);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, sound, nameof(SoundStarter.PlayOneShot),
      new[] { typeof(SoundDef), typeof(SoundInfo) }, patch,
      prefix: nameof(PrefixPlayOneShot));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, sound, nameof(SoundStarter.PlayOneShotOnCamera),
      new[] { typeof(SoundDef), typeof(Map) }, patch,
      prefix: nameof(PrefixPlayOneShotOnCamera));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, sound, nameof(SoundStarter.TrySpawnSustainer),
      new[] { typeof(SoundDef), typeof(SoundInfo) }, patch,
      prefix: nameof(PrefixTrySpawnSustainer));

    Type messages = typeof(Messages);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, messages, nameof(Messages.Message),
      new[] {
        typeof(string),
        typeof(LookTargets),
        typeof(MessageTypeDef),
        typeof(Quest),
        typeof(bool)
      },
      patch, prefix: nameof(PrefixMessageQuest));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, messages, nameof(Messages.Message),
      new[] {
        typeof(string),
        typeof(LookTargets),
        typeof(MessageTypeDef),
        typeof(bool)
      },
      patch, prefix: nameof(PrefixMessageTargets));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, messages, nameof(Messages.Message),
      new[] { typeof(string), typeof(MessageTypeDef), typeof(bool) },
      patch, prefix: nameof(PrefixMessageSimple));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, messages, nameof(Messages.Message),
      new[] { typeof(Message), typeof(bool) },
      patch, prefix: nameof(PrefixMessageObj));

    Type letters = typeof(LetterStack);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, letters, nameof(LetterStack.ReceiveLetter),
      new[] {
        typeof(TaggedString),
        typeof(TaggedString),
        typeof(LetterDef),
        typeof(LookTargets),
        typeof(Faction),
        typeof(Quest),
        typeof(List<ThingDef>),
        typeof(string),
        typeof(int),
        typeof(bool)
      },
      patch, prefix: nameof(PrefixReceiveLetterFull));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, letters, nameof(LetterStack.ReceiveLetter),
      new[] {
        typeof(TaggedString),
        typeof(TaggedString),
        typeof(LetterDef),
        typeof(string),
        typeof(int),
        typeof(bool)
      },
      patch, prefix: nameof(PrefixReceiveLetterSimple));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, letters, nameof(LetterStack.ReceiveLetter),
      new[] { typeof(Letter), typeof(string), typeof(int), typeof(bool) },
      patch, prefix: nameof(PrefixReceiveLetterObj));

    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(WindowStack), nameof(WindowStack.Add),
      new[] { typeof(Window) }, patch,
      prefix: nameof(PrefixWindowStackAdd));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(Selector), nameof(Selector.Deselect),
      new[] { typeof(object) }, patch,
      prefix: nameof(PrefixSelectorDeselect));

    return count;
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

  private static int PatchHealthTrackerScratchBuffers(Harmony harmony) {
    Type healthTracker = typeof(Pawn_HealthTracker);
    FieldInfo tmpHediffs = AccessTools.Field(healthTracker, "tmpHediffs")
      ?? throw new MissingFieldException(
        healthTracker.FullName, "tmpHediffs");
    FieldInfo tmpRemoved =
      AccessTools.Field(healthTracker, "tmpRemovedHediffs")
      ?? throw new MissingFieldException(
        healthTracker.FullName, "tmpRemovedHediffs");

    _tmpHediffsField = tmpHediffs;
    _tmpRemovedHediffsField = tmpRemoved;
    _vanillaTmpHediffs = tmpHediffs.GetValue(null) as List<Hediff>
      ?? throw new InvalidOperationException(
        "Pawn_HealthTracker.tmpHediffs is null or unexpected type.");
    _vanillaTmpRemovedHediffs =
      tmpRemoved.GetValue(null) as HashSet<Hediff>
      ?? throw new InvalidOperationException(
        "Pawn_HealthTracker.tmpRemovedHediffs is null or unexpected type.");

    // Replace shared static tmpHediffs/tmpRemovedHediffs accesses with
    // per-thread buffers on workers to prevent concurrent List/HashSet
    // mutation during HealthTick, HealthTickInterval, and RemoveHediff.
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;
    count += HarmonyPatchHelper.PatchRequired(
      harmony,
      healthTracker,
      nameof(Pawn_HealthTracker.HealthTick),
      Type.EmptyTypes,
      patch,
      transpiler: nameof(TranspileHealthTrackerTmpBuffers));
    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      healthTracker,
      nameof(Pawn_HealthTracker.HealthTickInterval),
      new[] { typeof(int) },
      patch,
      transpiler: nameof(TranspileHealthTrackerTmpBuffers));
    count += HarmonyPatchHelper.PatchRequired(
      harmony,
      healthTracker,
      nameof(Pawn_HealthTracker.RemoveHediff),
      new[] { typeof(Hediff) },
      patch,
      transpiler: nameof(TranspileHealthTrackerTmpBuffers));
    return count;
  }

  private static IEnumerable<CodeInstruction>
    TranspileHealthTrackerTmpBuffers(
      IEnumerable<CodeInstruction> instructions,
      MethodBase original) {
    FieldInfo tmpHediffs = _tmpHediffsField!;
    FieldInfo tmpRemoved = _tmpRemovedHediffsField!;
    MethodInfo getHediffs = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(GetTmpHediffs));
    MethodInfo getRemoved = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(GetTmpRemovedHediffs));

    int replaced = 0;
    foreach (CodeInstruction instr in instructions) {
      if (instr.opcode == OpCodes.Ldsfld) {
        if (Equals(instr.operand, tmpHediffs)) {
          replaced++;
          yield return new CodeInstruction(OpCodes.Call, getHediffs) {
            labels = instr.labels,
            blocks = instr.blocks
          };
          continue;
        }
        if (Equals(instr.operand, tmpRemoved)) {
          replaced++;
          yield return new CodeInstruction(OpCodes.Call, getRemoved) {
            labels = instr.labels,
            blocks = instr.blocks
          };
          continue;
        }
      }
      yield return instr;
    }

    if (replaced == 0) {
      throw new InvalidOperationException(
        $"No tmpHediffs/tmpRemovedHediffs loads found in " +
        $"{original.DeclaringType?.FullName}.{original.Name}.");
    }
  }

  private static List<Hediff> GetTmpHediffs() {
    if (!ParallelTickContext.IsWorkerThread) {
      return _vanillaTmpHediffs!;
    }
    return _workerTmpHediffs ??= new List<Hediff>();
  }

  private static HashSet<Hediff> GetTmpRemovedHediffs() {
    if (!ParallelTickContext.IsWorkerThread) {
      return _vanillaTmpRemovedHediffs!;
    }
    return _workerTmpRemovedHediffs ??= new HashSet<Hediff>();
  }

  /// <summary>
  /// Clears thread-local health scratch buffers owned by the calling worker
  /// thread so finished pawn ticks do not retain stale hediff references.
  /// </summary>
  public static void ClearWorkerHealthBuffers() {
    List<Hediff>? hediffs = _workerTmpHediffs;
    if (hediffs != null && hediffs.Count > 0) {
      hediffs.Clear();
    }
    HashSet<Hediff>? removed = _workerTmpRemovedHediffs;
    if (removed != null && removed.Count > 0) {
      removed.Clear();
    }
    ClearWorkerCombatScratchBuffers();
  }

  private static int PatchHazardSites(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    // 1. ThingOwnerUtility (shared static scratch lists)
    Type owner = typeof(ThingOwnerUtility);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, owner, nameof(ThingOwnerUtility.GetAllThingsRecursively),
      new[] {
        typeof(IThingHolder),
        typeof(List<Thing>),
        typeof(bool),
        typeof(Predicate<IThingHolder>)
      },
      patch,
      prefix: nameof(EnterThingOwnerLock),
      finalizer: nameof(ExitThingOwnerLock));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, owner,
      nameof(ThingOwnerUtility.TryGetInnerInteractableThingOwner),
      new[] { typeof(Thing) }, patch,
      prefix: nameof(EnterThingOwnerLock),
      finalizer: nameof(ExitThingOwnerLock));

    // 2. RegionListersUpdater (shared static tmpRegions)
    Type rlu = typeof(RegionListersUpdater);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, rlu, nameof(RegionListersUpdater.RegisterInRegions),
      new[] { typeof(Thing), typeof(Map) }, patch,
      prefix: nameof(EnterMapMutationLock),
      finalizer: nameof(ExitMapMutationLock));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, rlu, nameof(RegionListersUpdater.DeregisterInRegions),
      new[] { typeof(Thing), typeof(Map) }, patch,
      prefix: nameof(EnterMapMutationLock),
      finalizer: nameof(ExitMapMutationLock));

    // 3. ReservationManager (reservations list + tmpReservers). Wrap with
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
      count += PatchAllWrappedMapMutation(harmony, res, resMethods[i]);
    }

    // 3b. Sibling reservation managers touched by ClearReservationsForJob.
    count += PatchAllWrappedMapMutation(
      harmony, typeof(Pawn), nameof(Pawn.ClearReservationsForJob));
    count += PatchSiblingReservationManagers(harmony);

    // 4. DesignationManager (designations dictionaries + tmpDesignations)
    Type des = typeof(DesignationManager);
    count += PatchGuardByName(
      harmony, des, nameof(DesignationManager.AddDesignation),
      new[] { typeof(Designation) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, des, nameof(DesignationManager.RemoveDesignation),
      new[] { typeof(Designation) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, des, nameof(DesignationManager.TryRemoveDesignation),
      new[] { typeof(IntVec3), typeof(DesignationDef) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, des, nameof(DesignationManager.RemoveAllDesignationsOn),
      new[] { typeof(Thing), typeof(bool) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, des, nameof(DesignationManager.TryRemoveDesignationOn),
      new[] { typeof(Thing), typeof(DesignationDef) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, des, nameof(DesignationManager.RemoveAllDesignationsOfDef),
      new[] { typeof(DesignationDef) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, des, nameof(DesignationManager.AllDesignationsAt),
      new[] { typeof(IntVec3) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));

    // 5. MapPawns (asserts main thread and reuses pooled result lists)
    // and PawnsFinder (reuses static pooled result lists).
    count += PatchMapPawnsAndPawnsFinder(harmony);

    // 6. MapDrawer (section dirty flags)
    Type drawer = typeof(MapDrawer);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, drawer, nameof(MapDrawer.MapMeshDirty),
      new[] { typeof(IntVec3), typeof(ulong) }, patch,
      prefix: nameof(EnterMapDrawerLock),
      finalizer: nameof(ExitMapDrawerLock));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, drawer, nameof(MapDrawer.MapMeshDirty),
      new[] { typeof(IntVec3), typeof(ulong), typeof(bool), typeof(bool) },
      patch,
      prefix: nameof(EnterMapDrawerLock),
      finalizer: nameof(ExitMapDrawerLock));

    // 7. WealthWatcher (shared tmpThings + cached totals)
    Type wealth = typeof(WealthWatcher);
    count += PatchAllOverloads(
      harmony, wealth, nameof(WealthWatcher.ForceRecount),
      nameof(EnterWealthLock), nameof(ExitWealthLock));
    count += PatchAllOverloads(
      harmony, wealth, "CalculateWealthFloors",
      nameof(EnterWealthLock), nameof(ExitWealthLock));

    // 8. SituationalThoughtHandler (per-handler striped lock)
    Type sit = typeof(SituationalThoughtHandler);
    count += PatchAllOverloads(
      harmony, sit, "UpdateAllMoodThoughts",
      nameof(EnterThoughtStripe), nameof(ExitThoughtStripe));
    count += PatchAllOverloads(
      harmony, sit, nameof(SituationalThoughtHandler.AppendMoodThoughts),
      nameof(EnterThoughtStripe), nameof(ExitThoughtStripe));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, sit,
      "RemoveExpiredThoughtsFromCache",
      Type.EmptyTypes, patch,
      prefix: nameof(EnterThoughtStripe),
      finalizer: nameof(ExitThoughtStripe));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, sit,
      "CheckRecalculateSocialThoughts",
      new[] { typeof(Pawn) }, patch,
      prefix: nameof(EnterThoughtStripe),
      finalizer: nameof(ExitThoughtStripe));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, sit,
      nameof(SituationalThoughtHandler.Notify_SituationalThoughtsDirty),
      Type.EmptyTypes, patch,
      prefix: nameof(EnterThoughtStripe),
      finalizer: nameof(ExitThoughtStripe));

    // 9. MemoryThoughtHandler (cross-pawn mutations use per-handler stripes)
    Type mem = typeof(MemoryThoughtHandler);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, mem, nameof(MemoryThoughtHandler.TryGainMemoryFast),
      new[] { typeof(ThoughtDef), typeof(Precept) }, patch,
      prefix: nameof(EnterThoughtStripe),
      finalizer: nameof(ExitThoughtStripe));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, mem, nameof(MemoryThoughtHandler.TryGainMemoryFast),
      new[] { typeof(ThoughtDef), typeof(int), typeof(Precept) }, patch,
      prefix: nameof(EnterThoughtStripe),
      finalizer: nameof(ExitThoughtStripe));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, mem, nameof(MemoryThoughtHandler.TryGainMemory),
      new[] { typeof(ThoughtDef), typeof(Pawn), typeof(Precept) }, patch,
      prefix: nameof(EnterThoughtStripe),
      finalizer: nameof(ExitThoughtStripe));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, mem, nameof(MemoryThoughtHandler.TryGainMemory),
      new[] { typeof(Thought_Memory), typeof(Pawn) }, patch,
      prefix: nameof(EnterThoughtStripe),
      finalizer: nameof(ExitThoughtStripe));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, mem, nameof(MemoryThoughtHandler.RemoveMemory),
      new[] { typeof(Thought_Memory) }, patch,
      prefix: nameof(EnterThoughtStripe),
      finalizer: nameof(ExitThoughtStripe));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, mem, "RemoveExpiredMemories",
      Type.EmptyTypes, patch,
      prefix: nameof(EnterThoughtStripe),
      finalizer: nameof(ExitThoughtStripe));

    // 10. PawnRenderTree (dynamicNodeTypeInstances initialization)
    count += PatchAllOverloads(
      harmony, typeof(PawnRenderTree), "SetupDynamicNodes",
      nameof(EnterRenderTreeLock), nameof(ExitRenderTreeLock));

    // 11. PawnCapacitiesHandler (prevents cross-thread CacheStatus.Caching
    // false recursion errors and dirty/read races under MapMutationLock).
    count += PatchAllWrappedMapMutation(
      harmony,
      typeof(PawnCapacitiesHandler),
      nameof(PawnCapacitiesHandler.GetLevel));
    count += PatchAllWrappedMapMutation(
      harmony,
      typeof(PawnCapacitiesHandler),
      nameof(PawnCapacitiesHandler.Notify_CapacityLevelsDirty));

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
      count += PatchAllWrappedMapMutation(harmony, dest, destMethods[i]);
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
      count += PatchAllWrappedMapMutation(harmony, enroute, enrouteMethods[i]);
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
      count += PatchAllWrappedMapMutation(harmony, phys, physMethods[i]);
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
      count += PatchAllWrappedMapMutation(harmony, atk, atkMethods[i]);
    }

    return count;
  }

  private static int PatchMapAndPathSafety(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    // ThingGrid mutations (movement registers/deregisters pawns)
    Type tg = typeof(ThingGrid);
    count += PatchGuardByName(
      harmony, tg, nameof(ThingGrid.Register), new[] { typeof(Thing) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, tg, "RegisterInCell",
      new[] { typeof(Thing), typeof(IntVec3) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, tg, nameof(ThingGrid.Deregister),
      new[] { typeof(Thing), typeof(bool) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, tg, "DeregisterInCell",
      new[] { typeof(Thing), typeof(IntVec3) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, tg, nameof(ThingGrid.ThingsListAt),
      new[] { typeof(IntVec3) }, patch,
      prefix: nameof(EnterMapMutationLock),
      postfix: nameof(SnapshotCellThingListPostfix),
      finalizer: nameof(ExitMapMutationLock));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, tg, nameof(ThingGrid.ThingsListAtFast),
      new[] { typeof(IntVec3) }, patch,
      prefix: nameof(EnterMapMutationLock),
      postfix: nameof(SnapshotCellThingListPostfix),
      finalizer: nameof(ExitMapMutationLock));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, tg, nameof(ThingGrid.ThingsListAtFast),
      new[] { typeof(int) }, patch,
      prefix: nameof(EnterMapMutationLock),
      postfix: nameof(SnapshotCellThingListPostfix),
      finalizer: nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, tg, nameof(ThingGrid.ThingAt),
      new[] { typeof(IntVec3), typeof(ThingCategory) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, tg, nameof(ThingGrid.ThingAt),
      new[] { typeof(IntVec3), typeof(ThingDef) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));

    // ListerThings mutations
    Type lt = typeof(ListerThings);
    count += PatchGuardByName(
      harmony, lt, nameof(ListerThings.Add), new[] { typeof(Thing) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, lt, nameof(ListerThings.Remove), new[] { typeof(Thing) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, lt, nameof(ListerThings.Clear), Type.EmptyTypes,
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));

    // PathFinder holds mutable per-map batch/queue state in 1.7.
    // PushRequest mutates workQueue concurrently across moving pawns.
    foreach (var m in AccessTools.GetDeclaredMethods(typeof(PathFinder))) {
      if (m.Name == nameof(PathFinder.FindPathNow) ||
          m.Name == nameof(PathFinder.PushRequest)) {
        harmony.Patch(
          m,
          prefix: new HarmonyMethod(patch, nameof(EnterPathFinderLock)),
          finalizer: new HarmonyMethod(patch, nameof(ExitPathFinderLock)));
        count++;
      }
    }

    // PawnPathPool holds a non-thread-safe Stack<PawnPath>.
    Type pathPool = typeof(PawnPathPool);
    count += PatchAllOverloads(
      harmony, pathPool, nameof(PawnPathPool.GetPath),
      nameof(EnterPathPoolLock), nameof(ExitPathPoolLock));
    count += PatchAllOverloads(
      harmony, pathPool, "ReturnPath",
      nameof(EnterPathPoolLock), nameof(ExitPathPoolLock));

    // Reachability holds mutable per-map BFS state (working flag, openQueue,
    // region lists, and ReachabilityCache.tmpCachedEntries). Guard with
    // MapMutationLock to avoid any deadlock with RegionGrid rebuilds or
    // ReservationManager calls.
    Type reach = typeof(Reachability);
    count += PatchGuardByName(
      harmony, reach, nameof(Reachability.CanReach),
      new[] {
        typeof(IntVec3),
        typeof(LocalTargetInfo),
        typeof(PathEndMode),
        typeof(TraverseParms)
      },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, reach, nameof(Reachability.CanReachMapEdge),
      new[] { typeof(IntVec3), typeof(TraverseParms) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, reach, nameof(Reachability.CanReachUnfogged),
      new[] { typeof(IntVec3), typeof(TraverseParms) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, reach, nameof(Reachability.ClearCache), Type.EmptyTypes,
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, reach, nameof(Reachability.ClearCacheFor),
      new[] { typeof(Pawn) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, reach, nameof(Reachability.ClearCacheForHostile),
      new[] { typeof(Thing) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));

    // RegionTraverser owns a static Queue<BFSWorker> and 8 shared
    // Region.closedIndex slots. Guard with MapMutationLock to match
    // Reachability -> RegionTraverser -> ReservationManager call ordering.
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
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, rt, nameof(RegionTraverser.RecreateWorkers),
      Type.EmptyTypes,
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));

    // GenClosest.RegionwiseBFSWorker uses non-thread-safe
    // SimplePool<RegionProcessorClosestThingReachable>, and global searches
    // enumerate live ListerThings lists. Wrap with First/Last so foreign
    // prefixes (e.g., OmniCrafter) run inside MapMutationLock.
    Type genClosest = typeof(GenClosest);
    count += PatchAllWrappedMapMutation(
      harmony, genClosest, nameof(GenClosest.ClosestThingReachable));
    count += PatchAllWrappedMapMutation(
      harmony, genClosest, nameof(GenClosest.RegionwiseBFSWorker));
    count += PatchAllWrappedMapMutation(
      harmony, genClosest, nameof(GenClosest.ClosestThing_Global));
    count += PatchAllWrappedMapMutation(
      harmony, genClosest, nameof(GenClosest.ClosestThing_Global_Reachable));

    // PawnPath.PeekNextCells(int, int) reuses a static List<IntVec3>.
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(PawnPath), nameof(PawnPath.PeekNextCells),
      new[] { typeof(int), typeof(int) }, patch,
      prefix: nameof(PrefixPawnPathPeekNextCells));

    count += PatchRoomSafety(harmony);

    return count;
  }

  private static int PatchRoomSafety(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    Type room = typeof(Room);
    int count = 0;

    var prefix = new HarmonyMethod(patch, nameof(EnterRoomLock));
    var finalizer = new HarmonyMethod(patch, nameof(ExitRoomLock));
    string[] targets = {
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
    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(room)) {
      if (m.IsStatic || m.IsAbstract || m.IsGenericMethodDefinition ||
          Array.IndexOf(targets, m.Name) < 0) {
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

  private static int PatchJobAndForeignCacheSafety(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    // Serialize job selection + start so singleton WorkGivers (e.g.
    // WorkGiver_DoBill.chosenIngThings, BulkLoadForTransporters) and
    // CanReserve -> StartJob -> Reserve sequences run atomically.
    count += PatchGuardByName(
      harmony, typeof(Pawn_JobTracker),
      "TryFindAndStartJob",
      Type.EmptyTypes,
      nameof(EnterJobStartLock), nameof(ExitJobStartLock));
    count += PatchGuardByName(
      harmony, typeof(Pawn_JobTracker),
      nameof(Pawn_JobTracker.CheckForJobOverride),
      new[] { typeof(float), typeof(bool) },
      nameof(EnterJobStartLock), nameof(ExitJobStartLock));

    // Also guard WorkGiver_DoBill static scratch buffers directly in case
    // any caller invokes them outside TryFindAndStartJob.
    Type doBill = typeof(WorkGiver_DoBill);
    count += PatchAllOverloads(
      harmony, doBill, "TryFindBestIngredientsHelper",
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchAllOverloads(
      harmony, doBill, "TryFindBestBillIngredientsInSet_AllowMix",
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchAllOverloads(
      harmony, doBill, "TryFindBestIngredientsInSet_NoMixHelper",
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));

    // JobMaker / ToilMaker pool objects via non-thread-safe SimplePool<T>
    // and allocate loadIDs via non-atomic UniqueIDsManager.GetNextID.
    count += PatchGuardByName(
      harmony, typeof(JobMaker), nameof(JobMaker.MakeJob),
      Type.EmptyTypes,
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

    // Thing.SpawnSetup / DeSpawn mutate spawnedThings, listerThings,
    // thingGrid, coverGrid, dynamicDrawManager, tooltipGiverList, etc.
    // Wrap with First/Last priority so other mods' hooks are serialized too.
    Type thingType = typeof(Thing);
    count += PatchWrappedMapMutation(
      harmony, thingType, nameof(Thing.SpawnSetup),
      new[] { typeof(Map), typeof(bool) });
    count += PatchWrappedMapMutation(
      harmony, thingType, nameof(Thing.DeSpawn),
      new[] { typeof(DestroyMode) });

    // RealtimeMoteList / Mote.DeSpawn mutate non-thread-safe List<Mote>.
    Type rml = typeof(RealtimeMoteList);
    count += PatchGuardByName(
      harmony, rml, nameof(RealtimeMoteList.MoteSpawned),
      new[] { typeof(Mote) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, rml, nameof(RealtimeMoteList.MoteDespawned),
      new[] { typeof(Mote) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, rml, nameof(RealtimeMoteList.Clear), Type.EmptyTypes,
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, rml, nameof(RealtimeMoteList.MoteListUpdate), Type.EmptyTypes,
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));

    // ResourceCounter mutates countedAmounts Dictionary<ThingDef, int>
    // during TryDropCarriedThing, TryStartCarry, and TryTransferToContainer.
    Type rc = typeof(ResourceCounter);
    count += PatchWrappedMapMutation(
      harmony, rc, nameof(ResourceCounter.UpdateResourceCounts),
      Type.EmptyTypes);
    count += PatchGuardByName(
      harmony, rc, "ResetResourceCounts", Type.EmptyTypes,
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, rc, nameof(ResourceCounter.CheckUpdateResource),
      new[] { typeof(Thing) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, rc, nameof(ResourceCounter.GetCount),
      new[] { typeof(ThingDef) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, rc, nameof(ResourceCounter.GetCountIn),
      new[] { typeof(ThingRequestGroup) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, rc, nameof(ResourceCounter.GetCountIn),
      new[] { typeof(ThingCategoryDef) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, rc, "get_TotalHumanEdibleNutrition", Type.EmptyTypes,
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, rc, "get_TotalHumanBabyEdibleNutrition", Type.EmptyTypes,
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, rc, nameof(ResourceCounter.ResourceCounterTick),
      Type.EmptyTypes,
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));

    // Missile Girl (vr.missilegirl / Cosmodrome.dll) caches
    // GenTemperature.ComfortableTemperatureRange in a non-thread-safe
    // Dictionary<int, ...> using Add() on cache miss. Serialize the full
    // Prefix -> body -> Postfix call under MapMutationLock on workers so
    // two workers missing the same pawn never call Add() twice.
    Type? mgTemp = AccessTools.TypeByName(
      "MissileGirl.Optimizations.GenTemperature_Patch");
    if (mgTemp != null) {
      count += PatchWrappedMapMutation(
        harmony,
        typeof(GenTemperature),
        nameof(GenTemperature.ComfortableTemperatureRange),
        new[] { typeof(Pawn) });
    }

    return count;
  }

  private static int PatchAllWrappedMapMutation(
    Harmony harmony,
    Type target,
    string name) {
    int count = 0;
    Type patch = typeof(ParallelHazardGuards);
    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(target)) {
      if (m.Name != name || m.IsAbstract || m.IsGenericMethodDefinition) {
        continue;
      }
      var firstPrefix = new HarmonyMethod(
        patch, nameof(EnterMapMutationLock)) {
        priority = Priority.First
      };
      var lastFinalizer = new HarmonyMethod(
        patch, nameof(ExitMapMutationLock)) {
        priority = Priority.Last
      };
      harmony.Patch(m, prefix: firstPrefix, finalizer: lastFinalizer);
      count++;
    }
    return count;
  }

  private static int PatchWrappedMapMutation(
    Harmony harmony,
    Type target,
    string name,
    Type[] args) {
    MethodInfo? method = AccessTools.Method(target, name, args);
    if (method == null) {
      return 0;
    }
    Type patch = typeof(ParallelHazardGuards);
    var firstPrefix = new HarmonyMethod(
      patch, nameof(EnterMapMutationLock)) {
      priority = Priority.First
    };
    var lastFinalizer = new HarmonyMethod(
      patch, nameof(ExitMapMutationLock)) {
      priority = Priority.Last
    };
    harmony.Patch(method, prefix: firstPrefix, finalizer: lastFinalizer);
    return 1;
  }

  private static int PatchMapPawnsAndPawnsFinder(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    Type mp = typeof(MapPawns);
    int count = 0;

    // Bypass MapPawns.AssertMainThread only on active parallel workers
    // because every public MapPawns entry point is serialized under
    // MapMutationLock and list results are snapshotted before unlock.
    count += HarmonyPatchHelper.PatchOptional(
      harmony, mp, "AssertMainThread", Type.EmptyTypes, patch,
      prefix: nameof(PrefixAssertMainThread));

    string[] mutators = {
      nameof(MapPawns.RegisterPawn),
      nameof(MapPawns.DeRegisterPawn),
      nameof(MapPawns.UpdateRegistryForPawn),
      nameof(MapPawns.RegisterShambler),
      nameof(MapPawns.DeregisterShambler)
    };
    for (int i = 0; i < mutators.Length; i++) {
      count += PatchGuardByName(
        harmony, mp, mutators[i], new[] { typeof(Pawn) },
        nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    }

    var prefix = new HarmonyMethod(patch, nameof(EnterMapPawnsReadLock));
    var finalizer = new HarmonyMethod(patch, nameof(ExitMapPawnsReadLock));
    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(mp)) {
      if (!m.IsPublic || m.IsStatic || m.IsAbstract ||
          m.IsGenericMethodDefinition || m.Name.StartsWith("<") ||
          m.Name == nameof(MapPawns.LogListedPawns) ||
          Array.IndexOf(mutators, m.Name) >= 0) {
        continue;
      }
      HarmonyMethod? postfix = ResolveSnapshotPostfix(m.ReturnType);
      harmony.Patch(m, prefix: prefix, postfix: postfix, finalizer: finalizer);
      count++;
    }

    Type pf = typeof(PawnsFinder);
    count += PatchGuardByName(
      harmony, pf, nameof(PawnsFinder.Clear), Type.EmptyTypes,
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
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
    int count = 0;
    Type patch = typeof(ParallelHazardGuards);
    foreach (var m in AccessTools.GetDeclaredMethods(target)) {
      if (m.Name != name || m.IsAbstract || m.IsGenericMethodDefinition) {
        continue;
      }
      harmony.Patch(
        m,
        prefix: new HarmonyMethod(patch, prefix),
        finalizer: new HarmonyMethod(patch, finalizer));
      count++;
    }
    return count;
  }

  // ---- TLS Rand handlers ----

  private static bool PrefixRandSetSeed(int value) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (ParallelTickContext.WorkerStateStack.Count == 0) {
      ParallelPawnTickModule.CommitQueue.Enqueue(static () =>
        Log.ErrorOnce(
          "[PerformanceEnhancer] Rand.Seed set with empty state stack. " +
          "Call PushState() first.",
          825173556));
    }
    ParallelTickContext.WorkerSeed = value;
    ParallelTickContext.WorkerIterations = 0;
    return false;
  }

  private static bool PrefixRandGetValue(ref float __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    int iter = ParallelTickContext.WorkerIterations;
    ParallelTickContext.WorkerIterations = iter + 1;
    int hash = MurmurHash.GetInt(
      (uint)ParallelTickContext.WorkerSeed, (uint)iter);
    __result = (float)(((double)hash - -2147483648.0) / 4294967295.0);
    return false;
  }

  private static bool PrefixRandGetInt(ref int __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    int iter = ParallelTickContext.WorkerIterations;
    ParallelTickContext.WorkerIterations = iter + 1;
    __result = MurmurHash.GetInt(
      (uint)ParallelTickContext.WorkerSeed, (uint)iter);
    return false;
  }

  private static bool PrefixRandGetStateCompressed(ref ulong __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    __result = ParallelTickContext.WorkerStateCompressed;
    return false;
  }

  private static bool PrefixRandSetStateCompressed(ulong value) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelTickContext.SetWorkerStateCompressed(value);
    return false;
  }

  private static bool PrefixRandEnsureStateStackEmpty() {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    Stack<ulong> stack = ParallelTickContext.WorkerStateStack;
    if (stack.Count > 0) {
      int leftover = stack.Count;
      ParallelPawnTickModule.CommitQueue.Enqueue(() =>
        Log.Warning(
          $"[PerformanceEnhancer] Worker Rand state stack had {leftover} " +
          "entries; clearing."));
      stack.Clear();
    }
    return false;
  }

  private static bool PrefixRandPushState() {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelTickContext.WorkerStateStack.Push(
      ParallelTickContext.WorkerStateCompressed);
    return false;
  }

  private static bool PrefixRandPopState() {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    Stack<ulong> stack = ParallelTickContext.WorkerStateStack;
    if (stack.Count > 0) {
      ParallelTickContext.SetWorkerStateCompressed(stack.Pop());
    }
    return false;
  }

  private static bool PrefixRandTryRangeInclusiveWhere(
    int from,
    int to,
    Predicate<int> predicate,
    ref int value,
    ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    int num = to - from + 1;
    if (num <= 0) {
      value = 0;
      __result = false;
      return false;
    }
    int attempts = Mathf.Max(Mathf.RoundToInt(Mathf.Sqrt(num)), 5);
    for (int i = 0; i < attempts; i++) {
      int candidate = NextWorkerRangeInclusive(from, to);
      if (predicate(candidate)) {
        value = candidate;
        __result = true;
        return false;
      }
    }
    List<int> tmp = ParallelTickContext.WorkerTmpRange;
    tmp.Clear();
    for (int n = from; n <= to; n++) {
      tmp.Add(n);
    }
    for (int i = tmp.Count - 1; i > 0; i--) {
      int swapIdx = NextWorkerRangeInclusive(0, i);
      (tmp[i], tmp[swapIdx]) = (tmp[swapIdx], tmp[i]);
    }
    for (int i = 0; i < tmp.Count; i++) {
      if (predicate(tmp[i])) {
        value = tmp[i];
        __result = true;
        return false;
      }
    }
    value = 0;
    __result = false;
    return false;
  }

  private static int NextWorkerRangeInclusive(int min, int max) {
    if (max <= min) {
      return min;
    }
    int iter = ParallelTickContext.WorkerIterations;
    ParallelTickContext.WorkerIterations = iter + 1;
    int hash = MurmurHash.GetInt(
      (uint)ParallelTickContext.WorkerSeed, (uint)iter);
    long range = (long)max - min + 1L;
    long offset = (long)(uint)hash % range;
    return (int)(min + offset);
  }

  // ---- Deferred main-thread API handlers ----

  private static bool PrefixPlayOneShot(SoundDef soundDef, SoundInfo info) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      soundDef.PlayOneShot(info));
    return false;
  }

  private static bool PrefixPlayOneShotOnCamera(
    SoundDef soundDef, Map onlyThisMap) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      soundDef.PlayOneShotOnCamera(onlyThisMap));
    return false;
  }

  private static bool PrefixTrySpawnSustainer(ref Sustainer? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    // Sustainer handles are maintained every tick by callers; skip creation
    // while on worker threads so callers never pile up orphan sustainers.
    __result = null;
    return false;
  }

  private static bool PrefixMessageQuest(
    string text,
    LookTargets lookTargets,
    MessageTypeDef def,
    Quest quest,
    bool historical) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      Messages.Message(text, lookTargets, def, quest, historical));
    return false;
  }

  private static bool PrefixMessageTargets(
    string text,
    LookTargets lookTargets,
    MessageTypeDef def,
    bool historical) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      Messages.Message(text, lookTargets, def, historical));
    return false;
  }

  private static bool PrefixMessageSimple(
    string text, MessageTypeDef def, bool historical) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      Messages.Message(text, def, historical));
    return false;
  }

  private static bool PrefixMessageObj(Message msg, bool historical) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      Messages.Message(msg, historical));
    return false;
  }

  private static bool PrefixReceiveLetterFull(
    LetterStack __instance,
    TaggedString label,
    TaggedString text,
    LetterDef textLetterDef,
    LookTargets lookTargets,
    Faction relatedFaction,
    Quest quest,
    List<ThingDef> hyperlinkThingDefs,
    string debugInfo,
    int delayTicks,
    bool playSound) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      __instance.ReceiveLetter(
        label, text, textLetterDef, lookTargets, relatedFaction, quest,
        hyperlinkThingDefs, debugInfo, delayTicks, playSound));
    return false;
  }

  private static bool PrefixReceiveLetterSimple(
    LetterStack __instance,
    TaggedString label,
    TaggedString text,
    LetterDef textLetterDef,
    string debugInfo,
    int delayTicks,
    bool playSound) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      __instance.ReceiveLetter(
        label, text, textLetterDef, debugInfo, delayTicks, playSound));
    return false;
  }

  private static bool PrefixReceiveLetterObj(
    LetterStack __instance,
    Letter let,
    string debugInfo,
    int delayTicks,
    bool playSound) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      __instance.ReceiveLetter(let, debugInfo, delayTicks, playSound));
    return false;
  }

  private static bool PrefixWindowStackAdd(
    WindowStack __instance, Window window) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      __instance.Add(window));
    return false;
  }

  private static bool PrefixSelectorDeselect(
    Selector __instance, object obj) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      __instance.Deselect(obj));
    return false;
  }

  // ---- Exception-safe lock/unlock pairs ----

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

  private static bool PrefixAbilityWarmupMoteSocialSymbol(
    AbilityDef __instance,
    ref Texture2D? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (__instance == null ||
        __instance.warmupMoteSocialSymbol.NullOrEmpty()) {
      __result = null;
      return false;
    }
    Texture2D? cached = _warmupMoteSymbolCachedRef!(__instance);
    if (cached != null) {
      __result = cached;
      return false;
    }
    if (PendingAbilitySymbols.TryAdd(__instance, 0)) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() => {
        _ = __instance.WarmupMoteSocialSymbol;
      });
    }
    __result = null;
    return false;
  }

  private static bool PrefixInteractionDefGetSymbol(
    InteractionDef __instance,
    ref Texture2D? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (__instance == null ||
        _interactionSymbolRef == null ||
        _interactionSymbolTexRef == null) {
      __result = null;
      return false;
    }
    Texture2D? cached = _interactionSymbolTexRef(__instance);
    if (cached != null) {
      __result = cached;
      return false;
    }
    string path = _interactionSymbolRef(__instance);
    if (path.NullOrEmpty()) {
      __result = null;
      return false;
    }
    if (PendingInteractionSymbols.TryAdd(__instance, 0)) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() => {
        Texture2D? tex = ContentFinder<Texture2D>.Get(
          path, reportFailure: false);
        if (tex != null) {
          _interactionSymbolTexRef(__instance) = tex;
        }
      });
    }
    __result = null;
    return false;
  }

  private static bool PrefixMakeInteractionBubble(
    Pawn initiator,
    Pawn recipient,
    ThingDef interactionMote,
    Texture2D symbol,
    Color? iconColor,
    ref MoteBubble? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (symbol != null && initiator != null) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() => {
        if (initiator.Spawned && !initiator.Destroyed) {
          MoteMaker.MakeInteractionBubble(
            initiator, recipient, interactionMote, symbol, iconColor);
        }
      });
    }
    __result = null;
    return false;
  }

  private static bool PrefixMakeSpeechBubble(
    Pawn initiator,
    Texture2D symbol,
    ref MoteBubble? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (symbol != null && initiator != null) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() => {
        if (initiator.Spawned && !initiator.Destroyed) {
          MoteMaker.MakeSpeechBubble(initiator, symbol);
        }
      });
    }
    __result = null;
    return false;
  }

  private static bool PrefixAssertMainThread() =>
    !ParallelTickContext.IsWorkerThread;

  private static void EnterMapPawnsReadLock(out int __state) {
    if (!ParallelTickContext.IsWorkerThread) {
      __state = 0;
      return;
    }
    MapMutationLock.Enter();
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
    MapMutationLock.Exit();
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
      __result = new List<Pawn>(__result);
    }
  }

  private static void SnapshotFactionListPostfix(
    int __state,
    ref List<Faction>? __result) {
    if (__state == 2 && __result != null) {
      __result = new List<Faction>(__result);
    }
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
    MapMutationLock.Enter();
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
    MapMutationLock.Exit();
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
