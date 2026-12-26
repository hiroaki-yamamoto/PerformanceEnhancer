using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using RimWorld;
using Verse;
using Verse.AI;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Combat, battle-log, fleck, mood-bubble, path-stand-cell, and static
/// scratch-buffer thread-safety guards for <see cref="ParallelHazardGuards"/>.
/// </summary>
internal static partial class ParallelHazardGuards {
  // Captured vanilla static scratch-field references (initialized once).
  private static FieldInfo? _hsTmpInjuredPartsField;
  private static FieldInfo? _hsTmpNaturallyHealingField;
  private static List<BodyPartRecord>? _vanillaHsTmpInjuredParts;
  private static List<BodyPartRecord>? _vanillaHsTmpNaturallyHealing;

  private static FieldInfo? _thTmpThoughtsField;
  private static FieldInfo? _thTmpTotalMoodField;
  private static FieldInfo? _thTmpSocialField;
  private static FieldInfo? _thTmpTotalOpinionField;
  private static List<Thought>? _vanillaThTmpThoughts;
  private static List<Thought>? _vanillaThTmpTotalMood;
  private static List<ISocialThought>? _vanillaThTmpSocial;
  private static List<ISocialThought>? _vanillaThTmpTotalOpinion;

  private static FieldInfo? _atfTmpTargetsField;
  private static FieldInfo? _atfAvailShootingField;
  private static FieldInfo? _atfTmpScoresField;
  private static FieldInfo? _atfTmpCanShootField;
  private static FieldInfo? _atfTempDestField;
  private static FieldInfo? _atfTempSourceField;
  private static List<IAttackTarget>? _vanillaAtfTmpTargets;
  private static List<Pair<IAttackTarget, float>>? _vanillaAtfAvailShooting;
  private static List<float>? _vanillaAtfTmpScores;
  private static List<bool>? _vanillaAtfTmpCanShoot;
  private static List<IntVec3>? _vanillaAtfTempDest;
  private static List<IntVec3>? _vanillaAtfTempSource;

  private static FieldInfo? _verbTempLeanSourcesField;
  private static FieldInfo? _verbTempDestField;
  private static List<IntVec3>? _vanillaVerbTempLeanSources;
  private static List<IntVec3>? _vanillaVerbTempDest;

  private static FieldInfo? _sluTempSourceField;
  private static FieldInfo? _sluTempDestField;
  private static List<IntVec3>? _vanillaSluTempSource;
  private static List<IntVec3>? _vanillaSluTempDest;

  private static FieldInfo? _genSightTmpCellsField;
  private static List<IntVec3>? _vanillaGenSightTmpCells;

  private static FieldInfo? _mvMeleeVerbsField;
  private static FieldInfo? _mvVerbsToAddField;
  private static FieldInfo? _mvVerbCategoriesField;
  private static FieldInfo? _mvInitialWeightsField;
  private static List<VerbEntry>? _vanillaMvMeleeVerbs;
  private static List<Verb>? _vanillaMvVerbsToAdd;
  private static List<VerbSelectionCategory>? _vanillaMvVerbCategories;
  private static List<float>? _vanillaMvInitialWeights;

  private static FieldInfo? _sruTmpSpousesField;
  private static FieldInfo? _sruTmpLoveRelationsField;
  private static FieldInfo? _sruTmpLoveClusterPawnsField;
  private static FieldInfo? _sruTmpStackField;
  private static List<Pawn>? _vanillaSruTmpSpouses;
  private static List<DirectPawnRelation>? _vanillaSruTmpLoveRelations;
  private static List<Pawn>? _vanillaSruTmpLoveClusterPawns;
  private static Stack<Pawn>? _vanillaSruTmpStack;

  private static FieldInfo? _lpruTmpExistingPartnersField;
  private static List<DirectPawnRelation>? _vanillaLpruTmpExistingPartners;

  private static FieldInfo? _bedTmpInteractionCellsField;
  private static List<IntVec3>? _vanillaBedTmpInteractionCells;

  private static FieldInfo? _tendTmpHediffsField;
  private static FieldInfo? _tendTmpHediffsToTendField;
  private static FieldInfo? _tendTmpHediffsWithPriorityField;
  private static List<Hediff>? _vanillaTendTmpHediffs;
  private static List<Hediff>? _vanillaTendTmpHediffsToTend;
  private static List<Pair<Hediff, float>>? _vanillaTendTmpHediffsWithPriority;

  private static FieldInfo? _preceptTmpThoughtsField;
  private static AccessTools.FieldRef<Precept, List<Thought_Situational>>?
    _preceptTmpThoughtsRef;

  private const int AutoTurretsLoopGuardLimit = 40;
  private static HashSet<MethodBase>? _autoTurretsReported;

  // Unified immutable-after-ApplyAll map of static scratch FieldInfo -> TLS
  // getter MethodInfo so Harmony re-patching at runtime always preserves
  // every replacement.
  private static readonly Dictionary<FieldInfo, MethodInfo>
    ScratchFieldMap = new();

  // Per-worker thread-local scratch buffers (zero contention).
  [ThreadStatic]
  private static List<BodyPartRecord>? _workerHsTmpInjuredParts;
  [ThreadStatic]
  private static List<BodyPartRecord>? _workerHsTmpNaturallyHealing;

  [ThreadStatic]
  private static List<Thought>? _workerThTmpThoughts;
  [ThreadStatic]
  private static List<Thought>? _workerThTmpTotalMood;
  [ThreadStatic]
  private static List<ISocialThought>? _workerThTmpSocial;
  [ThreadStatic]
  private static List<ISocialThought>? _workerThTmpTotalOpinion;

  [ThreadStatic]
  private static List<IAttackTarget>? _workerAtfTmpTargets;
  [ThreadStatic]
  private static List<Pair<IAttackTarget, float>>? _workerAtfAvailShooting;
  [ThreadStatic]
  private static List<float>? _workerAtfTmpScores;
  [ThreadStatic]
  private static List<bool>? _workerAtfTmpCanShoot;
  [ThreadStatic]
  private static List<IntVec3>? _workerAtfTempDest;
  [ThreadStatic]
  private static List<IntVec3>? _workerAtfTempSource;

  [ThreadStatic]
  private static List<IntVec3>? _workerVerbTempLeanSources;
  [ThreadStatic]
  private static List<IntVec3>? _workerVerbTempDest;

  [ThreadStatic]
  private static List<IntVec3>? _workerSluTempSource;
  [ThreadStatic]
  private static List<IntVec3>? _workerSluTempDest;

  [ThreadStatic]
  private static List<IntVec3>? _workerGenSightTmpCells;

  [ThreadStatic]
  private static List<VerbEntry>? _workerMvMeleeVerbs;
  [ThreadStatic]
  private static List<Verb>? _workerMvVerbsToAdd;
  [ThreadStatic]
  private static List<VerbSelectionCategory>? _workerMvVerbCategories;
  [ThreadStatic]
  private static List<float>? _workerMvInitialWeights;

  [ThreadStatic]
  private static List<Pawn>? _workerSruTmpSpouses;
  [ThreadStatic]
  private static List<DirectPawnRelation>? _workerSruTmpLoveRelations;
  [ThreadStatic]
  private static List<Pawn>? _workerSruTmpLoveClusterPawns;
  [ThreadStatic]
  private static Stack<Pawn>? _workerSruTmpStack;

  [ThreadStatic]
  private static List<DirectPawnRelation>? _workerLpruTmpExistingPartners;

  [ThreadStatic]
  private static List<IntVec3>? _workerBedTmpInteractionCells;

  [ThreadStatic]
  private static List<Hediff>? _workerTendTmpHediffs;
  [ThreadStatic]
  private static List<Hediff>? _workerTendTmpHediffsToTend;
  [ThreadStatic]
  private static List<Pair<Hediff, float>>? _workerTendTmpHediffsWithPriority;

  [ThreadStatic]
  private static List<Thought_Situational>? _workerPreceptTmpThoughts;

  [ThreadStatic]
  private static Dictionary<MethodBase, int>? _workerLoopGuardDepth;

  private static int PatchCombatAndScratchSafety(Harmony harmony) {
    int count = 0;
    count += PatchFleckManagerSafety(harmony);
    count += PatchBattleLogSafety(harmony);
    count += PatchGenPlaceSafety(harmony);
    count += PatchMoodThoughtBubbleSafety(harmony);
    count += PatchHediffSetScratchBuffers(harmony);
    count += PatchThoughtHandlerScratchBuffers(harmony);
    count += PatchRelationScratchBuffers(harmony);
    count += PatchAttackTargetSafety(harmony);
    count += PatchVerbAndSightScratchBuffers(harmony);
    count += PatchCellFinderAndDijkstraSafety(harmony);
    count += PatchBedAndTendScratchBuffers(harmony);
    count += PatchPreceptTmpThoughtsSafety(harmony);
    count += PatchOmniCrafterSightSafety(harmony);
    count += PatchForeignCombatTargetingSafety(harmony);
    count += PatchAutoTurretsLoopGuardSafety(harmony);
    count += PatchMvcfManagedVerbSafety(harmony);
    return count;
  }

  /// <summary>
  /// Clears reference-holding thread-local scratch lists at the end of a
  /// worker pawn tick so destroyed pawns, thoughts, or verbs are not kept
  /// alive on thread-pool threads.
  /// </summary>
  private static void ClearWorkerCombatScratchBuffers() {
    ClearList(_workerHsTmpInjuredParts);
    ClearList(_workerHsTmpNaturallyHealing);
    ClearList(_workerThTmpThoughts);
    ClearList(_workerThTmpTotalMood);
    ClearList(_workerThTmpSocial);
    ClearList(_workerThTmpTotalOpinion);
    ClearList(_workerAtfTmpTargets);
    ClearList(_workerAtfAvailShooting);
    ClearList(_workerMvMeleeVerbs);
    ClearList(_workerMvVerbsToAdd);
    ClearList(_workerSruTmpSpouses);
    ClearList(_workerSruTmpLoveRelations);
    ClearList(_workerSruTmpLoveClusterPawns);
    if (_workerSruTmpStack != null && _workerSruTmpStack.Count > 0) {
      _workerSruTmpStack.Clear();
    }
    ClearList(_workerLpruTmpExistingPartners);
    ClearList(_workerBedTmpInteractionCells);
    ClearList(_workerTendTmpHediffs);
    ClearList(_workerTendTmpHediffsToTend);
    ClearList(_workerTendTmpHediffsWithPriority);
    ClearList(_workerPreceptTmpThoughts);
  }

  private static void ClearList<T>(List<T>? list) {
    if (list != null && list.Count > 0) {
      list.Clear();
    }
  }

  // ---- FleckManager (non-thread-safe FleckSystemBase<T> lists) ----

  private static int PatchFleckManagerSafety(Harmony harmony) {
    return HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(FleckManager),
      nameof(FleckManager.CreateFleck),
      new[] { typeof(FleckCreationData) },
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixFleckManagerCreateFleck));
  }

  private static bool PrefixFleckManagerCreateFleck(
    FleckManager __instance,
    FleckCreationData fleckData) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (__instance != null) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() =>
        __instance.CreateFleck(fleckData));
    }
    return false;
  }

  // ---- BattleLog (non-thread-safe battles / cachedActiveEntries) ----

  private static int PatchBattleLogSafety(Harmony harmony) {
    Type bl = typeof(BattleLog);
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    // Defer mutations so workers never race on BattleLog.battles,
    // Battle.entries, or BattleLog.ReduceToCapacity (and never corrupt
    // BattleLog for subsequent main-thread projectile ticks).
    count += HarmonyPatchHelper.PatchOptional(
      harmony, bl, nameof(BattleLog.Add), new[] { typeof(LogEntry) },
      patch, prefix: nameof(PrefixBattleLogAdd));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, bl, nameof(BattleLog.RemoveEntry), new[] { typeof(LogEntry) },
      patch, prefix: nameof(PrefixBattleLogRemoveEntry));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, bl, nameof(BattleLog.Notify_PawnDiscarded),
      new[] { typeof(Pawn), typeof(bool) },
      patch, prefix: nameof(PrefixBattleLogNotifyPawnDiscarded));

    // Guard read helpers that lazily rebuild cachedActiveEntries.
    count += PatchGuardByName(
      harmony, bl, nameof(BattleLog.IsEntryActive),
      new[] { typeof(LogEntry) },
      nameof(EnterBattleLogLock), nameof(ExitBattleLogLock));
    count += PatchGuardByName(
      harmony, bl, nameof(BattleLog.AnyEntryConcerns),
      new[] { typeof(Pawn) },
      nameof(EnterBattleLogLock), nameof(ExitBattleLogLock));

    return count;
  }

  private static bool PrefixBattleLogAdd(
    BattleLog __instance, LogEntry entry) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (__instance != null && entry != null) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() =>
        __instance.Add(entry));
    }
    return false;
  }

  private static bool PrefixBattleLogRemoveEntry(
    BattleLog __instance, LogEntry log) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (__instance != null && log != null) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() =>
        __instance.RemoveEntry(log));
    }
    return false;
  }

  private static bool PrefixBattleLogNotifyPawnDiscarded(
    BattleLog __instance, Pawn p, bool silentlyRemoveReferences) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (__instance != null && p != null) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() =>
        __instance.Notify_PawnDiscarded(p, silentlyRemoveReferences));
    }
    return false;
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

  // ---- GenPlace (static cellThings & thingList + atomic stacking) ----

  private static int PatchGenPlaceSafety(Harmony harmony) {
    Type gp = typeof(GenPlace);
    int count = 0;

    count += PatchGuardByName(
      harmony, gp, "TryPlaceDirect",
      new[] {
        typeof(Thing),
        typeof(IntVec3),
        typeof(Rot4),
        typeof(Map),
        typeof(Thing).MakeByRefType(),
        typeof(Action<Thing, int>)
      },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, gp, "PlaceSpotQualityAt",
      new[] {
        typeof(IntVec3),
        typeof(Rot4),
        typeof(Map),
        typeof(Thing),
        typeof(IntVec3),
        typeof(bool),
        typeof(Predicate<IntVec3>)
      },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));

    return count;
  }

  // ---- MoteMaker thought bubbles (MaterialPool.MatFrom on main thread) ----

  private static int PatchMoodThoughtBubbleSafety(Harmony harmony) {
    Type mm = typeof(MoteMaker);
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    count += HarmonyPatchHelper.PatchOptional(
      harmony, mm, nameof(MoteMaker.MakeMoodThoughtBubble),
      new[] { typeof(Pawn), typeof(Thought) },
      patch, prefix: nameof(PrefixMakeMoodThoughtBubble));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, mm, nameof(MoteMaker.MakeThoughtBubble),
      new[] { typeof(Pawn), typeof(string), typeof(bool) },
      patch, prefix: nameof(PrefixMakeThoughtBubble));

    return count;
  }

  private static bool PrefixMakeMoodThoughtBubble(
    Pawn pawn,
    Thought thought,
    ref MoteBubble? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (pawn != null && thought != null) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() => {
        if (pawn.Spawned && !pawn.Destroyed) {
          MoteMaker.MakeMoodThoughtBubble(pawn, thought);
        }
      });
    }
    __result = null;
    return false;
  }

  private static bool PrefixMakeThoughtBubble(
    Pawn pawn,
    string iconPath,
    bool maintain,
    ref MoteBubble? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (pawn != null && !iconPath.NullOrEmpty()) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() => {
        if (pawn.Spawned && !pawn.Destroyed) {
          MoteMaker.MakeThoughtBubble(pawn, iconPath, maintain);
        }
      });
    }
    __result = null;
    return false;
  }

  // ---- HediffSet static scratch lists ----

  private static int PatchHediffSetScratchBuffers(Harmony harmony) {
    Type hs = typeof(HediffSet);
    var map = ScratchFieldMap;
    TryBindScratch<List<BodyPartRecord>>(
      hs, "tmpInjuredParts",
      ref _hsTmpInjuredPartsField, ref _vanillaHsTmpInjuredParts,
      nameof(GetHsTmpInjuredParts), map);
    TryBindScratch<List<BodyPartRecord>>(
      hs, "tmpNaturallyHealingInjuredParts",
      ref _hsTmpNaturallyHealingField, ref _vanillaHsTmpNaturallyHealing,
      nameof(GetHsTmpNaturallyHealing), map);

    return PatchScratchMethods(
      harmony,
      map,
      (hs, nameof(HediffSet.GetInjuredParts), Type.EmptyTypes),
      (hs, nameof(HediffSet.GetNaturallyHealingInjuredParts),
        Type.EmptyTypes));
  }

  private static List<BodyPartRecord> GetHsTmpInjuredParts() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerHsTmpInjuredParts ??= new List<BodyPartRecord>())
      : _vanillaHsTmpInjuredParts!;

  private static List<BodyPartRecord> GetHsTmpNaturallyHealing() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerHsTmpNaturallyHealing ??= new List<BodyPartRecord>())
      : _vanillaHsTmpNaturallyHealing!;

  // ---- ThoughtHandler static scratch lists ----

  private static int PatchThoughtHandlerScratchBuffers(Harmony harmony) {
    Type th = typeof(ThoughtHandler);
    var map = ScratchFieldMap;
    TryBindScratch<List<Thought>>(
      th, "tmpThoughts",
      ref _thTmpThoughtsField, ref _vanillaThTmpThoughts,
      nameof(GetThTmpThoughts), map);
    TryBindScratch<List<Thought>>(
      th, "tmpTotalMoodOffsetThoughts",
      ref _thTmpTotalMoodField, ref _vanillaThTmpTotalMood,
      nameof(GetThTmpTotalMood), map);
    TryBindScratch<List<ISocialThought>>(
      th, "tmpSocialThoughts",
      ref _thTmpSocialField, ref _vanillaThTmpSocial,
      nameof(GetThTmpSocial), map);
    TryBindScratch<List<ISocialThought>>(
      th, "tmpTotalOpinionOffsetThoughts",
      ref _thTmpTotalOpinionField, ref _vanillaThTmpTotalOpinion,
      nameof(GetThTmpTotalOpinion), map);

    return PatchScratchMethods(
      harmony,
      map,
      (th, nameof(ThoughtHandler.MoodOffsetOfGroup),
        new[] { typeof(Thought) }),
      (th, nameof(ThoughtHandler.TotalMoodOffset), Type.EmptyTypes),
      (th, nameof(ThoughtHandler.OpinionOffsetOfGroup),
        new[] { typeof(ISocialThought), typeof(Pawn) }),
      (th, nameof(ThoughtHandler.TotalOpinionOffset),
        new[] { typeof(Pawn) }));
  }

  private static List<Thought> GetThTmpThoughts() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerThTmpThoughts ??= new List<Thought>())
      : _vanillaThTmpThoughts!;

  private static List<Thought> GetThTmpTotalMood() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerThTmpTotalMood ??= new List<Thought>())
      : _vanillaThTmpTotalMood!;

  private static List<ISocialThought> GetThTmpSocial() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerThTmpSocial ??= new List<ISocialThought>())
      : _vanillaThTmpSocial!;

  private static List<ISocialThought> GetThTmpTotalOpinion() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerThTmpTotalOpinion ??= new List<ISocialThought>())
      : _vanillaThTmpTotalOpinion!;

  // ---- SpouseRelationUtility / LovePartnerRelationUtility scratch lists ----

  private static int PatchRelationScratchBuffers(Harmony harmony) {
    var map = ScratchFieldMap;
    Type sru = typeof(SpouseRelationUtility);
    TryBindScratch<List<Pawn>>(
      sru, "tmpSpouses",
      ref _sruTmpSpousesField, ref _vanillaSruTmpSpouses,
      nameof(GetSruTmpSpouses), map);
    TryBindScratch<List<DirectPawnRelation>>(
      sru, "tmpLoveRelations",
      ref _sruTmpLoveRelationsField, ref _vanillaSruTmpLoveRelations,
      nameof(GetSruTmpLoveRelations), map);
    TryBindScratch<List<Pawn>>(
      sru, "tmpLoveClusterPawns",
      ref _sruTmpLoveClusterPawnsField, ref _vanillaSruTmpLoveClusterPawns,
      nameof(GetSruTmpLoveClusterPawns), map);
    TryBindScratch<Stack<Pawn>>(
      sru, "tmpStack",
      ref _sruTmpStackField, ref _vanillaSruTmpStack,
      nameof(GetSruTmpStack), map);

    Type lpru = typeof(LovePartnerRelationUtility);
    TryBindScratch<List<DirectPawnRelation>>(
      lpru, "tmpExistingLovePartners",
      ref _lpruTmpExistingPartnersField, ref _vanillaLpruTmpExistingPartners,
      nameof(GetLpruTmpExistingPartners), map);

    int count = 0;
    count += PatchAllScratchMethods(harmony, sru, nameof(
      SpouseRelationUtility.GetSpouses));
    count += PatchAllScratchMethods(harmony, sru, nameof(
      SpouseRelationUtility.GetLoveRelations));
    count += PatchAllScratchMethods(harmony, sru, nameof(
      SpouseRelationUtility.GetLoveCluster));
    count += PatchAllScratchMethods(harmony, lpru, nameof(
      LovePartnerRelationUtility.ExistingLovePartners));
    return count;
  }

  private static List<Pawn> GetSruTmpSpouses() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerSruTmpSpouses ??= new List<Pawn>())
      : _vanillaSruTmpSpouses!;

  private static List<DirectPawnRelation> GetSruTmpLoveRelations() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerSruTmpLoveRelations ??= new List<DirectPawnRelation>())
      : _vanillaSruTmpLoveRelations!;

  private static List<Pawn> GetSruTmpLoveClusterPawns() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerSruTmpLoveClusterPawns ??= new List<Pawn>())
      : _vanillaSruTmpLoveClusterPawns!;

  private static Stack<Pawn> GetSruTmpStack() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerSruTmpStack ??= new Stack<Pawn>())
      : _vanillaSruTmpStack!;

  private static List<DirectPawnRelation> GetLpruTmpExistingPartners() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerLpruTmpExistingPartners ??= new List<DirectPawnRelation>())
      : _vanillaLpruTmpExistingPartners!;

  private static int PatchAllScratchMethods(
    Harmony harmony,
    Type target,
    string name) {
    if (ScratchFieldMap.Count == 0) {
      return 0;
    }
    var transpiler = new HarmonyMethod(
      typeof(ParallelHazardGuards), nameof(TranspileStaticScratchFields));
    int count = 0;
    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(target)) {
      if (m.Name != name || m.IsAbstract || m.IsGenericMethodDefinition) {
        continue;
      }
      harmony.Patch(m, transpiler: transpiler);
      count++;
    }
    return count;
  }

  // ---- Foreign mods: VEF / MVCF auto-attack & target-finder state ----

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

  // ---- AttackTargetFinder scratch lists + AttackTargetsCache locking ----

  private static int PatchAttackTargetSafety(Harmony harmony) {
    int count = 0;
    Type atf = typeof(AttackTargetFinder);
    var map = ScratchFieldMap;
    TryBindScratch<List<IAttackTarget>>(
      atf, "tmpTargets",
      ref _atfTmpTargetsField, ref _vanillaAtfTmpTargets,
      nameof(GetAtfTmpTargets), map);
    TryBindScratch<List<Pair<IAttackTarget, float>>>(
      atf, "availableShootingTargets",
      ref _atfAvailShootingField, ref _vanillaAtfAvailShooting,
      nameof(GetAtfAvailShooting), map);
    TryBindScratch<List<float>>(
      atf, "tmpTargetScores",
      ref _atfTmpScoresField, ref _vanillaAtfTmpScores,
      nameof(GetAtfTmpScores), map);
    TryBindScratch<List<bool>>(
      atf, "tmpCanShootAtTarget",
      ref _atfTmpCanShootField, ref _vanillaAtfTmpCanShoot,
      nameof(GetAtfTmpCanShoot), map);
    TryBindScratch<List<IntVec3>>(
      atf, "tempDestList",
      ref _atfTempDestField, ref _vanillaAtfTempDest,
      nameof(GetAtfTempDest), map);
    TryBindScratch<List<IntVec3>>(
      atf, "tempSourceList",
      ref _atfTempSourceField, ref _vanillaAtfTempSource,
      nameof(GetAtfTempSource), map);

    count += PatchScratchMethods(
      harmony,
      map,
      (atf, nameof(AttackTargetFinder.BestAttackTarget), null),
      (atf, "GetAvailableShootingTargetsByScore", null),
      (atf, nameof(AttackTargetFinder.CanSee), null));

    Type atc = typeof(AttackTargetsCache);
    Type patch = typeof(ParallelHazardGuards);
    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      atc,
      nameof(AttackTargetsCache.GetPotentialTargetsFor),
      new[] { typeof(IAttackTargetSearcher) },
      patch,
      prefix: nameof(EnterMapMutationLock),
      postfix: nameof(SnapshotAttackTargetListPostfix),
      finalizer: nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, atc, "RegisterTarget", new[] { typeof(IAttackTarget) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, atc, "DeregisterTarget", new[] { typeof(IAttackTarget) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, atc, nameof(AttackTargetsCache.UpdateTarget),
      new[] { typeof(IAttackTarget) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, atc, nameof(AttackTargetsCache.Notify_FactionHostilityChanged),
      new[] { typeof(Faction), typeof(Faction) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, atc, "Notify_FactionAdded", new[] { typeof(Faction) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));
    count += PatchGuardByName(
      harmony, atc, "Notify_FactionRemoved", new[] { typeof(Faction) },
      nameof(EnterMapMutationLock), nameof(ExitMapMutationLock));

    return count;
  }

  private static void SnapshotAttackTargetListPostfix(
    ref List<IAttackTarget>? __result) {
    if (!ParallelTickContext.IsWorkerThread || __result == null) {
      return;
    }
    __result = new List<IAttackTarget>(__result);
  }

  private static List<IAttackTarget> GetAtfTmpTargets() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerAtfTmpTargets ??= new List<IAttackTarget>())
      : _vanillaAtfTmpTargets!;

  private static List<Pair<IAttackTarget, float>> GetAtfAvailShooting() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerAtfAvailShooting ??= new List<Pair<IAttackTarget, float>>())
      : _vanillaAtfAvailShooting!;

  private static List<float> GetAtfTmpScores() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerAtfTmpScores ??= new List<float>())
      : _vanillaAtfTmpScores!;

  private static List<bool> GetAtfTmpCanShoot() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerAtfTmpCanShoot ??= new List<bool>())
      : _vanillaAtfTmpCanShoot!;

  private static List<IntVec3> GetAtfTempDest() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerAtfTempDest ??= new List<IntVec3>())
      : _vanillaAtfTempDest!;

  private static List<IntVec3> GetAtfTempSource() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerAtfTempSource ??= new List<IntVec3>())
      : _vanillaAtfTempSource!;

  // ---- Verb / ShootLeanUtility / GenSight / Pawn_MeleeVerbs scratch ----

  private static int PatchVerbAndSightScratchBuffers(Harmony harmony) {
    int count = 0;

    Type verb = typeof(Verb);
    var verbMap = ScratchFieldMap;
    TryBindScratch<List<IntVec3>>(
      verb, "tempLeanShootSources",
      ref _verbTempLeanSourcesField, ref _vanillaVerbTempLeanSources,
      nameof(GetVerbTempLeanSources), verbMap);
    TryBindScratch<List<IntVec3>>(
      verb, "tempDestList",
      ref _verbTempDestField, ref _vanillaVerbTempDest,
      nameof(GetVerbTempDest), verbMap);
    count += PatchScratchMethods(
      harmony,
      verbMap,
      (verb, nameof(Verb.TryFindShootLineFromTo), null),
      (verb, "CanHitFromCellIgnoringRange", null));

    Type slu = typeof(ShootLeanUtility);
    var sluMap = ScratchFieldMap;
    TryBindScratch<List<IntVec3>>(
      slu, "tempSourceList",
      ref _sluTempSourceField, ref _vanillaSluTempSource,
      nameof(GetSluTempSource), sluMap);
    TryBindScratch<List<IntVec3>>(
      slu, "tempDestList",
      ref _sluTempDestField, ref _vanillaSluTempDest,
      nameof(GetSluTempDest), sluMap);
    count += PatchScratchMethods(
      harmony,
      sluMap,
      (slu, nameof(ShootLeanUtility.CellCanSeeCell), null));

    Type gs = typeof(GenSight);
    var gsMap = ScratchFieldMap;
    TryBindScratch<List<IntVec3>>(
      gs, "tmpCells",
      ref _genSightTmpCellsField, ref _vanillaGenSightTmpCells,
      nameof(GetGenSightTmpCells), gsMap);
    count += PatchScratchMethods(
      harmony,
      gsMap,
      (gs, nameof(GenSight.BresenhamCellsBetween),
        new[] { typeof(int), typeof(int), typeof(int), typeof(int) }));

    Type mv = typeof(Pawn_MeleeVerbs);
    var mvMap = ScratchFieldMap;
    TryBindScratch<List<VerbEntry>>(
      mv, "meleeVerbs",
      ref _mvMeleeVerbsField, ref _vanillaMvMeleeVerbs,
      nameof(GetMvMeleeVerbs), mvMap);
    TryBindScratch<List<Verb>>(
      mv, "verbsToAdd",
      ref _mvVerbsToAddField, ref _vanillaMvVerbsToAdd,
      nameof(GetMvVerbsToAdd), mvMap);
    TryBindScratch<List<VerbSelectionCategory>>(
      mv, "verbCategories",
      ref _mvVerbCategoriesField, ref _vanillaMvVerbCategories,
      nameof(GetMvVerbCategories), mvMap);
    TryBindScratch<List<float>>(
      mv, "initialWeights",
      ref _mvInitialWeightsField, ref _vanillaMvInitialWeights,
      nameof(GetMvInitialWeights), mvMap);
    count += PatchScratchMethods(
      harmony,
      mvMap,
      (mv, "GetUpdatedAvailableVerbsList", new[] { typeof(bool) }));

    return count;
  }

  private static List<IntVec3> GetVerbTempLeanSources() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerVerbTempLeanSources ??= new List<IntVec3>())
      : _vanillaVerbTempLeanSources!;

  private static List<IntVec3> GetVerbTempDest() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerVerbTempDest ??= new List<IntVec3>())
      : _vanillaVerbTempDest!;

  private static List<IntVec3> GetSluTempSource() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerSluTempSource ??= new List<IntVec3>())
      : _vanillaSluTempSource!;

  private static List<IntVec3> GetSluTempDest() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerSluTempDest ??= new List<IntVec3>())
      : _vanillaSluTempDest!;

  private static List<IntVec3> GetGenSightTmpCells() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGenSightTmpCells ??= new List<IntVec3>())
      : _vanillaGenSightTmpCells!;

  private static List<VerbEntry> GetMvMeleeVerbs() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerMvMeleeVerbs ??= new List<VerbEntry>())
      : _vanillaMvMeleeVerbs!;

  private static List<Verb> GetMvVerbsToAdd() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerMvVerbsToAdd ??= new List<Verb>())
      : _vanillaMvVerbsToAdd!;

  private static List<VerbSelectionCategory> GetMvVerbCategories() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerMvVerbCategories ??= new List<VerbSelectionCategory>())
      : _vanillaMvVerbCategories!;

  private static List<float> GetMvInitialWeights() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerMvInitialWeights ??= new List<float>())
      : _vanillaMvInitialWeights!;

  // ---- CellFinder.TryFindBestPawnStandCell & Dijkstra<IntVec3>.Run ----

  private static int PatchCellFinderAndDijkstraSafety(Harmony harmony) {
    int count = 0;
    count += PatchGuardByName(
      harmony,
      typeof(CellFinder),
      nameof(CellFinder.TryFindBestPawnStandCell),
      new[] { typeof(Pawn), typeof(IntVec3).MakeByRefType(), typeof(bool) },
      nameof(EnterMapMutationLock),
      nameof(ExitMapMutationLock));

    Type dijkstra = typeof(Dijkstra<IntVec3>);
    count += PatchAllOverloads(
      harmony,
      dijkstra,
      "Run",
      nameof(EnterMapMutationLock),
      nameof(ExitMapMutationLock));

    return count;
  }

  // ---- Building_Bed & TendUtility static scratch lists ----

  private static int PatchBedAndTendScratchBuffers(Harmony harmony) {
    var map = ScratchFieldMap;
    Type bed = typeof(Building_Bed);
    TryBindScratch<List<IntVec3>>(
      bed, "tmpOrderedInteractionCells",
      ref _bedTmpInteractionCellsField, ref _vanillaBedTmpInteractionCells,
      nameof(GetBedTmpInteractionCells), map);

    Type tend = typeof(TendUtility);
    TryBindScratch<List<Hediff>>(
      tend, "tmpHediffs",
      ref _tendTmpHediffsField, ref _vanillaTendTmpHediffs,
      nameof(GetTendTmpHediffs), map);
    TryBindScratch<List<Hediff>>(
      tend, "tmpHediffsToTend",
      ref _tendTmpHediffsToTendField, ref _vanillaTendTmpHediffsToTend,
      nameof(GetTendTmpHediffsToTend), map);
    TryBindScratch<List<Pair<Hediff, float>>>(
      tend, "tmpHediffsWithTendPriority",
      ref _tendTmpHediffsWithPriorityField,
      ref _vanillaTendTmpHediffsWithPriority,
      nameof(GetTendTmpHediffsWithPriority), map);

    int count = 0;
    count += PatchAllScratchMethods(
      harmony, bed, "FindPreferredInteractionCell");
    count += PatchAllScratchMethods(
      harmony, tend, nameof(TendUtility.SortByTendPriority));
    count += PatchAllScratchMethods(
      harmony, tend,
      nameof(TendUtility.GetOptimalHediffsToTendWithSingleTreatment));
    count += PatchAllScratchMethods(
      harmony, tend, nameof(TendUtility.DoTend));
    return count;
  }

  private static List<IntVec3> GetBedTmpInteractionCells() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerBedTmpInteractionCells ??= new List<IntVec3>())
      : _vanillaBedTmpInteractionCells!;

  private static List<Hediff> GetTendTmpHediffs() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerTendTmpHediffs ??= new List<Hediff>())
      : _vanillaTendTmpHediffs!;

  private static List<Hediff> GetTendTmpHediffsToTend() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerTendTmpHediffsToTend ??= new List<Hediff>())
      : _vanillaTendTmpHediffsToTend!;

  private static List<Pair<Hediff, float>> GetTendTmpHediffsWithPriority() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerTendTmpHediffsWithPriority ??=
        new List<Pair<Hediff, float>>())
      : _vanillaTendTmpHediffsWithPriority!;

  // ---- Precept.tmpSituationalThoughts (shared across Ideo members) ----

  private static int PatchPreceptTmpThoughtsSafety(Harmony harmony) {
    FieldInfo? field = AccessTools.Field(
      typeof(Precept), "tmpSituationalThoughts");
    if (field == null) {
      return 0;
    }
    _preceptTmpThoughtsField = field;
    _preceptTmpThoughtsRef =
      AccessTools.FieldRefAccess<Precept, List<Thought_Situational>>(
        "tmpSituationalThoughts");

    var transpiler = new HarmonyMethod(
      typeof(ParallelHazardGuards), nameof(TranspilePreceptTmpThoughts));
    Type[] types = {
      typeof(Precept),
      typeof(Precept_Building),
      typeof(Precept_Role)
    };
    int count = 0;
    for (int i = 0; i < types.Length; i++) {
      foreach (MethodInfo m in AccessTools.GetDeclaredMethods(types[i])) {
        if (m.Name != nameof(Precept.SituationThoughtsToAdd) ||
            m.IsAbstract || m.IsGenericMethodDefinition) {
          continue;
        }
        harmony.Patch(m, transpiler: transpiler);
        count++;
      }
    }
    return count;
  }

  private static IEnumerable<CodeInstruction> TranspilePreceptTmpThoughts(
    IEnumerable<CodeInstruction> instructions) {
    FieldInfo field = _preceptTmpThoughtsField!;
    MethodInfo getter = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(GetPreceptTmpThoughts));
    foreach (CodeInstruction instr in instructions) {
      if (instr.opcode == OpCodes.Ldfld && Equals(instr.operand, field)) {
        yield return new CodeInstruction(OpCodes.Call, getter) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
  }

  private static List<Thought_Situational> GetPreceptTmpThoughts(
    Precept instance) {
    if (!ParallelTickContext.IsWorkerThread) {
      return _preceptTmpThoughtsRef!(instance);
    }
    return _workerPreceptTmpThoughts ??= new List<Thought_Situational>();
  }

  // ---- Foreign mod: AutoTurrets.LoopGuard non-thread-safe Dictionary ----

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
    MethodInfo? prefixTarget = AccessTools.Method(
      loopGuard, "Prefix", new[] { typeof(MethodBase) });
    if (prefixTarget != null) {
      harmony.Patch(
        prefixTarget,
        prefix: new HarmonyMethod(patch, nameof(PrefixAutoTurretsLoopGuard)));
      count++;
    }
    MethodInfo? finalizerTarget = AccessTools.Method(
      loopGuard,
      "Finalizer",
      new[] { typeof(MethodBase), typeof(Exception) });
    if (finalizerTarget != null) {
      harmony.Patch(
        finalizerTarget,
        prefix: new HarmonyMethod(
          patch, nameof(PrefixAutoTurretsLoopGuardFinalizer)));
      count++;
    }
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

  // ---- Foreign mod: MVCF.Utilities.ManagedVerbUtility.ManagedVerb ----

  private static int PatchMvcfManagedVerbSafety(Harmony harmony) {
    Type? util = AccessTools.TypeByName("MVCF.Utilities.ManagedVerbUtility");
    if (util == null) {
      return 0;
    }
    MethodInfo? target = AccessTools.Method(
      util, "ManagedVerb", new[] { typeof(Verb) });
    if (target == null) {
      return 0;
    }
    Type patch = typeof(ParallelHazardGuards);
    harmony.Patch(
      target,
      prefix: new HarmonyMethod(patch, nameof(EnterMvcfManagedVerbLock)),
      finalizer: new HarmonyMethod(patch, nameof(ExitMvcfManagedVerbLock)));
    return 1;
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

  // ---- Foreign mod: FullyAutomaticOmniCrafter.PhantomWallSightHelper ----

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

  // ---- Shared static scratch-field transpilation helpers ----

  private static void TryBindScratch<T>(
    Type ownerType,
    string fieldName,
    ref FieldInfo? fieldSlot,
    ref T? vanillaSlot,
    string getterName,
    Dictionary<FieldInfo, MethodInfo> map)
    where T : class {
    FieldInfo? field = AccessTools.Field(ownerType, fieldName);
    if (field == null) {
      return;
    }
    if (field.GetValue(null) is not T vanilla) {
      return;
    }
    fieldSlot = field;
    vanillaSlot = vanilla;
    MethodInfo getter = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), getterName);
    map[field] = getter;
  }

  private static int PatchScratchMethods(
    Harmony harmony,
    Dictionary<FieldInfo, MethodInfo> map,
    params (Type Target, string Name, Type[]? Args)[] targets) {
    if (map.Count == 0) {
      return 0;
    }
    var transpiler = new HarmonyMethod(
      typeof(ParallelHazardGuards), nameof(TranspileStaticScratchFields));
    int count = 0;
    for (int i = 0; i < targets.Length; i++) {
      var (target, name, args) = targets[i];
      MethodInfo? method = args == null
        ? AccessTools.Method(target, name)
        : AccessTools.Method(target, name, args);
      if (method == null) {
        continue;
      }
      harmony.Patch(method, transpiler: transpiler);
      count++;
    }
    return count;
  }

  private static IEnumerable<CodeInstruction> TranspileStaticScratchFields(
    IEnumerable<CodeInstruction> instructions) {
    Dictionary<FieldInfo, MethodInfo> map = ScratchFieldMap;
    foreach (CodeInstruction instr in instructions) {
      if (instr.opcode == OpCodes.Ldsfld &&
          instr.operand is FieldInfo field &&
          map.TryGetValue(field, out MethodInfo? getter)) {
        yield return new CodeInstruction(OpCodes.Call, getter) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
  }
}
