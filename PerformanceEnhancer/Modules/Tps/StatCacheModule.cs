using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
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
public sealed class StatCacheModule : IPatchModule {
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
  private static bool _active;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey => nameof(OptimizationSettings.EnableStatCache);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableStatCache;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) =>
    compat.ResolveSupersede(compat.StatPatchActive, "stat cache");

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _statFieldRef = AccessTools.FieldRefAccess<StatWorker, StatDef>("stat");
    int count = 0;

    MethodInfo getValue = AccessTools.Method(
      typeof(StatWorker),
      nameof(StatWorker.GetValue),
      new[] { typeof(Thing), typeof(bool), typeof(int) })
      ?? throw new MissingMethodException(
        nameof(StatWorker), nameof(StatWorker.GetValue));

    harmony.Patch(
      getValue,
      prefix: new HarmonyMethod(
        typeof(StatCacheModule), nameof(PrefixGetValue)),
      postfix: new HarmonyMethod(
        typeof(StatCacheModule), nameof(PostfixGetValue)));
    count++;

    count += PatchPostfix(
      harmony, typeof(StatWorker), nameof(StatWorker.TryClearCache),
      Type.EmptyTypes, nameof(OnWorkerCacheClear));
    count += PatchPostfix(
      harmony, typeof(StatWorker), nameof(StatWorker.DeleteStatCache),
      Type.EmptyTypes, nameof(OnWorkerCacheClear));
    count += PatchPostfix(
      harmony, typeof(StatWorker), nameof(StatWorker.ClearCacheForThing),
      new[] { typeof(Thing) }, nameof(OnWorkerCacheClear));

    count += PatchPostfix(
      harmony, typeof(Pawn_ApparelTracker),
      nameof(Pawn_ApparelTracker.Notify_ApparelChanged),
      Type.EmptyTypes, nameof(OnGlobalStatInvalidated));
    count += PatchPostfix(
      harmony, typeof(Pawn_EquipmentTracker),
      nameof(Pawn_EquipmentTracker.Notify_EquipmentAdded),
      new[] { typeof(ThingWithComps) }, nameof(OnGlobalStatInvalidated));
    count += PatchPostfix(
      harmony, typeof(Pawn_EquipmentTracker),
      nameof(Pawn_EquipmentTracker.Notify_EquipmentRemoved),
      new[] { typeof(ThingWithComps) }, nameof(OnGlobalStatInvalidated));
    count += PatchPostfix(
      harmony, typeof(Pawn_HealthTracker),
      nameof(Pawn_HealthTracker.Notify_HediffChanged),
      new[] { typeof(Hediff) }, nameof(OnGlobalStatInvalidated));
    count += PatchPostfix(
      harmony, typeof(TraitSet), nameof(TraitSet.GainTrait),
      new[] { typeof(Trait), typeof(bool) }, nameof(OnGlobalStatInvalidated));
    count += PatchPostfix(
      harmony, typeof(TraitSet), nameof(TraitSet.RemoveTrait),
      new[] { typeof(Trait), typeof(bool) }, nameof(OnGlobalStatInvalidated));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    Interlocked.Increment(ref _globalVersion);
    WorkerCaches.Clear();
  }

  private static int PatchPostfix(
    Harmony harmony,
    Type type,
    string name,
    Type[] args,
    string handler) {
    MethodInfo? method = AccessTools.Method(type, name, args);
    if (method == null) {
      throw new MissingMethodException(type.FullName, name);
    }
    harmony.Patch(
      method,
      postfix: new HarmonyMethod(typeof(StatCacheModule), handler));
    return 1;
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

    WorkerCache cache = WorkerCaches.GetOrCreateValue(__instance);
    var key = new StatKey(thing.thingIDNumber, applyPostProcess);
    int tick = Find.TickManager?.TicksGame ?? 0;
    bool immutable = stat.immutable;
    int version = immutable
      ? Volatile.Read(ref cache.Version)
      : CombineVersions(
        Volatile.Read(ref cache.Version),
        Volatile.Read(ref _globalVersion));
    int maxAge = immutable ? int.MaxValue : cacheStaleAfterTicks;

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

  private static int CombineVersions(int localVer, int globalVer) {
    return HashCode.Combine(localVer, globalVer);
  }
}
