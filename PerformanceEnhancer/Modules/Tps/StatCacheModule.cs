using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Caches;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Settings;
using RimWorld;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// OPT-TPS-07: Replaces <see cref="StatWorker.GetValue(Thing,bool,int)"/>'s
/// redundant multi-probe dictionary lookup and <c>StatCacheEntry</c> heap
/// allocations with a single-probe sharded value cache. Supersedes Missile
/// Girl's non-thread-safe static stat cache.
/// </summary>
public sealed class StatCacheModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-07";

  private readonly record struct StatKey(int ThingId, bool ApplyPostProcess);

  private readonly record struct LookupState(
    bool Track,
    WorkerCache? Cache,
    StatKey Key,
    int Version,
    int Tick);

  private sealed class WorkerCache {
    public readonly ShardedVersionedCache<StatKey, float> Values =
      new(shardCount: 16, totalCapacity: 4096);
    public int Version = 1;
  }

  private static readonly ConditionalWeakTable<StatWorker, WorkerCache>
    WorkerCaches = new();
  private static int _globalVersion = 1;
  private static AccessTools.FieldRef<StatWorker, StatDef>? _statFieldRef;
  private static volatile bool _active;

  /// <summary>Initializes the OPT-TPS-07 module descriptor.</summary>
  public StatCacheModule()
    : base(ModuleId, nameof(OptimizationSettings.EnableStatCache)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableStatCache;

  /// <inheritdoc />
  public override CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) =>
    compat.ResolveSupersede(compat.StatPatchActive, "stat cache");

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _statFieldRef = AccessTools.FieldRefAccess<StatWorker, StatDef>("stat");
    Type patch = typeof(StatCacheModule);
    int count = 0;

    count += HarmonyPatchHelper.PatchRequired(
      harmony,
      typeof(StatWorker),
      nameof(StatWorker.GetValue),
      new[] { typeof(Thing), typeof(bool), typeof(int) },
      patch,
      prefix: nameof(PrefixGetValue),
      postfix: nameof(PostfixGetValue));

    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(StatWorker), nameof(StatWorker.TryClearCache),
      Type.EmptyTypes, patch, postfix: nameof(OnWorkerCacheClear));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(StatWorker), nameof(StatWorker.DeleteStatCache),
      Type.EmptyTypes, patch, postfix: nameof(OnWorkerCacheClear));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(StatWorker), nameof(StatWorker.ClearCacheForThing),
      new[] { typeof(Thing) }, patch, postfix: nameof(OnWorkerCacheClear));

    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Pawn_ApparelTracker),
      nameof(Pawn_ApparelTracker.Notify_ApparelChanged),
      Type.EmptyTypes, patch, postfix: nameof(OnGlobalStatInvalidated));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Pawn_EquipmentTracker),
      nameof(Pawn_EquipmentTracker.Notify_EquipmentAdded),
      new[] { typeof(ThingWithComps) }, patch,
      postfix: nameof(OnGlobalStatInvalidated));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Pawn_EquipmentTracker),
      nameof(Pawn_EquipmentTracker.Notify_EquipmentRemoved),
      new[] { typeof(ThingWithComps) }, patch,
      postfix: nameof(OnGlobalStatInvalidated));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Pawn_HealthTracker),
      nameof(Pawn_HealthTracker.Notify_HediffChanged),
      new[] { typeof(Hediff) }, patch,
      postfix: nameof(OnGlobalStatInvalidated));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Pawn_GeneTracker),
      nameof(Pawn_GeneTracker.AddGene),
      new[] { typeof(GeneDef), typeof(bool) }, patch,
      postfix: nameof(OnGlobalStatInvalidated));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Pawn_GeneTracker),
      nameof(Pawn_GeneTracker.RemoveGene),
      new[] { typeof(Gene) }, patch,
      postfix: nameof(OnGlobalStatInvalidated));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Pawn_GeneTracker),
      nameof(Pawn_GeneTracker.ClearXenogenes),
      Type.EmptyTypes, patch, postfix: nameof(OnGlobalStatInvalidated));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(TraitSet), nameof(TraitSet.GainTrait),
      new[] { typeof(Trait), typeof(bool) }, patch,
      postfix: nameof(OnGlobalStatInvalidated));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(TraitSet), nameof(TraitSet.RemoveTrait),
      new[] { typeof(Trait), typeof(bool) }, patch,
      postfix: nameof(OnGlobalStatInvalidated));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public override void OnWorldOrMapReset() {
    Interlocked.Increment(ref _globalVersion);
    WorkerCaches.Clear();
  }

  private static void OnWorkerCacheClear(StatWorker __instance) {
    if (!_active || __instance == null) {
      return;
    }
    if (WorkerCaches.TryGetValue(__instance, out WorkerCache? cache)) {
      Interlocked.Increment(ref cache.Version);
      cache.Values.Clear();
    }
  }

  private static void OnGlobalStatInvalidated() {
    if (!_active) {
      return;
    }
    Interlocked.Increment(ref _globalVersion);
  }

  private static bool PrefixGetValue(
    StatWorker __instance,
    Thing thing,
    bool applyPostProcess,
    int cacheStaleAfterTicks,
    ref float __result,
    ref LookupState __state) {
    if (!_active || thing == null ||
        cacheStaleAfterTicks == StatWorker.IGNORE_CACHE) {
      __state = default;
      return true;
    }

    StatDef? stat = _statFieldRef!(__instance);
    if (stat == null) {
      __state = default;
      return true;
    }

    bool immutable = stat.immutable;
    if (!immutable && cacheStaleAfterTicks <= 0) {
      __state = default;
      return true;
    }

    WorkerCache cache = WorkerCaches.GetOrCreateValue(__instance);
    // Vanilla non-immutable StatWorker.GetValue always evaluates with
    // applyPostProcess = true regardless of the caller argument.
    var key = new StatKey(
      thing.thingIDNumber, immutable ? applyPostProcess : true);
    int tick = Find.TickManager?.TicksGame ?? 0;
    int version = immutable
      ? Volatile.Read(ref cache.Version)
      : HashCode.Combine(
        Volatile.Read(ref cache.Version),
        Volatile.Read(ref _globalVersion));
    // Vanilla checks (tick - entry.gameTick) < cacheStaleAfterTicks.
    // ShardedVersionedCache.TryGet uses <=, so subtract 1 for exact parity.
    int maxAge = immutable ? int.MaxValue : cacheStaleAfterTicks - 1;

    if (cache.Values.TryGet(key, version, tick, maxAge, out float cached)) {
      __result = cached;
      __state = default;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }

    __state = new LookupState(true, cache, key, version, tick);
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }

  private static void PostfixGetValue(float __result, LookupState __state) {
    if (!__state.Track || __state.Cache == null) {
      return;
    }
    __state.Cache.Values.Set(
      __state.Key, __result, __state.Version, __state.Tick);
  }
}
