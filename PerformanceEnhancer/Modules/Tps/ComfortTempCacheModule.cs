using HarmonyLib;
using PerformanceEnhancer.Core.Caches;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Core.Settings;
using PerformanceEnhancer.Settings;
using RimWorld;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// OPT-TPS-08: Caches
/// <see cref="GenTemperature.ComfortableTemperatureRange(Pawn)"/>
/// per pawn ID in a sharded, version-invalidated cache without per-tick
/// dictionary clears or heap allocations. Supersedes Missile Girl's static
/// temperature cache.
/// </summary>
public sealed class ComfortTempCacheModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-08";

  private readonly record struct LookupState(
    bool Track,
    int PawnId,
    int Version,
    int Tick);

  private static readonly ShardedVersionedCache<int, FloatRange> Cache =
    new(shardCount: 16, totalCapacity: 2048);

  private static int _version = 1;
  private static volatile bool _active;

  /// <summary>Initializes the OPT-TPS-08 module descriptor.</summary>
  public ComfortTempCacheModule()
    : base(ModuleId, nameof(OptimizationSettings.EnableComfortTempCache)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableComfortTempCache;

  /// <inheritdoc />
  public override CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) =>
    compat.ResolveSupersede(compat.TempPatchActive, "temp cache");

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    Type patch = typeof(ComfortTempCacheModule);
    int count = 0;

    count += HarmonyPatchHelper.PatchRequired(
      harmony,
      typeof(GenTemperature),
      nameof(GenTemperature.ComfortableTemperatureRange),
      new[] { typeof(Pawn) },
      patch,
      prefix: nameof(PrefixComfortableRange),
      postfix: nameof(PostfixComfortableRange));

    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Pawn_ApparelTracker),
      nameof(Pawn_ApparelTracker.Notify_ApparelChanged),
      Type.EmptyTypes, patch, postfix: nameof(Invalidate));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Pawn_EquipmentTracker),
      nameof(Pawn_EquipmentTracker.Notify_EquipmentAdded),
      new[] { typeof(ThingWithComps) }, patch, postfix: nameof(Invalidate));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Pawn_EquipmentTracker),
      nameof(Pawn_EquipmentTracker.Notify_EquipmentRemoved),
      new[] { typeof(ThingWithComps) }, patch, postfix: nameof(Invalidate));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Pawn_HealthTracker),
      nameof(Pawn_HealthTracker.Notify_HediffChanged),
      new[] { typeof(Hediff) }, patch, postfix: nameof(Invalidate));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Pawn_GeneTracker),
      nameof(Pawn_GeneTracker.AddGene),
      new[] { typeof(GeneDef), typeof(bool) }, patch,
      postfix: nameof(Invalidate));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Pawn_GeneTracker),
      nameof(Pawn_GeneTracker.RemoveGene),
      new[] { typeof(Gene) }, patch, postfix: nameof(Invalidate));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(Pawn_GeneTracker),
      nameof(Pawn_GeneTracker.ClearXenogenes),
      Type.EmptyTypes, patch, postfix: nameof(Invalidate));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(TraitSet), nameof(TraitSet.GainTrait),
      new[] { typeof(Trait), typeof(bool) }, patch,
      postfix: nameof(Invalidate));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(TraitSet), nameof(TraitSet.RemoveTrait),
      new[] { typeof(Trait), typeof(bool) }, patch,
      postfix: nameof(Invalidate));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public override void OnWorldOrMapReset() {
    Interlocked.Increment(ref _version);
    Cache.Clear();
  }

  private static void Invalidate() {
    if (_active) {
      Interlocked.Increment(ref _version);
    }
  }

  private static bool PrefixComfortableRange(
    Pawn p,
    ref FloatRange __result,
    ref LookupState __state) {
    if (!_active || p == null) {
      __state = default;
      return true;
    }

    int pawnId = p.thingIDNumber;
    int ver = Volatile.Read(ref _version);
    int tick = Find.TickManager?.TicksGame ?? 0;

    if (Cache.TryGet(
        pawnId,
        ver,
        tick,
        SettingsDefaults.StatCacheMaxAgeTicks,
        out FloatRange cached)) {
      __result = cached;
      __state = default;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }

    __state = new LookupState(true, pawnId, ver, tick);
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }

  private static void PostfixComfortableRange(
    FloatRange __result,
    LookupState __state) {
    if (!__state.Track) {
      return;
    }
    Cache.Set(__state.PawnId, __result, __state.Version, __state.Tick);
  }
}
