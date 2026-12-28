using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using PerformanceEnhancer.Core.Pools;
using RimWorld;
using Verse;
using Verse.AI;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Replaces shared static and instance scratch collections with
/// zero-contention <see cref="ThreadStaticAttribute"/> buffers on worker
/// threads via IL transpilers backed by an immutable
/// <see cref="FrozenDictionary{TKey,TVal}"/>.
/// </summary>
internal static partial class ParallelHazardGuards {
  // Immutable-after-ApplyAll maps of scratch FieldInfo -> TLS getter
  // MethodInfo so Harmony re-patching at runtime is always lock-free and safe.
  private static FrozenDictionary<FieldInfo, MethodInfo> _scratchFieldMap =
    FrozenDictionary<FieldInfo, MethodInfo>.Empty;
  private static FrozenDictionary<FieldInfo, MethodInfo>
    _instanceScratchFieldMap =
      FrozenDictionary<FieldInfo, MethodInfo>.Empty;

  // Captured vanilla static scratch-field instances (initialized once).
  private static List<Hediff>? _vanillaTmpHediffs;
  private static HashSet<Hediff>? _vanillaTmpRemovedHediffs;
  private static List<BodyPartRecord>? _vanillaHsTmpInjuredParts;
  private static List<BodyPartRecord>? _vanillaHsTmpNaturallyHealing;
  private static List<Thought>? _vanillaThTmpThoughts;
  private static List<Thought>? _vanillaThTmpTotalMood;
  private static List<ISocialThought>? _vanillaThTmpSocial;
  private static List<ISocialThought>? _vanillaThTmpTotalOpinion;
  private static List<ISocialThought>? _vanillaPrtTmpSocial;
  private static List<IAttackTarget>? _vanillaAtfTmpTargets;
  private static List<Pair<IAttackTarget, float>>? _vanillaAtfAvailShooting;
  private static List<float>? _vanillaAtfTmpScores;
  private static List<bool>? _vanillaAtfTmpCanShoot;
  private static List<IntVec3>? _vanillaAtfTempDest;
  private static List<IntVec3>? _vanillaAtfTempSource;
  private static List<IntVec3>? _vanillaVerbTempLeanSources;
  private static List<IntVec3>? _vanillaVerbTempDest;
  private static List<IntVec3>? _vanillaSluTempSource;
  private static List<IntVec3>? _vanillaSluTempDest;
  private static List<IntVec3>? _vanillaGenSightTmpCells;
  private static List<VerbEntry>? _vanillaMvMeleeVerbs;
  private static List<Verb>? _vanillaMvVerbsToAdd;
  private static List<VerbSelectionCategory>? _vanillaMvVerbCategories;
  private static List<float>? _vanillaMvInitialWeights;
  private static List<Pawn>? _vanillaSruTmpSpouses;
  private static List<DirectPawnRelation>? _vanillaSruTmpLoveRelations;
  private static List<Pawn>? _vanillaSruTmpLoveClusterPawns;
  private static Stack<Pawn>? _vanillaSruTmpStack;
  private static List<DirectPawnRelation>? _vanillaLpruTmpExistingPartners;
  private static List<IntVec3>? _vanillaBedTmpInteractionCells;
  private static List<Hediff>? _vanillaTendTmpHediffs;
  private static List<Hediff>? _vanillaTendTmpHediffsToTend;
  private static List<Pair<Hediff, float>>? _vanillaTendTmpHediffsWithPriority;
  private static List<EntityCodexEntryDef>? _vanillaAnomalyTmpCodexEntries;
  private static List<WorkTypeDef>? _vanillaWorkSettingsWtsByPrio;
  private static List<Thing>? _vanillaLtTmpMatchingFilter;
  private static List<IntVec3>? _vanillaBeautyRelevantCells;
  private static HashSet<Room>? _vanillaBeautyVisibleRooms;
  private static HashSet<Thing>? _vanillaBeautyCountedThings;
  private static List<IndividualThoughtToAdd>? _vanillaDeathTmpIndividual;
  private static List<ThoughtToAddToAll>? _vanillaDeathTmpAllColonists;
  private static List<Apparel>? _vanillaApparelTmpApparelList;
  private static List<Apparel>? _vanillaApparelTmpApparel;
  private static List<Thing>? _vanillaInvTmpThingList;
  private static List<ThingDefCount>? _vanillaInvTmpItemsToKeep;
  private static List<ThinkNode>? _vanillaPrioritySorterWorking;
  private static List<ThinkNode>? _vanillaThinkNodeRandomTemp;
  private static List<KeyValuePair<DamageDef, int>>?
    _vanillaStunTmpAdaptationTicksLeft;
  private static List<string>? _vanillaGrseArgsLabels;
  private static List<object>? _vanillaGrseArgsObjects;
  private static StringBuilder? _vanillaGrsTmpResultBuffer;
  private static StringBuilder? _vanillaGrsTmpSymbolBuffer;
  private static StringBuilder? _vanillaGrsTmpSymbolObjectLabel;
  private static StringBuilder? _vanillaGrsTmpSymbolSubSymbol;
  private static StringBuilder? _vanillaGrsTmpSymbolFunction;
  private static StringBuilder? _vanillaGrsTmpSymbolArgs;
  private static StringBuilder? _vanillaGrsTmpSymbolFunctionArgs;
  private static List<string>? _vanillaGrsTmpArgsLabels;
  private static List<object>? _vanillaGrsTmpArgsObjects;
  private static StringBuilder? _vanillaGrsTmpArg;
  private static List<string>? _vanillaGrsNumCaseArgs;
  private static List<string>? _vanillaGrsReplaceArgs;
  private static List<string>? _vanillaGrsFunctionArgs;
  private static List<string>? _vanillaGenConstructTmpIdeoNames;
  private static List<Thing>? _vanillaGenPlaceThingList;
  private static Dictionary<IntVec3, float>? _vanillaCellFinderTmpDistances;
  private static Dictionary<IntVec3, IntVec3>? _vanillaCellFinderTmpParents;
  private static Dictionary<IntVec3, float>? _vanillaDijkstraDistances;
  private static FastPriorityQueue<KeyValuePair<IntVec3, float>>?
    _vanillaDijkstraQueue;
  private static IComparer<KeyValuePair<IntVec3, float>>?
    _dijkstraQueueComparer;
  private static List<IntVec3>? _vanillaDijkstraSingleNodeList;
  private static List<KeyValuePair<IntVec3, float>>?
    _vanillaDijkstraTmpResult;
  private static List<IntVec3>? _vanillaProjectileCheckedCells;
  private static List<Thing>? _vanillaVerbUtilCellThingsFiltered;
  private static HashSet<Room>? _vanillaGenTempBeqRooms;
  private static List<Room>? _vanillaGenTempNeighRooms;
  private static bool _genPlaceThingListIsolated;
  private static bool _cellFinderStandCellScratchIsolated;
  private static bool _dijkstraIntVec3ScratchIsolated;
  private static FieldInfo? _grsFormatterWorkingField;
  private static AccessTools.FieldRef<bool>? _grsFormatterWorkingRef;
  private static FieldInfo? _grsSymbolParserWorkingField;
  private static AccessTools.FieldRef<bool>? _grsSymbolParserWorkingRef;
  private static FieldInfo? _growerWantedPlantDefField;
  private static AccessTools.FieldRef<ThingDef?>? _growerWantedPlantDefRef;

  private static AccessTools.FieldRef<Precept, List<Thought_Situational>>?
    _preceptTmpThoughtsRef;

  private static AccessTools.FieldRef<ReservationManager, List<Pawn>>?
    _resTmpReserversRef;
  private static bool _reservationTmpReserversIsolated;

  // Per-worker thread-local scratch buffers (zero contention).
  [ThreadStatic]
  private static List<Hediff>? _workerTmpHediffs;
  [ThreadStatic]
  private static HashSet<Hediff>? _workerTmpRemovedHediffs;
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
  private static List<ISocialThought>? _workerPrtTmpSocial;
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
  private static List<EntityCodexEntryDef>? _workerAnomalyTmpCodexEntries;
  [ThreadStatic]
  private static List<WorkTypeDef>? _workerWorkSettingsWtsByPrio;
  [ThreadStatic]
  private static List<Thing>? _workerLtTmpMatchingFilter;
  [ThreadStatic]
  private static List<Pawn>? _workerResTmpReservers;
  [ThreadStatic]
  private static List<IntVec3>? _workerBeautyRelevantCells;
  [ThreadStatic]
  private static HashSet<Room>? _workerBeautyVisibleRooms;
  [ThreadStatic]
  private static HashSet<Thing>? _workerBeautyCountedThings;
  [ThreadStatic]
  private static List<IndividualThoughtToAdd>? _workerDeathTmpIndividual;
  [ThreadStatic]
  private static List<ThoughtToAddToAll>? _workerDeathTmpAllColonists;
  [ThreadStatic]
  private static List<Apparel>? _workerApparelTmpApparelList;
  [ThreadStatic]
  private static List<Apparel>? _workerApparelTmpApparel;
  [ThreadStatic]
  private static List<Thing>? _workerInvTmpThingList;
  [ThreadStatic]
  private static List<ThingDefCount>? _workerInvTmpItemsToKeep;
  [ThreadStatic]
  private static List<ThinkNode>? _workerPrioritySorterWorking;
  [ThreadStatic]
  private static List<ThinkNode>? _workerThinkNodeRandomTemp;
  [ThreadStatic]
  private static List<KeyValuePair<DamageDef, int>>?
    _workerStunTmpAdaptationTicksLeft;
  [ThreadStatic]
  private static List<string>? _workerGrseArgsLabels;
  [ThreadStatic]
  private static List<object>? _workerGrseArgsObjects;
  [ThreadStatic]
  private static StringBuilder? _workerGrsTmpResultBuffer;
  [ThreadStatic]
  private static StringBuilder? _workerGrsTmpSymbolBuffer;
  [ThreadStatic]
  private static StringBuilder? _workerGrsTmpSymbolObjectLabel;
  [ThreadStatic]
  private static StringBuilder? _workerGrsTmpSymbolSubSymbol;
  [ThreadStatic]
  private static StringBuilder? _workerGrsTmpSymbolFunction;
  [ThreadStatic]
  private static StringBuilder? _workerGrsTmpSymbolArgs;
  [ThreadStatic]
  private static StringBuilder? _workerGrsTmpSymbolFunctionArgs;
  [ThreadStatic]
  private static List<string>? _workerGrsTmpArgsLabels;
  [ThreadStatic]
  private static List<object>? _workerGrsTmpArgsObjects;
  [ThreadStatic]
  private static StringBuilder? _workerGrsTmpArg;
  [ThreadStatic]
  private static List<string>? _workerGrsNumCaseArgs;
  [ThreadStatic]
  private static List<string>? _workerGrsReplaceArgs;
  [ThreadStatic]
  private static List<string>? _workerGrsFunctionArgs;
  [ThreadStatic]
  private static List<string>? _workerGenConstructTmpIdeoNames;
  [ThreadStatic]
  private static List<Thing>? _workerGenPlaceThingList;
  [ThreadStatic]
  private static Dictionary<IntVec3, float>? _workerCellFinderTmpDistances;
  [ThreadStatic]
  private static Dictionary<IntVec3, IntVec3>? _workerCellFinderTmpParents;
  [ThreadStatic]
  private static Dictionary<IntVec3, float>? _workerDijkstraDistances;
  [ThreadStatic]
  private static FastPriorityQueue<KeyValuePair<IntVec3, float>>?
    _workerDijkstraQueue;
  [ThreadStatic]
  private static List<IntVec3>? _workerDijkstraSingleNodeList;
  [ThreadStatic]
  private static List<KeyValuePair<IntVec3, float>>?
    _workerDijkstraTmpResult;
  [ThreadStatic]
  private static List<IntVec3>? _workerProjectileCheckedCells;
  [ThreadStatic]
  private static List<Thing>? _workerVerbUtilCellThingsFiltered;
  [ThreadStatic]
  private static HashSet<Room>? _workerGenTempBeqRooms;
  [ThreadStatic]
  private static List<Room>? _workerGenTempNeighRooms;
  [ThreadStatic]
  private static bool _workerGrsFormatterWorking;
  [ThreadStatic]
  private static bool _workerGrsSymbolParserWorking;
  [ThreadStatic]
  private static ThingDef? _workerWantedPlantDef;

  private static int PatchAllScratchBuffers(Harmony harmony) {
    // Bind every static scratch field up front, then publish a single
    // immutable FrozenDictionary before applying any transpiler.
    var builder = new Dictionary<FieldInfo, MethodInfo>(64);

    Type healthTracker = typeof(Pawn_HealthTracker);
    BindRequiredScratch<List<Hediff>>(
      healthTracker, "tmpHediffs", ref _vanillaTmpHediffs,
      nameof(GetTmpHediffs), builder);
    BindRequiredScratch<HashSet<Hediff>>(
      healthTracker, "tmpRemovedHediffs", ref _vanillaTmpRemovedHediffs,
      nameof(GetTmpRemovedHediffs), builder);

    Type hs = typeof(HediffSet);
    TryBindScratch<List<BodyPartRecord>>(
      hs, "tmpInjuredParts", ref _vanillaHsTmpInjuredParts,
      nameof(GetHsTmpInjuredParts), builder);
    TryBindScratch<List<BodyPartRecord>>(
      hs, "tmpNaturallyHealingInjuredParts",
      ref _vanillaHsTmpNaturallyHealing,
      nameof(GetHsTmpNaturallyHealing), builder);

    Type th = typeof(ThoughtHandler);
    TryBindScratch<List<Thought>>(
      th, "tmpThoughts", ref _vanillaThTmpThoughts,
      nameof(GetThTmpThoughts), builder);
    TryBindScratch<List<Thought>>(
      th, "tmpTotalMoodOffsetThoughts", ref _vanillaThTmpTotalMood,
      nameof(GetThTmpTotalMood), builder);
    TryBindScratch<List<ISocialThought>>(
      th, "tmpSocialThoughts", ref _vanillaThTmpSocial,
      nameof(GetThTmpSocial), builder);
    TryBindScratch<List<ISocialThought>>(
      th, "tmpTotalOpinionOffsetThoughts", ref _vanillaThTmpTotalOpinion,
      nameof(GetThTmpTotalOpinion), builder);

    Type prt = typeof(Pawn_RelationsTracker);
    TryBindScratch<List<ISocialThought>>(
      prt, "tmpSocialThoughts", ref _vanillaPrtTmpSocial,
      nameof(GetPrtTmpSocial), builder);

    Type sru = typeof(SpouseRelationUtility);
    TryBindScratch<List<Pawn>>(
      sru, "tmpSpouses", ref _vanillaSruTmpSpouses,
      nameof(GetSruTmpSpouses), builder);
    TryBindScratch<List<DirectPawnRelation>>(
      sru, "tmpLoveRelations", ref _vanillaSruTmpLoveRelations,
      nameof(GetSruTmpLoveRelations), builder);
    TryBindScratch<List<Pawn>>(
      sru, "tmpLoveClusterPawns", ref _vanillaSruTmpLoveClusterPawns,
      nameof(GetSruTmpLoveClusterPawns), builder);
    TryBindScratch<Stack<Pawn>>(
      sru, "tmpStack", ref _vanillaSruTmpStack,
      nameof(GetSruTmpStack), builder);

    Type lpru = typeof(LovePartnerRelationUtility);
    TryBindScratch<List<DirectPawnRelation>>(
      lpru, "tmpExistingLovePartners", ref _vanillaLpruTmpExistingPartners,
      nameof(GetLpruTmpExistingPartners), builder);

    Type atf = typeof(AttackTargetFinder);
    TryBindScratch<List<IAttackTarget>>(
      atf, "tmpTargets", ref _vanillaAtfTmpTargets,
      nameof(GetAtfTmpTargets), builder);
    TryBindScratch<List<Pair<IAttackTarget, float>>>(
      atf, "availableShootingTargets", ref _vanillaAtfAvailShooting,
      nameof(GetAtfAvailShooting), builder);
    TryBindScratch<List<float>>(
      atf, "tmpTargetScores", ref _vanillaAtfTmpScores,
      nameof(GetAtfTmpScores), builder);
    TryBindScratch<List<bool>>(
      atf, "tmpCanShootAtTarget", ref _vanillaAtfTmpCanShoot,
      nameof(GetAtfTmpCanShoot), builder);
    TryBindScratch<List<IntVec3>>(
      atf, "tempDestList", ref _vanillaAtfTempDest,
      nameof(GetAtfTempDest), builder);
    TryBindScratch<List<IntVec3>>(
      atf, "tempSourceList", ref _vanillaAtfTempSource,
      nameof(GetAtfTempSource), builder);

    Type verb = typeof(Verb);
    TryBindScratch<List<IntVec3>>(
      verb, "tempLeanShootSources", ref _vanillaVerbTempLeanSources,
      nameof(GetVerbTempLeanSources), builder);
    TryBindScratch<List<IntVec3>>(
      verb, "tempDestList", ref _vanillaVerbTempDest,
      nameof(GetVerbTempDest), builder);

    Type slu = typeof(ShootLeanUtility);
    TryBindScratch<List<IntVec3>>(
      slu, "tempSourceList", ref _vanillaSluTempSource,
      nameof(GetSluTempSource), builder);
    TryBindScratch<List<IntVec3>>(
      slu, "tempDestList", ref _vanillaSluTempDest,
      nameof(GetSluTempDest), builder);

    Type gs = typeof(GenSight);
    TryBindScratch<List<IntVec3>>(
      gs, "tmpCells", ref _vanillaGenSightTmpCells,
      nameof(GetGenSightTmpCells), builder);

    Type mv = typeof(Pawn_MeleeVerbs);
    TryBindScratch<List<VerbEntry>>(
      mv, "meleeVerbs", ref _vanillaMvMeleeVerbs,
      nameof(GetMvMeleeVerbs), builder);
    TryBindScratch<List<Verb>>(
      mv, "verbsToAdd", ref _vanillaMvVerbsToAdd,
      nameof(GetMvVerbsToAdd), builder);
    TryBindScratch<List<VerbSelectionCategory>>(
      mv, "verbCategories", ref _vanillaMvVerbCategories,
      nameof(GetMvVerbCategories), builder);
    TryBindScratch<List<float>>(
      mv, "initialWeights", ref _vanillaMvInitialWeights,
      nameof(GetMvInitialWeights), builder);

    Type bed = typeof(Building_Bed);
    TryBindScratch<List<IntVec3>>(
      bed, "tmpOrderedInteractionCells", ref _vanillaBedTmpInteractionCells,
      nameof(GetBedTmpInteractionCells), builder);

    Type tend = typeof(TendUtility);
    TryBindScratch<List<Hediff>>(
      tend, "tmpHediffs", ref _vanillaTendTmpHediffs,
      nameof(GetTendTmpHediffs), builder);
    TryBindScratch<List<Hediff>>(
      tend, "tmpHediffsToTend", ref _vanillaTendTmpHediffsToTend,
      nameof(GetTendTmpHediffsToTend), builder);
    TryBindScratch<List<Pair<Hediff, float>>>(
      tend, "tmpHediffsWithTendPriority",
      ref _vanillaTendTmpHediffsWithPriority,
      nameof(GetTendTmpHediffsWithPriority), builder);

    Type anomalyUtil = typeof(AnomalyUtility);
    TryBindScratch<List<EntityCodexEntryDef>>(
      anomalyUtil, "tmpCodexEntries",
      ref _vanillaAnomalyTmpCodexEntries,
      nameof(GetAnomalyTmpCodexEntries), builder);

    Type workSettings = typeof(Pawn_WorkSettings);
    TryBindScratch<List<WorkTypeDef>>(
      workSettings, "wtsByPrio",
      ref _vanillaWorkSettingsWtsByPrio,
      nameof(GetWorkSettingsWtsByPrio), builder);

    Type listerThings = typeof(ListerThings);
    TryBindScratch<List<Thing>>(
      listerThings, "tmpThingsMatchingFilter",
      ref _vanillaLtTmpMatchingFilter,
      nameof(GetLtTmpMatchingFilter), builder);

    Type beauty = typeof(BeautyUtility);
    TryBindScratch<List<IntVec3>>(
      beauty, "beautyRelevantCells",
      ref _vanillaBeautyRelevantCells,
      nameof(GetBeautyRelevantCells), builder);
    TryBindScratch<HashSet<Room>>(
      beauty, "visibleRooms",
      ref _vanillaBeautyVisibleRooms,
      nameof(GetBeautyVisibleRooms), builder);
    TryBindScratch<HashSet<Thing>>(
      beauty, "tempCountedThings",
      ref _vanillaBeautyCountedThings,
      nameof(GetBeautyCountedThings), builder);

    Type deathThoughts = typeof(PawnDiedOrDownedThoughtsUtility);
    TryBindScratch<List<IndividualThoughtToAdd>>(
      deathThoughts, "tmpIndividualThoughtsToAdd",
      ref _vanillaDeathTmpIndividual,
      nameof(GetDeathTmpIndividual), builder);
    TryBindScratch<List<ThoughtToAddToAll>>(
      deathThoughts, "tmpAllColonistsThoughts",
      ref _vanillaDeathTmpAllColonists,
      nameof(GetDeathTmpAllColonists), builder);

    Type apparelTracker = typeof(Pawn_ApparelTracker);
    TryBindScratch<List<Apparel>>(
      apparelTracker, "tmpApparelList",
      ref _vanillaApparelTmpApparelList,
      nameof(GetApparelTmpApparelList), builder);
    TryBindScratch<List<Apparel>>(
      apparelTracker, "tmpApparel",
      ref _vanillaApparelTmpApparel,
      nameof(GetApparelTmpApparel), builder);

    Type invTracker = typeof(Pawn_InventoryTracker);
    TryBindScratch<List<Thing>>(
      invTracker, "tmpThingList",
      ref _vanillaInvTmpThingList,
      nameof(GetInvTmpThingList), builder);
    TryBindScratch<List<ThingDefCount>>(
      invTracker, "tmpItemsToKeep",
      ref _vanillaInvTmpItemsToKeep,
      nameof(GetInvTmpItemsToKeep), builder);

    Type prioritySorter = typeof(ThinkNode_PrioritySorter);
    TryBindScratch<List<ThinkNode>>(
      prioritySorter, "workingNodes",
      ref _vanillaPrioritySorterWorking,
      nameof(GetPrioritySorterWorking), builder);

    Type thinkRandom = typeof(ThinkNode_Random);
    TryBindScratch<List<ThinkNode>>(
      thinkRandom, "tempList",
      ref _vanillaThinkNodeRandomTemp,
      nameof(GetThinkNodeRandomTemp), builder);

    Type stunHandler = typeof(StunHandler);
    TryBindScratch<List<KeyValuePair<DamageDef, int>>>(
      stunHandler, "tmpAdaptationTicksLeft",
      ref _vanillaStunTmpAdaptationTicksLeft,
      nameof(GetStunTmpAdaptationTicksLeft), builder);

    Type grse = typeof(GrammarResolverSimpleStringExtensions);
    TryBindScratch<List<string>>(
      grse, "argsLabels", ref _vanillaGrseArgsLabels,
      nameof(GetGrseArgsLabels), builder);
    TryBindScratch<List<object>>(
      grse, "argsObjects", ref _vanillaGrseArgsObjects,
      nameof(GetGrseArgsObjects), builder);

    Type grs = typeof(GrammarResolverSimple);
    TryBindScratch<StringBuilder>(
      grs, "tmpResultBuffer", ref _vanillaGrsTmpResultBuffer,
      nameof(GetGrsTmpResultBuffer), builder);
    TryBindScratch<StringBuilder>(
      grs, "tmpSymbolBuffer", ref _vanillaGrsTmpSymbolBuffer,
      nameof(GetGrsTmpSymbolBuffer), builder);
    TryBindScratch<StringBuilder>(
      grs, "tmpSymbolBuffer_objectLabel",
      ref _vanillaGrsTmpSymbolObjectLabel,
      nameof(GetGrsTmpSymbolObjectLabel), builder);
    TryBindScratch<StringBuilder>(
      grs, "tmpSymbolBuffer_subSymbol", ref _vanillaGrsTmpSymbolSubSymbol,
      nameof(GetGrsTmpSymbolSubSymbol), builder);
    TryBindScratch<StringBuilder>(
      grs, "tmpSymbolBuffer_function", ref _vanillaGrsTmpSymbolFunction,
      nameof(GetGrsTmpSymbolFunction), builder);
    TryBindScratch<StringBuilder>(
      grs, "tmpSymbolBuffer_args", ref _vanillaGrsTmpSymbolArgs,
      nameof(GetGrsTmpSymbolArgs), builder);
    TryBindScratch<StringBuilder>(
      grs, "tmpSymbolBuffer_functionArgs",
      ref _vanillaGrsTmpSymbolFunctionArgs,
      nameof(GetGrsTmpSymbolFunctionArgs), builder);
    TryBindScratch<List<string>>(
      grs, "tmpArgsLabels", ref _vanillaGrsTmpArgsLabels,
      nameof(GetGrsTmpArgsLabels), builder);
    TryBindScratch<List<object>>(
      grs, "tmpArgsObjects", ref _vanillaGrsTmpArgsObjects,
      nameof(GetGrsTmpArgsObjects), builder);
    TryBindScratch<StringBuilder>(
      grs, "tmpArg", ref _vanillaGrsTmpArg,
      nameof(GetGrsTmpArg), builder);
    TryBindScratch<List<string>>(
      grs, "numCaseArgs", ref _vanillaGrsNumCaseArgs,
      nameof(GetGrsNumCaseArgs), builder);
    TryBindScratch<List<string>>(
      grs, "replaceArgs", ref _vanillaGrsReplaceArgs,
      nameof(GetGrsReplaceArgs), builder);
    TryBindScratch<List<string>>(
      grs, "functionArgs", ref _vanillaGrsFunctionArgs,
      nameof(GetGrsFunctionArgs), builder);

    Type genConstruct = typeof(GenConstruct);
    TryBindScratch<List<string>>(
      genConstruct, "tmpIdeoMemberNames",
      ref _vanillaGenConstructTmpIdeoNames,
      nameof(GetGenConstructTmpIdeoNames), builder);

    Type genPlace = typeof(GenPlace);
    TryBindScratch<List<Thing>>(
      genPlace, "thingList",
      ref _vanillaGenPlaceThingList,
      nameof(GetGenPlaceThingList), builder);

    Type cellFinder = typeof(CellFinder);
    TryBindScratch<Dictionary<IntVec3, float>>(
      cellFinder, "tmpDistances",
      ref _vanillaCellFinderTmpDistances,
      nameof(GetCellFinderTmpDistances), builder);
    TryBindScratch<Dictionary<IntVec3, IntVec3>>(
      cellFinder, "tmpParents",
      ref _vanillaCellFinderTmpParents,
      nameof(GetCellFinderTmpParents), builder);

    // IntVec3 is a value type, so Dijkstra<IntVec3> has its own closed
    // static fields and JIT body (no __Canon sharing across other T).
    Type dijkstra = typeof(Dijkstra<IntVec3>);
    TryBindScratch<Dictionary<IntVec3, float>>(
      dijkstra, "distances",
      ref _vanillaDijkstraDistances,
      nameof(GetDijkstraDistances), builder);
    TryBindScratch<FastPriorityQueue<KeyValuePair<IntVec3, float>>>(
      dijkstra, "queue",
      ref _vanillaDijkstraQueue,
      nameof(GetDijkstraQueue), builder);
    if (_vanillaDijkstraQueue != null) {
      FieldInfo? comparerField = AccessTools.Field(
        typeof(FastPriorityQueue<KeyValuePair<IntVec3, float>>), "comparer");
      _dijkstraQueueComparer = comparerField?.GetValue(_vanillaDijkstraQueue)
        as IComparer<KeyValuePair<IntVec3, float>>;
    }
    TryBindScratch<List<IntVec3>>(
      dijkstra, "singleNodeList",
      ref _vanillaDijkstraSingleNodeList,
      nameof(GetDijkstraSingleNodeList), builder);
    TryBindScratch<List<KeyValuePair<IntVec3, float>>>(
      dijkstra, "tmpResult",
      ref _vanillaDijkstraTmpResult,
      nameof(GetDijkstraTmpResult), builder);

    Type projectile = typeof(Projectile);
    TryBindScratch<List<IntVec3>>(
      projectile, "checkedCells",
      ref _vanillaProjectileCheckedCells,
      nameof(GetProjectileCheckedCells), builder);

    Type verbUtil = typeof(VerbUtility);
    TryBindScratch<List<Thing>>(
      verbUtil, "cellThingsFiltered",
      ref _vanillaVerbUtilCellThingsFiltered,
      nameof(GetVerbUtilCellThingsFiltered), builder);

    Type genTemp = typeof(GenTemperature);
    TryBindScratch<HashSet<Room>>(
      genTemp, "beqRooms",
      ref _vanillaGenTempBeqRooms,
      nameof(GetGenTempBeqRooms), builder);
    TryBindScratch<List<Room>>(
      genTemp, "neighRooms",
      ref _vanillaGenTempNeighRooms,
      nameof(GetGenTempNeighRooms), builder);

    Volatile.Write(ref _scratchFieldMap, builder.ToFrozenDictionary());

    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    // HealthTracker methods require at least one replacement to succeed.
    count += HarmonyPatchHelper.PatchRequired(
      harmony, healthTracker, nameof(Pawn_HealthTracker.HealthTick),
      Type.EmptyTypes, patch,
      transpiler: nameof(TranspileRequiredStaticScratchFields));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, healthTracker, nameof(Pawn_HealthTracker.HealthTickInterval),
      new[] { typeof(int) }, patch,
      transpiler: nameof(TranspileRequiredStaticScratchFields));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, healthTracker, nameof(Pawn_HealthTracker.RemoveHediff),
      new[] { typeof(Hediff) }, patch,
      transpiler: nameof(TranspileRequiredStaticScratchFields));

    // Exact-signature scratch-buffer targets
    count += PatchScratchMethods(
      harmony,
      (hs, nameof(HediffSet.GetInjuredParts), Type.EmptyTypes),
      (hs, nameof(HediffSet.GetNaturallyHealingInjuredParts),
        Type.EmptyTypes),
      (th, nameof(ThoughtHandler.MoodOffsetOfGroup),
        new[] { typeof(Thought) }),
      (th, nameof(ThoughtHandler.TotalMoodOffset), Type.EmptyTypes),
      (th, nameof(ThoughtHandler.OpinionOffsetOfGroup),
        new[] { typeof(ISocialThought), typeof(Pawn) }),
      (th, nameof(ThoughtHandler.TotalOpinionOffset),
        new[] { typeof(Pawn) }),
      (prt, nameof(Pawn_RelationsTracker.OpinionExplanation),
        new[] { typeof(Pawn) }),
      (atf, nameof(AttackTargetFinder.BestAttackTarget), null),
      (atf, "GetAvailableShootingTargetsByScore", null),
      (atf, nameof(AttackTargetFinder.CanSee), null),
      (verb, nameof(Verb.TryFindShootLineFromTo), null),
      (verb, "CanHitFromCellIgnoringRange", null),
      (slu, nameof(ShootLeanUtility.CellCanSeeCell), null),
      (gs, nameof(GenSight.BresenhamCellsBetween),
        new[] { typeof(int), typeof(int), typeof(int), typeof(int) }),
      (mv, "GetUpdatedAvailableVerbsList", new[] { typeof(bool) }),
      (workSettings, "CacheWorkGiversInOrder", Type.EmptyTypes),
      (listerThings, nameof(ListerThings.ThingsMatchingFilter),
        new[] { typeof(ThingFilter) }),
      (beauty, nameof(BeautyUtility.AverageBeautyPerceptible),
        new[] { typeof(IntVec3), typeof(Map) }),
      (beauty, nameof(BeautyUtility.FillBeautyRelevantCells),
        new[] { typeof(IntVec3), typeof(Map) }),
      (invTracker, "get_FirstUnloadableThing", Type.EmptyTypes),
      (stunHandler, nameof(StunHandler.StunHandlerTick), Type.EmptyTypes));

    // Overload-wide scratch-buffer targets
    count += PatchAllScratchOverloads(
      harmony, sru, nameof(SpouseRelationUtility.GetSpouses));
    count += PatchAllScratchOverloads(
      harmony, sru, nameof(SpouseRelationUtility.GetLoveRelations));
    count += PatchAllScratchOverloads(
      harmony, sru, nameof(SpouseRelationUtility.GetLoveCluster));
    count += PatchAllScratchOverloads(
      harmony, lpru, nameof(LovePartnerRelationUtility.ExistingLovePartners));
    count += PatchAllScratchOverloads(
      harmony, bed, "FindPreferredInteractionCell");
    count += PatchAllScratchOverloads(
      harmony, tend, nameof(TendUtility.SortByTendPriority));
    count += PatchAllScratchOverloads(
      harmony, tend,
      nameof(TendUtility.GetOptimalHediffsToTendWithSingleTreatment));
    count += PatchAllScratchOverloads(
      harmony, tend, nameof(TendUtility.DoTend));
    count += PatchAllScratchOverloads(
      harmony, anomalyUtil, nameof(AnomalyUtility.GetCodexEntriesFor));
    count += PatchAllScratchOverloads(
      harmony, deathThoughts,
      nameof(PawnDiedOrDownedThoughtsUtility.TryGiveThoughts));
    count += PatchAllScratchOverloads(
      harmony, deathThoughts,
      nameof(PawnDiedOrDownedThoughtsUtility.BuildMoodThoughtsListString));
    count += PatchAllScratchOverloads(
      harmony, apparelTracker, nameof(Pawn_ApparelTracker.DropAll));
    count += PatchAllScratchOverloads(
      harmony, apparelTracker,
      nameof(Pawn_ApparelTracker.MoveAllToInventory));
    count += PatchAllScratchOverloads(
      harmony, apparelTracker,
      nameof(Pawn_ApparelTracker.Notify_LostBodyPart));
    count += PatchAllScratchOverloads(
      harmony, invTracker, "DropAllNearPawnHelper");
    count += PatchNestedScratchCallbacks(
      harmony, invTracker, "DropAllNearPawnHelper");
    count += PatchAllScratchOverloads(
      harmony, invTracker, nameof(Pawn_InventoryTracker.DropCount));
    count += PatchAllScratchOverloads(
      harmony, invTracker, nameof(Pawn_InventoryTracker.RemoveCount));

    // GrammarResolverSimpleStringExtensions, GrammarResolverSimple, and
    // GenConstruct.CanConstruct share mutable static StringBuilders/Lists
    // during concurrent job/work scanning; isolate them lock-free per worker
    // thread while preserving same-thread re-entrancy and mod patches.
    count += PatchAllScratchOverloads(
      harmony, grse, nameof(GrammarResolverSimpleStringExtensions.Formatted));
    count += PatchScratchMethods(
      harmony,
      (grs, nameof(GrammarResolverSimple.Formatted), null),
      (grs, "TryResolveInner", null),
      (grs, nameof(GrammarResolverSimple.GetArg), null),
      (grs, nameof(GrammarResolverSimple.ResolveNumCase), null),
      (grs, nameof(GrammarResolverSimple.ResolveReplace), null),
      (grs, nameof(GrammarResolverSimple.ResolveFunction), null));
    count += PatchGrammarResolverSimpleWorkingFlags(harmony, grs);
    count += PatchAllScratchOverloads(
      harmony, genConstruct, nameof(GenConstruct.CanConstruct));

    // GenPlace.PlaceSpotQualityAt, CellFinder.TryFindBestPawnStandCell, and
    // Dijkstra<IntVec3>.Run/HandleNeighbor static scratch isolation so
    // concurrent spot scoring and stand-cell searches run lock-free.
    _genPlaceThingListIsolated = false;
    _dijkstraIntVec3ScratchIsolated = false;
    _cellFinderStandCellScratchIsolated = false;

    if (_vanillaGenPlaceThingList != null) {
      MethodInfo? placeQuality = AccessTools.Method(
        genPlace,
        "PlaceSpotQualityAt",
        new[] {
          typeof(IntVec3),
          typeof(Rot4),
          typeof(Map),
          typeof(Thing),
          typeof(IntVec3),
          typeof(bool),
          typeof(Predicate<IntVec3>)
        });
      if (placeQuality != null &&
          !HarmonyPatchHelper.HasForeignPatches(placeQuality)) {
        harmony.Patch(
          placeQuality,
          transpiler: new HarmonyMethod(
            patch, nameof(TranspileStaticScratchFields)));
        _genPlaceThingListIsolated = true;
        count++;
      }
    }

    if (_vanillaDijkstraDistances != null &&
        _vanillaDijkstraQueue != null &&
        _dijkstraQueueComparer != null &&
        _vanillaDijkstraSingleNodeList != null &&
        _vanillaDijkstraTmpResult != null) {
      MethodInfo? handleNeighbor = AccessTools.Method(
        dijkstra, "HandleNeighbor");
      bool anyForeign = handleNeighbor == null ||
        HarmonyPatchHelper.HasForeignPatches(handleNeighbor);
      int runCount = 0;
      foreach (MethodInfo m in AccessTools.GetDeclaredMethods(dijkstra)) {
        if (m.Name == "Run") {
          runCount++;
          if (HarmonyPatchHelper.HasForeignPatches(m)) {
            anyForeign = true;
            break;
          }
        }
      }
      if (!anyForeign && runCount > 0) {
        count += PatchAllScratchOverloads(harmony, dijkstra, "Run");
        harmony.Patch(
          handleNeighbor!,
          transpiler: new HarmonyMethod(
            patch, nameof(TranspileStaticScratchFields)));
        count++;
        _dijkstraIntVec3ScratchIsolated = true;
      }
    }

    if (_dijkstraIntVec3ScratchIsolated &&
        _vanillaCellFinderTmpDistances != null &&
        _vanillaCellFinderTmpParents != null) {
      MethodInfo? standCell = AccessTools.Method(
        cellFinder,
        nameof(CellFinder.TryFindBestPawnStandCell),
        new[] {
          typeof(Pawn), typeof(IntVec3).MakeByRefType(), typeof(bool)
        });
      if (standCell != null &&
          !HarmonyPatchHelper.HasForeignPatches(standCell)) {
        harmony.Patch(
          standCell,
          transpiler: new HarmonyMethod(
            patch, nameof(TranspileStaticScratchFields)));
        _cellFinderStandCellScratchIsolated = true;
        count++;
      }
    }

    // Instance scratch fields shared across pawns on a map or ideo
    count += PatchInstanceScratchBuffers(harmony);

    // WorkGiver_Grower.wantedPlantDef is a mutable static ThingDef shared
    // across all growers (iterator + Sow + Harvest). Isolate it per worker
    // thread lock-free so concurrent growers never hit NRE or sow the wrong
    // crop, while preserving OmniCrafter's GrowerSow transpiler.
    count += PatchWorkGiverGrowerWantedPlantDef(harmony);

    // Re-entrant ThinkNode scratch lists (sub-nodes may recurse into
    // another ThinkNode_PrioritySorter or ThinkNode_Random on the same
    // worker thread, so push/pop a pooled list per call frame).
    Type[] thinkArgs = { typeof(Pawn), typeof(JobIssueParams) };
    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      prioritySorter,
      nameof(ThinkNode_PrioritySorter.TryIssueJobPackage),
      thinkArgs,
      patch,
      prefix: nameof(PushPrioritySorterList),
      transpiler: nameof(TranspileStaticScratchFields),
      finalizer: nameof(PopPrioritySorterList),
      prefixPriority: Priority.First,
      finalizerPriority: Priority.Last);
    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      thinkRandom,
      nameof(ThinkNode_Random.TryIssueJobPackage),
      thinkArgs,
      patch,
      prefix: nameof(PushThinkNodeRandomList),
      transpiler: nameof(TranspileStaticScratchFields),
      finalizer: nameof(PopThinkNodeRandomList),
      prefixPriority: Priority.First,
      finalizerPriority: Priority.Last);

    // Non-pawn Projectile & GenTemperature shared static scratch buffers.
    count += PatchScratchMethods(
      harmony,
      (typeof(Projectile), "CheckForFreeInterceptBetween", null),
      (typeof(VerbUtility), nameof(VerbUtility.ThingsToHit), null),
      (typeof(GenTemperature),
        nameof(GenTemperature.EqualizeTemperaturesThroughBuilding), null));
    count += PatchAllScratchOverloads(
      harmony, typeof(GenTemperature), nameof(GenTemperature.PushHeat));

    return count;
  }

  private static void ClearWorkerScratchBuffers() {
    ClearList(_workerTmpHediffs);
    ClearHashSet(_workerTmpRemovedHediffs);
    ClearList(_workerHsTmpInjuredParts);
    ClearList(_workerHsTmpNaturallyHealing);
    ClearList(_workerThTmpThoughts);
    ClearList(_workerThTmpTotalMood);
    ClearList(_workerThTmpSocial);
    ClearList(_workerThTmpTotalOpinion);
    ClearList(_workerPrtTmpSocial);
    ClearList(_workerAtfTmpTargets);
    ClearList(_workerAtfAvailShooting);
    ClearList(_workerAtfTmpScores);
    ClearList(_workerAtfTmpCanShoot);
    ClearList(_workerAtfTempDest);
    ClearList(_workerAtfTempSource);
    ClearList(_workerVerbTempLeanSources);
    ClearList(_workerVerbTempDest);
    ClearList(_workerSluTempSource);
    ClearList(_workerSluTempDest);
    ClearList(_workerGenSightTmpCells);
    ClearList(_workerMvMeleeVerbs);
    ClearList(_workerMvVerbsToAdd);
    ClearList(_workerMvVerbCategories);
    ClearList(_workerMvInitialWeights);
    ClearList(_workerSruTmpSpouses);
    ClearList(_workerSruTmpLoveRelations);
    ClearList(_workerSruTmpLoveClusterPawns);
    ClearStack(_workerSruTmpStack);
    ClearList(_workerLpruTmpExistingPartners);
    ClearList(_workerBedTmpInteractionCells);
    ClearList(_workerTendTmpHediffs);
    ClearList(_workerTendTmpHediffsToTend);
    ClearList(_workerTendTmpHediffsWithPriority);
    ClearList(_workerPreceptTmpThoughts);
    ClearList(_workerAnomalyTmpCodexEntries);
    ClearList(_workerWorkSettingsWtsByPrio);
    ClearList(_workerLtTmpMatchingFilter);
    ClearList(_workerResTmpReservers);
    ClearList(_workerBeautyRelevantCells);
    ClearHashSet(_workerBeautyVisibleRooms);
    ClearHashSet(_workerBeautyCountedThings);
    ClearList(_workerDeathTmpIndividual);
    ClearList(_workerDeathTmpAllColonists);
    ClearList(_workerApparelTmpApparelList);
    ClearList(_workerApparelTmpApparel);
    ClearList(_workerInvTmpThingList);
    ClearList(_workerInvTmpItemsToKeep);
    ClearList(_workerStunTmpAdaptationTicksLeft);
    ClearList(_workerGrseArgsLabels);
    ClearList(_workerGrseArgsObjects);
    ClearStringBuilder(_workerGrsTmpResultBuffer);
    ClearStringBuilder(_workerGrsTmpSymbolBuffer);
    ClearStringBuilder(_workerGrsTmpSymbolObjectLabel);
    ClearStringBuilder(_workerGrsTmpSymbolSubSymbol);
    ClearStringBuilder(_workerGrsTmpSymbolFunction);
    ClearStringBuilder(_workerGrsTmpSymbolArgs);
    ClearStringBuilder(_workerGrsTmpSymbolFunctionArgs);
    ClearList(_workerGrsTmpArgsLabels);
    ClearList(_workerGrsTmpArgsObjects);
    ClearStringBuilder(_workerGrsTmpArg);
    ClearList(_workerGrsNumCaseArgs);
    ClearList(_workerGrsReplaceArgs);
    ClearList(_workerGrsFunctionArgs);
    ClearList(_workerGenConstructTmpIdeoNames);
    ClearList(_workerGenPlaceThingList);
    ClearDictionary(_workerCellFinderTmpDistances);
    ClearDictionary(_workerCellFinderTmpParents);
    ClearDictionary(_workerDijkstraDistances);
    _workerDijkstraQueue?.Clear();
    ClearList(_workerDijkstraSingleNodeList);
    ClearList(_workerDijkstraTmpResult);
    ClearList(_workerProjectileCheckedCells);
    ClearList(_workerVerbUtilCellThingsFiltered);
    ClearHashSet(_workerGenTempBeqRooms);
    ClearList(_workerGenTempNeighRooms);
    _workerGrsFormatterWorking = false;
    _workerGrsSymbolParserWorking = false;
    _workerWantedPlantDef = null;
  }

  private static void ClearStringBuilder(StringBuilder? sb) {
    if (sb != null && sb.Length > 0) {
      sb.Length = 0;
    }
  }

  private static void ClearList<T>(List<T>? list) {
    if (list != null && list.Count > 0) {
      list.Clear();
    }
  }

  private static void ClearHashSet<T>(HashSet<T>? set) {
    if (set != null && set.Count > 0) {
      set.Clear();
    }
  }

  private static void ClearStack<T>(Stack<T>? stack) {
    if (stack != null && stack.Count > 0) {
      stack.Clear();
    }
  }

  private static void ClearDictionary<TKey, TValue>(
    Dictionary<TKey, TValue>? dict)
    where TKey : notnull {
    if (dict != null && dict.Count > 0) {
      dict.Clear();
    }
  }

  private static void BindRequiredScratch<T>(
    Type ownerType,
    string fieldName,
    ref T? vanillaSlot,
    string getterName,
    Dictionary<FieldInfo, MethodInfo> map)
    where T : class {
    FieldInfo field = AccessTools.Field(ownerType, fieldName)
      ?? throw new MissingFieldException(ownerType.FullName, fieldName);
    vanillaSlot = field.GetValue(null) as T
      ?? throw new InvalidOperationException(
        $"{ownerType.Name}.{fieldName} is null or unexpected type.");
    map[field] = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), getterName);
  }

  private static void TryBindScratch<T>(
    Type ownerType,
    string fieldName,
    ref T? vanillaSlot,
    string getterName,
    Dictionary<FieldInfo, MethodInfo> map)
    where T : class {
    FieldInfo? field = AccessTools.Field(ownerType, fieldName);
    if (field == null || field.GetValue(null) is not T vanilla) {
      return;
    }
    vanillaSlot = vanilla;
    map[field] = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), getterName);
  }

  private static int PatchScratchMethods(
    Harmony harmony,
    params (Type Target, string Name, Type[]? Args)[] targets) {
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;
    for (int i = 0; i < targets.Length; i++) {
      var (target, name, args) = targets[i];
      count += HarmonyPatchHelper.PatchOptional(
        harmony, target, name, args, patch,
        transpiler: nameof(TranspileStaticScratchFields));
    }
    return count;
  }

  private static int PatchAllScratchOverloads(
    Harmony harmony,
    Type target,
    string name) {
    return HarmonyPatchHelper.PatchAllOverloads(
      harmony, target, name, typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileStaticScratchFields));
  }

  private static int PatchNestedScratchCallbacks(
    Harmony harmony,
    Type ownerType,
    string methodNameFragment) {
    // Compiler-generated closures (e.g. DropAllNearPawnHelper's TryDrop
    // post-drop callback) also read the owner's static scratch list and
    // must receive the same TLS replacement transpiler as the outer method.
    var transpiler = new HarmonyMethod(
      typeof(ParallelHazardGuards), nameof(TranspileStaticScratchFields));
    int count = 0;
    Type[] nested = ownerType.GetNestedTypes(
      BindingFlags.NonPublic | BindingFlags.Public);
    for (int i = 0; i < nested.Length; i++) {
      foreach (MethodInfo m in AccessTools.GetDeclaredMethods(nested[i])) {
        if (!m.IsAbstract &&
            !m.IsGenericMethodDefinition &&
            m.Name.Contains(methodNameFragment, StringComparison.Ordinal)) {
          harmony.Patch(m, transpiler: transpiler);
          count++;
        }
      }
    }
    return count;
  }

  private static IEnumerable<CodeInstruction>
    TranspileRequiredStaticScratchFields(
      IEnumerable<CodeInstruction> instructions,
      MethodBase original) {
    FrozenDictionary<FieldInfo, MethodInfo> map =
      Volatile.Read(ref _scratchFieldMap);
    int replaced = 0;
    foreach (CodeInstruction instr in instructions) {
      if (instr.opcode == OpCodes.Ldsfld &&
          instr.operand is FieldInfo field &&
          map.TryGetValue(field, out MethodInfo? getter)) {
        replaced++;
        yield return new CodeInstruction(OpCodes.Call, getter) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
    if (replaced == 0) {
      throw new InvalidOperationException(
        "No static scratch field loads found in " +
        $"{original.DeclaringType?.FullName}.{original.Name}.");
    }
  }

  private static IEnumerable<CodeInstruction> TranspileStaticScratchFields(
    IEnumerable<CodeInstruction> instructions) {
    FrozenDictionary<FieldInfo, MethodInfo> map =
      Volatile.Read(ref _scratchFieldMap);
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

  // ---- Shared instance scratch fields (Precept & ReservationManager) ----

  private static int PatchInstanceScratchBuffers(Harmony harmony) {
    _reservationTmpReserversIsolated = false;
    var builder = new Dictionary<FieldInfo, MethodInfo>(2);

    FieldInfo? preceptField = AccessTools.Field(
      typeof(Precept), "tmpSituationalThoughts");
    if (preceptField != null) {
      _preceptTmpThoughtsRef =
        AccessTools.FieldRefAccess<Precept, List<Thought_Situational>>(
          "tmpSituationalThoughts");
      builder[preceptField] = HarmonyPatchHelper.RequireMethod(
        typeof(ParallelHazardGuards), nameof(GetPreceptTmpThoughts));
    }

    FieldInfo? resField = AccessTools.Field(
      typeof(ReservationManager), "tmpReservers");
    if (resField != null) {
      _resTmpReserversRef =
        AccessTools.FieldRefAccess<ReservationManager, List<Pawn>>(
          "tmpReservers");
      builder[resField] = HarmonyPatchHelper.RequireMethod(
        typeof(ParallelHazardGuards), nameof(GetReservationTmpReservers));
    }

    Volatile.Write(
      ref _instanceScratchFieldMap, builder.ToFrozenDictionary());

    int count = 0;
    if (preceptField != null) {
      Type[] types = {
        typeof(Precept),
        typeof(Precept_Building),
        typeof(Precept_Role)
      };
      for (int i = 0; i < types.Length; i++) {
        count += HarmonyPatchHelper.PatchAllOverloads(
          harmony,
          types[i],
          nameof(Precept.SituationThoughtsToAdd),
          typeof(ParallelHazardGuards),
          transpiler: nameof(TranspileInstanceScratchFields));
      }
    }

    if (resField != null) {
      int resCount = HarmonyPatchHelper.PatchAllOverloads(
        harmony,
        typeof(ReservationManager),
        nameof(ReservationManager.CanReserve),
        typeof(ParallelHazardGuards),
        transpiler: nameof(TranspileInstanceScratchFields));
      _reservationTmpReserversIsolated = resCount > 0;
      count += resCount;
    }

    return count;
  }

  private static IEnumerable<CodeInstruction> TranspileInstanceScratchFields(
    IEnumerable<CodeInstruction> instructions) {
    FrozenDictionary<FieldInfo, MethodInfo> map =
      Volatile.Read(ref _instanceScratchFieldMap);
    foreach (CodeInstruction instr in instructions) {
      if (instr.opcode == OpCodes.Ldfld &&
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

  private static List<Thought_Situational> GetPreceptTmpThoughts(
    Precept instance) =>
    ParallelTickContext.IsWorkerThread
      ? (_workerPreceptTmpThoughts ??= new List<Thought_Situational>())
      : _preceptTmpThoughtsRef!(instance);

  private static List<Pawn> GetReservationTmpReservers(
    ReservationManager instance) =>
    ParallelTickContext.IsWorkerThread
      ? (_workerResTmpReservers ??= new List<Pawn>())
      : _resTmpReserversRef!(instance);

  // ---- TLS scratch getters ----

  private static List<Hediff> GetTmpHediffs() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerTmpHediffs ??= new List<Hediff>())
      : _vanillaTmpHediffs!;

  private static HashSet<Hediff> GetTmpRemovedHediffs() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerTmpRemovedHediffs ??= new HashSet<Hediff>())
      : _vanillaTmpRemovedHediffs!;

  private static List<BodyPartRecord> GetHsTmpInjuredParts() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerHsTmpInjuredParts ??= new List<BodyPartRecord>())
      : _vanillaHsTmpInjuredParts!;

  private static List<BodyPartRecord> GetHsTmpNaturallyHealing() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerHsTmpNaturallyHealing ??= new List<BodyPartRecord>())
      : _vanillaHsTmpNaturallyHealing!;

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

  private static List<ISocialThought> GetPrtTmpSocial() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerPrtTmpSocial ??= new List<ISocialThought>())
      : _vanillaPrtTmpSocial!;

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

  private static List<IntVec3> GetProjectileCheckedCells() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerProjectileCheckedCells ??= new List<IntVec3>())
      : _vanillaProjectileCheckedCells!;

  private static List<Thing> GetVerbUtilCellThingsFiltered() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerVerbUtilCellThingsFiltered ??= new List<Thing>())
      : _vanillaVerbUtilCellThingsFiltered!;

  private static HashSet<Room> GetGenTempBeqRooms() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGenTempBeqRooms ??= new HashSet<Room>())
      : _vanillaGenTempBeqRooms!;

  private static List<Room> GetGenTempNeighRooms() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGenTempNeighRooms ??= new List<Room>())
      : _vanillaGenTempNeighRooms!;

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

  private static List<EntityCodexEntryDef> GetAnomalyTmpCodexEntries() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerAnomalyTmpCodexEntries ??= new List<EntityCodexEntryDef>())
      : _vanillaAnomalyTmpCodexEntries!;

  private static List<WorkTypeDef> GetWorkSettingsWtsByPrio() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerWorkSettingsWtsByPrio ??= new List<WorkTypeDef>())
      : _vanillaWorkSettingsWtsByPrio!;

  private static List<Thing> GetLtTmpMatchingFilter() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerLtTmpMatchingFilter ??= new List<Thing>())
      : _vanillaLtTmpMatchingFilter!;

  private static List<IntVec3> GetBeautyRelevantCells() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerBeautyRelevantCells ??= new List<IntVec3>())
      : _vanillaBeautyRelevantCells!;

  private static HashSet<Room> GetBeautyVisibleRooms() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerBeautyVisibleRooms ??= new HashSet<Room>())
      : _vanillaBeautyVisibleRooms!;

  private static HashSet<Thing> GetBeautyCountedThings() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerBeautyCountedThings ??= new HashSet<Thing>())
      : _vanillaBeautyCountedThings!;

  private static List<IndividualThoughtToAdd> GetDeathTmpIndividual() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerDeathTmpIndividual ??= new List<IndividualThoughtToAdd>())
      : _vanillaDeathTmpIndividual!;

  private static List<ThoughtToAddToAll> GetDeathTmpAllColonists() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerDeathTmpAllColonists ??= new List<ThoughtToAddToAll>())
      : _vanillaDeathTmpAllColonists!;

  private static List<Apparel> GetApparelTmpApparelList() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerApparelTmpApparelList ??= new List<Apparel>())
      : _vanillaApparelTmpApparelList!;

  private static List<Apparel> GetApparelTmpApparel() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerApparelTmpApparel ??= new List<Apparel>())
      : _vanillaApparelTmpApparel!;

  private static List<Thing> GetInvTmpThingList() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerInvTmpThingList ??= new List<Thing>())
      : _vanillaInvTmpThingList!;

  private static List<ThingDefCount> GetInvTmpItemsToKeep() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerInvTmpItemsToKeep ??= new List<ThingDefCount>())
      : _vanillaInvTmpItemsToKeep!;

  private static List<ThinkNode> GetPrioritySorterWorking() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerPrioritySorterWorking ??= new List<ThinkNode>())
      : _vanillaPrioritySorterWorking!;

  private static List<ThinkNode> GetThinkNodeRandomTemp() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerThinkNodeRandomTemp ??= new List<ThinkNode>())
      : _vanillaThinkNodeRandomTemp!;

  private static List<KeyValuePair<DamageDef, int>>
    GetStunTmpAdaptationTicksLeft() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerStunTmpAdaptationTicksLeft ??=
        new List<KeyValuePair<DamageDef, int>>())
      : _vanillaStunTmpAdaptationTicksLeft!;

  private static List<string> GetGrseArgsLabels() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGrseArgsLabels ??= new List<string>())
      : _vanillaGrseArgsLabels!;

  private static List<object> GetGrseArgsObjects() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGrseArgsObjects ??= new List<object>())
      : _vanillaGrseArgsObjects!;

  private static StringBuilder GetGrsTmpResultBuffer() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGrsTmpResultBuffer ??= new StringBuilder())
      : _vanillaGrsTmpResultBuffer!;

  private static StringBuilder GetGrsTmpSymbolBuffer() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGrsTmpSymbolBuffer ??= new StringBuilder())
      : _vanillaGrsTmpSymbolBuffer!;

  private static StringBuilder GetGrsTmpSymbolObjectLabel() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGrsTmpSymbolObjectLabel ??= new StringBuilder())
      : _vanillaGrsTmpSymbolObjectLabel!;

  private static StringBuilder GetGrsTmpSymbolSubSymbol() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGrsTmpSymbolSubSymbol ??= new StringBuilder())
      : _vanillaGrsTmpSymbolSubSymbol!;

  private static StringBuilder GetGrsTmpSymbolFunction() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGrsTmpSymbolFunction ??= new StringBuilder())
      : _vanillaGrsTmpSymbolFunction!;

  private static StringBuilder GetGrsTmpSymbolArgs() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGrsTmpSymbolArgs ??= new StringBuilder())
      : _vanillaGrsTmpSymbolArgs!;

  private static StringBuilder GetGrsTmpSymbolFunctionArgs() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGrsTmpSymbolFunctionArgs ??= new StringBuilder())
      : _vanillaGrsTmpSymbolFunctionArgs!;

  private static List<string> GetGrsTmpArgsLabels() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGrsTmpArgsLabels ??= new List<string>())
      : _vanillaGrsTmpArgsLabels!;

  private static List<object> GetGrsTmpArgsObjects() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGrsTmpArgsObjects ??= new List<object>())
      : _vanillaGrsTmpArgsObjects!;

  private static StringBuilder GetGrsTmpArg() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGrsTmpArg ??= new StringBuilder())
      : _vanillaGrsTmpArg!;

  private static List<string> GetGrsNumCaseArgs() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGrsNumCaseArgs ??= new List<string>())
      : _vanillaGrsNumCaseArgs!;

  private static List<string> GetGrsReplaceArgs() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGrsReplaceArgs ??= new List<string>())
      : _vanillaGrsReplaceArgs!;

  private static List<string> GetGrsFunctionArgs() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGrsFunctionArgs ??= new List<string>())
      : _vanillaGrsFunctionArgs!;

  private static List<string> GetGenConstructTmpIdeoNames() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGenConstructTmpIdeoNames ??= new List<string>())
      : _vanillaGenConstructTmpIdeoNames!;

  private static List<Thing> GetGenPlaceThingList() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerGenPlaceThingList ??= new List<Thing>())
      : _vanillaGenPlaceThingList!;

  private static Dictionary<IntVec3, float> GetCellFinderTmpDistances() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerCellFinderTmpDistances ??= new Dictionary<IntVec3, float>())
      : _vanillaCellFinderTmpDistances!;

  private static Dictionary<IntVec3, IntVec3> GetCellFinderTmpParents() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerCellFinderTmpParents ??= new Dictionary<IntVec3, IntVec3>())
      : _vanillaCellFinderTmpParents!;

  private static Dictionary<IntVec3, float> GetDijkstraDistances() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerDijkstraDistances ??= new Dictionary<IntVec3, float>())
      : _vanillaDijkstraDistances!;

  private static FastPriorityQueue<KeyValuePair<IntVec3, float>>
    GetDijkstraQueue() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerDijkstraQueue ??=
        new FastPriorityQueue<KeyValuePair<IntVec3, float>>(
          _dijkstraQueueComparer!))
      : _vanillaDijkstraQueue!;

  private static List<IntVec3> GetDijkstraSingleNodeList() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerDijkstraSingleNodeList ??= new List<IntVec3>(1))
      : _vanillaDijkstraSingleNodeList!;

  private static List<KeyValuePair<IntVec3, float>> GetDijkstraTmpResult() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerDijkstraTmpResult ??=
        new List<KeyValuePair<IntVec3, float>>())
      : _vanillaDijkstraTmpResult!;

  private readonly record struct ScratchListFrame(
    bool Active,
    List<ThinkNode>? Previous);

  private static void PushPrioritySorterList(out ScratchListFrame __state) {
    if (!ParallelTickContext.IsWorkerThread) {
      __state = default;
      return;
    }
    __state = new ScratchListFrame(true, _workerPrioritySorterWorking);
    _workerPrioritySorterWorking = ThreadStaticLists<ThinkNode>.Rent();
  }

  private static void PopPrioritySorterList(ScratchListFrame __state) {
    if (!__state.Active) {
      return;
    }
    List<ThinkNode>? current = _workerPrioritySorterWorking;
    _workerPrioritySorterWorking = __state.Previous;
    if (current != null) {
      ThreadStaticLists<ThinkNode>.Return(current);
    }
  }

  private static void PushThinkNodeRandomList(out ScratchListFrame __state) {
    if (!ParallelTickContext.IsWorkerThread) {
      __state = default;
      return;
    }
    __state = new ScratchListFrame(true, _workerThinkNodeRandomTemp);
    _workerThinkNodeRandomTemp = ThreadStaticLists<ThinkNode>.Rent();
  }

  private static void PopThinkNodeRandomList(ScratchListFrame __state) {
    if (!__state.Active) {
      return;
    }
    List<ThinkNode>? current = _workerThinkNodeRandomTemp;
    _workerThinkNodeRandomTemp = __state.Previous;
    if (current != null) {
      ThreadStaticLists<ThinkNode>.Return(current);
    }
  }

  // ---- GrammarResolverSimple re-entrancy flags TLS isolation ----

  private static int PatchGrammarResolverSimpleWorkingFlags(
    Harmony harmony,
    Type grs) {
    int count = 0;

    FieldInfo? fmtField = AccessTools.Field(grs, "formatterWorking");
    if (fmtField != null &&
        fmtField.IsStatic &&
        fmtField.FieldType == typeof(bool)) {
      _grsFormatterWorkingField = fmtField;
      _grsFormatterWorkingRef =
        AccessTools.StaticFieldRefAccess<bool>(fmtField);
      count += HarmonyPatchHelper.PatchOptional(
        harmony,
        grs,
        nameof(GrammarResolverSimple.Formatted),
        null,
        typeof(ParallelHazardGuards),
        transpiler: nameof(TranspileGrsWorkingFlags));
    }

    FieldInfo? symField = AccessTools.Field(grs, "symbolParserWorking");
    if (symField != null &&
        symField.IsStatic &&
        symField.FieldType == typeof(bool)) {
      _grsSymbolParserWorkingField = symField;
      _grsSymbolParserWorkingRef =
        AccessTools.StaticFieldRefAccess<bool>(symField);
      count += HarmonyPatchHelper.PatchOptional(
        harmony,
        grs,
        "TryResolveInner",
        null,
        typeof(ParallelHazardGuards),
        transpiler: nameof(TranspileGrsWorkingFlags));
    }

    return count;
  }

  private static IEnumerable<CodeInstruction> TranspileGrsWorkingFlags(
    IEnumerable<CodeInstruction> instructions) {
    FieldInfo? fmtField = _grsFormatterWorkingField;
    FieldInfo? symField = _grsSymbolParserWorkingField;
    MethodInfo fmtGet = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(GetGrsFormatterWorking));
    MethodInfo fmtSet = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(SetGrsFormatterWorking));
    MethodInfo symGet = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(GetGrsSymbolParserWorking));
    MethodInfo symSet = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(SetGrsSymbolParserWorking));

    foreach (CodeInstruction instr in instructions) {
      if (instr.opcode == OpCodes.Ldsfld) {
        if (fmtField != null && Equals(instr.operand, fmtField)) {
          yield return new CodeInstruction(OpCodes.Call, fmtGet) {
            labels = instr.labels,
            blocks = instr.blocks
          };
          continue;
        }
        if (symField != null && Equals(instr.operand, symField)) {
          yield return new CodeInstruction(OpCodes.Call, symGet) {
            labels = instr.labels,
            blocks = instr.blocks
          };
          continue;
        }
      } else if (instr.opcode == OpCodes.Stsfld) {
        if (fmtField != null && Equals(instr.operand, fmtField)) {
          yield return new CodeInstruction(OpCodes.Call, fmtSet) {
            labels = instr.labels,
            blocks = instr.blocks
          };
          continue;
        }
        if (symField != null && Equals(instr.operand, symField)) {
          yield return new CodeInstruction(OpCodes.Call, symSet) {
            labels = instr.labels,
            blocks = instr.blocks
          };
          continue;
        }
      }
      yield return instr;
    }
  }

  private static bool GetGrsFormatterWorking() =>
    ParallelTickContext.IsWorkerThread
      ? _workerGrsFormatterWorking
      : _grsFormatterWorkingRef!();

  private static void SetGrsFormatterWorking(bool value) {
    if (ParallelTickContext.IsWorkerThread) {
      _workerGrsFormatterWorking = value;
      return;
    }
    _grsFormatterWorkingRef!() = value;
  }

  private static bool GetGrsSymbolParserWorking() =>
    ParallelTickContext.IsWorkerThread
      ? _workerGrsSymbolParserWorking
      : _grsSymbolParserWorkingRef!();

  private static void SetGrsSymbolParserWorking(bool value) {
    if (ParallelTickContext.IsWorkerThread) {
      _workerGrsSymbolParserWorking = value;
      return;
    }
    _grsSymbolParserWorkingRef!() = value;
  }

  // ---- WorkGiver_Grower.wantedPlantDef TLS isolation (lock-free) ----

  private static int PatchWorkGiverGrowerWantedPlantDef(Harmony harmony) {
    FieldInfo? field = AccessTools.Field(
      typeof(WorkGiver_Grower), "wantedPlantDef");
    if (field == null ||
        !field.IsStatic ||
        field.FieldType != typeof(ThingDef)) {
      return 0;
    }

    _growerWantedPlantDefField = field;
    _growerWantedPlantDefRef =
      AccessTools.StaticFieldRefAccess<ThingDef?>(field);

    var transpiler = new HarmonyMethod(
      typeof(ParallelHazardGuards),
      nameof(TranspileGrowerWantedPlantDef));
    int count = 0;

    // Iterator state machine for WorkGiver_Grower.PotentialWorkCellsGlobal.
    Type[] nested = typeof(WorkGiver_Grower).GetNestedTypes(
      BindingFlags.NonPublic | BindingFlags.Public);
    for (int i = 0; i < nested.Length; i++) {
      if (!nested[i].Name.Contains(
          "PotentialWorkCellsGlobal", StringComparison.Ordinal)) {
        continue;
      }
      foreach (MethodInfo m in AccessTools.GetDeclaredMethods(nested[i])) {
        if (m.Name == "MoveNext") {
          harmony.Patch(m, transpiler: transpiler);
          count++;
        }
      }
    }

    count += HarmonyPatchHelper.PatchAllOverloads(
      harmony, typeof(WorkGiver_GrowerHarvest),
      nameof(WorkGiver_GrowerHarvest.HasJobOnCell),
      typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileGrowerWantedPlantDef));
    count += HarmonyPatchHelper.PatchAllOverloads(
      harmony, typeof(WorkGiver_GrowerSow),
      "ExtraRequirements",
      typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileGrowerWantedPlantDef));
    count += HarmonyPatchHelper.PatchAllOverloads(
      harmony, typeof(WorkGiver_GrowerSow),
      nameof(WorkGiver_GrowerSow.JobOnCell),
      typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileGrowerWantedPlantDef));

    return count;
  }

  private static IEnumerable<CodeInstruction> TranspileGrowerWantedPlantDef(
    IEnumerable<CodeInstruction> instructions) {
    FieldInfo field = _growerWantedPlantDefField!;
    MethodInfo getter = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(GetGrowerWantedPlantDef));
    MethodInfo setter = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(SetGrowerWantedPlantDef));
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

  private static ThingDef? GetGrowerWantedPlantDef() =>
    ParallelTickContext.IsWorkerThread
      ? _workerWantedPlantDef
      : _growerWantedPlantDefRef!();

  private static void SetGrowerWantedPlantDef(ThingDef? def) {
    if (ParallelTickContext.IsWorkerThread) {
      _workerWantedPlantDef = def;
      return;
    }
    _growerWantedPlantDefRef!() = def;
  }

  // ---- SimplePool<T> thread safety (non-thread-safe Queue<T>) ----

  // Lock-free per-type replacement pool. Do NOT Harmony-patch closed
  // reference-type instantiations of SimplePool<T> directly because CoreCLR
  // shares a single __Canon JIT body across them, causing Harmony detours to
  // collide and return the wrong T (e.g. ArrayTypeMismatchException).
  private static class SafeSimplePool<T> where T : new() {
    private static readonly ConcurrentQueue<T> FreeItems = new();

    public static T Get() =>
      FreeItems.TryDequeue(out T? item) ? item : new T();

    public static void Return(T item) {
      if (item != null) {
        FreeItems.Enqueue(item);
      }
    }
  }

  private static int PatchSimplePoolSafety(Harmony harmony) {
    // Redirect SimplePool<T>.Get/Return at known parallel-reachable call
    // sites (especially Pawn_RelationsTracker's iterator state machines
    // whose concurrent Queue<T> access threw NRE in MoveNext and finally).
    var transpiler = new HarmonyMethod(
      typeof(ParallelHazardGuards), nameof(TranspileSimplePoolCalls));
    int count = 0;

    // Compiler-generated iterator state machines on Pawn_RelationsTracker.
    Type[] nested = typeof(Pawn_RelationsTracker).GetNestedTypes(
      BindingFlags.NonPublic | BindingFlags.Public);
    for (int i = 0; i < nested.Length; i++) {
      string n = nested[i].Name;
      if (!n.Contains("FamilyByBlood_Internal") &&
          !n.Contains("PotentiallyRelatedPawns")) {
        continue;
      }
      foreach (MethodInfo m in AccessTools.GetDeclaredMethods(nested[i])) {
        if (m.Name == "MoveNext" || m.Name.Contains("Finally")) {
          harmony.Patch(m, transpiler: transpiler);
          count++;
        }
      }
    }

    // Additional SimplePool<T> callers reachable during pawn/map ticks.
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(PawnGenerator), nameof(PawnGenerator.RedressPawn),
      null, typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileSimplePoolCalls));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(Explosion), nameof(Explosion.SpawnSetup),
      new[] { typeof(Map), typeof(bool) }, typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileSimplePoolCalls));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(Explosion), nameof(Explosion.DeSpawn),
      new[] { typeof(DestroyMode) }, typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileSimplePoolCalls));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(GenClosest), nameof(GenClosest.RegionwiseBFSWorker),
      null, typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileSimplePoolCalls));

    Type? trackingScope = typeof(ListerBuildings).GetNestedType(
      "TrackingScope", BindingFlags.NonPublic | BindingFlags.Public);
    if (trackingScope != null) {
      foreach (ConstructorInfo ctor in
               AccessTools.GetDeclaredConstructors(trackingScope)) {
        harmony.Patch(ctor, transpiler: transpiler);
        count++;
      }
      count += HarmonyPatchHelper.PatchOptional(
        harmony, trackingScope, nameof(IDisposable.Dispose),
        Type.EmptyTypes, typeof(ParallelHazardGuards),
        transpiler: nameof(TranspileSimplePoolCalls));
    }

    return count;
  }

  private static IEnumerable<CodeInstruction> TranspileSimplePoolCalls(
    IEnumerable<CodeInstruction> instructions) {
    foreach (CodeInstruction instr in instructions) {
      if (instr.opcode == OpCodes.Call &&
          instr.operand is MethodInfo mi &&
          mi.DeclaringType is { IsGenericType: true } decl &&
          decl.GetGenericTypeDefinition() == typeof(SimplePool<>) &&
          (mi.Name == "Get" || mi.Name == "Return")) {
        Type elemType = decl.GetGenericArguments()[0];
        MethodInfo? replacement = typeof(SafeSimplePool<>)
          .MakeGenericType(elemType)
          .GetMethod(mi.Name, BindingFlags.Public | BindingFlags.Static);
        if (replacement != null) {
          yield return new CodeInstruction(OpCodes.Call, replacement) {
            labels = instr.labels,
            blocks = instr.blocks
          };
          continue;
        }
      }
      yield return instr;
    }
  }
}
