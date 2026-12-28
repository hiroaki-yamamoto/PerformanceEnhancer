using HarmonyLib;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Parallel;
using PerformanceEnhancer.Core.Pools;
using PerformanceEnhancer.Core.Settings;
using PerformanceEnhancer.Settings;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// OPT-TPS-12: Experimental opt-in parallel tick module (default OFF).
/// Dispatches eligible <see cref="TickList.Tick"/> items
/// (<c>Normal</c>: pawns, projectiles, turrets; <c>Rare</c>: pawns, corpses;
/// <c>Long</c>: pawns, plants), multi-map temperature/gas ticks, and
/// <see cref="RimWorld.Planet.WorldPawns.DoMothballProcessing"/>
/// classifications across worker threads using
/// <see cref="ParallelPawnDispatcher"/> while isolating <see cref="Rand"/>,
/// deferring main-thread-only APIs via <see cref="DeferredCommitQueue"/>, and
/// guarding audited hazard sites.
/// </summary>
public sealed partial class ParallelPawnTickModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-12";

  /// <summary>
  /// Known RimWorld 1.7 hazard sites guarded during concurrent pawn ticks.
  /// </summary>
  public static readonly string[] AuditedHazardSites = new[] {
    "ThingOwnerUtility",
    "ReservationManager",
    "RegionListersUpdater",
    "SituationalThoughtHandler",
    "MapPawns",
    "PawnsFinder",
    "DesignationManager",
    "MapDrawer",
    "WealthWatcher",
    "MemoryThoughtHandler",
    "PawnRenderTree",
    "Pawn_HealthTracker",
    "Reachability",
    "RegionTraverser",
    "Room",
    "PawnPath",
    "ThingGrid",
    "JobMaker",
    "UniqueIDsManager",
    "Pawn_JobTracker",
    "WorkGiver_DoBill",
    "ResourceCounter",
    "InteractionDef",
    "MoteMaker",
    "RealtimeMoteList",
    "AbilityDef",
    "FleckManager",
    "BattleLog",
    "GenPlace",
    "HediffSet",
    "ThoughtHandler",
    "AttackTargetFinder",
    "AttackTargetsCache",
    "Verb",
    "ShootLeanUtility",
    "GenSight",
    "Pawn_MeleeVerbs",
    "CellFinder",
    "Dijkstra",
    "ToilMaker",
    "SpouseRelationUtility",
    "LovePartnerRelationUtility",
    "PawnCapacitiesHandler",
    "GenClosest",
    "PawnDestinationReservationManager",
    "EnrouteManager",
    "PhysicalInteractionReservationManager",
    "AttackTargetReservationManager",
    "RecordDef",
    "Building_Bed",
    "TendUtility",
    "Precept",
    "PathFinder",
    "PawnPathPool",
    "Selector",
    "Pawn_CarryTracker",
    "ListerMergeables",
    "TaleManager",
    "SimplePool",
    "Pawn_RelationsTracker",
    "PickUpAndHaul",
    "AnomalyUtility",
    "EntityCodex",
    "HiddenItemsManager",
    "ListerThings",
    "Region",
    "CompSightstealer",
    "Pawn_PathFollower",
    "LongEventHandler",
    "GenSpawn",
    "Blueprint",
    "UltimateGeneMachine",
    "Replace_Stuff",
    "Pawn_WorkSettings",
    "WorkRoles",
    "PUAHSharedStorage",
    "MoreMechanoidsWorkModes",
    "MissileGirl",
    "BeautyUtility",
    "PawnDiedOrDownedThoughtsUtility",
    "Hediff_Shambler",
    "Corpse",
    "Pawn_ApparelTracker",
    "Pawn_InventoryTracker",
    "Toils_Recipe",
    "TradeSession",
    "FindAndTrade",
    "PawnComponentsUtility",
    "ListerBuildings",
    "Hediff_BandNode",
    "Pawn_MechanitorTracker",
    "MechanitorUtility",
    "MechanitorControlGroup",
    "JobDriver",
    "JobUtility",
    "ToilFailConditions",
    "StunHandler",
    "GrammarResolver",
    "GrammarResolverSimple",
    "GrammarResolverSimpleStringExtensions",
    "RulePackDef",
    "RulePack",
    "GenConstruct",
    "Toils_Haul",
    "Projectile",
    "VerbUtility",
    "Building_TurretGun",
    "Plant",
    "Corpse",
    "GenTemperature",
    "MessagesRepeatAvoider",
    "TileTemperaturesComp",
    "RoofCollapserImmediate",
    "MapTemperature",
    "GasGrid",
    "WorldPawns"
  };

  /// <summary>
  /// Shared main-thread commit queue drained after parallel barriers.
  /// </summary>
  public static DeferredCommitQueue CommitQueue { get; } = new();

  private static int _maxDegreeOfParallelism =
    SettingsDefaults.DefaultParallelPawnTickCores;

  private static AccessTools.FieldRef<TickList, TickerType>? _tickTypeRef;
  private static AccessTools.FieldRef<TickList, List<List<Thing>>>?
    _thingListsRef;
  private static AccessTools.FieldRef<TickList, List<Thing>>?
    _thingsToRegisterRef;
  private static AccessTools.FieldRef<TickList, List<Thing>>?
    _thingsToDeregisterRef;
  private static volatile bool _active;

  private static readonly Action<Exception> LogDeferredError =
    static ex =>
      Log.Error($"[PerformanceEnhancer] Deferred tick error: {ex}");

  private static readonly Func<Thing, int> ThingIdSelector =
    static t => t.thingIDNumber;

  private static readonly Action<Thing> TickThingAction =
    static t => {
      if (t.Destroyed) {
        return;
      }
      try {
        t.DoTick();
      } catch (Exception ex) {
        ParallelTickContext.RecordError();
        string label = t.ToStringSafe();
        IntVec3 pos = t.Position;
        int id = t.thingIDNumber;
        CommitQueue.Enqueue(() => LogTickError(label, pos, id, ex));
      } finally {
        ParallelHazardGuards.ClearWorkerBuffers();
      }
    };

  /// <summary>
  /// Maximum number of CPU cores configured for parallel pawn ticks.
  /// Thread-safe for lock-free reads from worker dispatch code.
  /// </summary>
  public static int MaxDegreeOfParallelism =>
    Volatile.Read(ref _maxDegreeOfParallelism);

  /// <summary>
  /// Updates the configured CPU core count atomically after clamping it to
  /// this machine's supported range.
  /// </summary>
  /// <param name="cores">Requested number of CPU cores.</param>
  public static void SetMaxDegreeOfParallelism(int cores) {
    int clamped = SettingsDefaults.ClampParallelPawnTickCores(cores);
    Volatile.Write(ref _maxDegreeOfParallelism, clamped);
  }

  /// <summary>Initializes the OPT-TPS-12 module descriptor.</summary>
  public ParallelPawnTickModule()
    : base(ModuleId, nameof(OptimizationSettings.EnableParallelPawnTicks)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableParallelPawnTicks;

  /// <inheritdoc />
  public override CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) {
    if (compat.IsInstalled && compat.SoyuzActive) {
      return new CompatDecision(
        CompatStatus.YieldedToMissileGirl,
        "Incompatible with Missile Girl Soyuz time dilation.");
    }
    return CompatDecision.Active;
  }

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    SetMaxDegreeOfParallelism(settings.ParallelPawnTickCores);

    if (HasIncompatibleParallelMod()) {
      return PatchApplyResult.Skipped(
        this,
        new CompatDecision(
          CompatStatus.YieldedToMissileGirl,
          "Another parallel-tick mod is active; PE stays inactive."));
    }

    _tickTypeRef =
      AccessTools.FieldRefAccess<TickList, TickerType>("tickType");
    _thingListsRef =
      AccessTools.FieldRefAccess<TickList, List<List<Thing>>>("thingLists");
    _thingsToRegisterRef =
      AccessTools.FieldRefAccess<TickList, List<Thing>>("thingsToRegister");
    _thingsToDeregisterRef =
      AccessTools.FieldRefAccess<TickList, List<Thing>>(
        "thingsToDeregister");

    int count = ParallelHazardGuards.ApplyAll(harmony);
    count += HarmonyPatchHelper.PatchRequired(
      harmony,
      typeof(TickList),
      nameof(TickList.Tick),
      Type.EmptyTypes,
      typeof(ParallelPawnTickModule),
      prefix: nameof(PrefixTickListTick));
    count += ApplySectionBPatches(harmony);

    _active = true;
    ParallelTickContext.ResetStats();
    return PatchApplyResult.Succeeded(
      this,
      new CompatDecision(
        CompatStatus.Active,
        $"Parallel pawn tick dispatch active " +
        $"({MaxDegreeOfParallelism} cores, {count} guards)."),
      count);
  }

  /// <inheritdoc />
  public override void OnWorldOrMapReset() {
    CommitQueue.Clear();
    ParallelTickContext.ResetStats();
    ResetSectionBState();
    ParallelHazardGuards.OnWorldOrMapReset();
  }

  /// <summary>
  /// Drains deferred main-thread actions queued during a parallel phase.
  /// </summary>
  public static void DrainDeferredActions() {
    int drained = CommitQueue.DrainAll(LogDeferredError);
    ParallelTickContext.RecordDeferredDrained(drained);
  }

  private static bool PrefixTickListTick(TickList __instance) {
    if (!_active || ParallelTickContext.InParallelPhase) {
      return true;
    }

    int maxCores = MaxDegreeOfParallelism;
    if (maxCores <= 1) {
      return true;
    }

    TickerType tickType = _tickTypeRef!(__instance);
    if (tickType != TickerType.Normal &&
        tickType != TickerType.Rare &&
        tickType != TickerType.Long) {
      return true;
    }

    List<List<Thing>> lists = _thingListsRef!(__instance);
    int bucketCount = lists.Count;
    if (bucketCount <= 0) {
      return true;
    }

    List<Thing> toRegister = _thingsToRegisterRef!(__instance);
    List<Thing> toDeregister = _thingsToDeregisterRef!(__instance);
    int tick = Find.TickManager?.TicksGame ?? 0;
    int activeIdx = TickListBucketHelper.GetActiveBucketIndex(
      tick, bucketCount);
    List<Thing> bucket = lists[activeIdx];

    // Skip interception overhead when too few things could possibly run.
    if (!DebugSettings.fastEcology &&
        bucket.Count + toRegister.Count <
        ParallelPawnDispatcher.MinItemsForParallel) {
      return true;
    }

    // Apply pending registrations and deregistrations on the main thread
    // using exact vanilla TickList bucket distribution before snapshotting.
    if (toRegister.Count > 0) {
      for (int i = 0; i < toRegister.Count; i++) {
        Thing reg = toRegister[i];
        int idx = TickListBucketHelper.GetItemBucketIndex(
          reg.GetHashCode(), bucketCount);
        lists[idx].Add(reg);
      }
      toRegister.Clear();
    }
    if (toDeregister.Count > 0) {
      for (int i = 0; i < toDeregister.Count; i++) {
        Thing dereg = toDeregister[i];
        int idx = TickListBucketHelper.GetItemBucketIndex(
          dereg.GetHashCode(), bucketCount);
        lists[idx].Remove(dereg);
      }
      toDeregister.Clear();
    }

    if (DebugSettings.fastEcology) {
      Find.World?.tileTemperatures?.ClearCaches();
      RunFastEcologyPlants(lists);
    }

    List<Thing> parallelItems = ThreadStaticLists<Thing>.Rent();
    List<Thing> sequentialItems = ThreadStaticLists<Thing>.Rent();
    try {
      int total = bucket.Count;
      for (int i = 0; i < total; i++) {
        Thing t = bucket[i];
        if (t == null || t.Destroyed) {
          continue;
        }
        if (IsParallelEligible(tickType, t)) {
          parallelItems.Add(t);
        } else {
          sequentialItems.Add(t);
        }
      }

      // Tick non-eligible things sequentially on the main thread first to
      // preserve vanilla environment updates before parallel dispatch.
      TickThingsSequential(sequentialItems);

      if (parallelItems.Count > 0) {
        // Warm lazy Unity Texture2D caches on the main thread before workers
        // invoke Ability.MoteTick() or InteractionDef.GetSymbol().
        ParallelHazardGuards.PreloadMainThreadDefAssets();
        ParallelPawnDispatcher.Dispatch(
          parallelItems,
          tick,
          maxCores,
          ThingIdSelector,
          TickThingAction,
          CommitQueue,
          LogDeferredError);
      }

      return false;
    } finally {
      ThreadStaticLists<Thing>.Return(parallelItems);
      ThreadStaticLists<Thing>.Return(sequentialItems);
    }
  }

  private static void TickThingsSequential(List<Thing> things) {
    int count = things.Count;
    for (int i = 0; i < count; i++) {
      Thing t = things[i];
      if (t.Destroyed) {
        continue;
      }
      try {
        t.DoTick();
      } catch (Exception ex) {
        LogTickError(t.ToStringSafe(), t.Position, t.thingIDNumber, ex);
      }
    }
  }

  private static void LogTickError(
    string label,
    IntVec3 pos,
    int thingId,
    Exception ex) {
    string msg = $"Exception ticking {label} (at {pos}): {ex}";
    if (Prefs.DevMode) {
      Log.Error(msg);
    } else {
      Log.ErrorOnce(msg, thingId ^ 0x2277B91);
    }
  }

  private static bool HasIncompatibleParallelMod() {
    try {
      return ModsConfig.IsActive("rwmt.rimthreaded") ||
        ModsConfig.IsActive("overclock.performance");
    } catch {
      return false;
    }
  }
}
