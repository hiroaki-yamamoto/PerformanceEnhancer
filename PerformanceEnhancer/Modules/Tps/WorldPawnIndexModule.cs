using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Caches;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Core.Lifecycle;
using PerformanceEnhancer.Settings;
using RimWorld;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// OPT-TPS-04: Memoizes exact
/// <see cref="QuestManager.IsReservedByAnyQuest(Pawn)"/> results per
/// quest-state generation (plus bounded safety TTL) in a sharded value-type
/// cache keyed by <c>thingIDNumber</c> so world-pawn ticks resolve quest
/// reservations in O(1) without pinning <see cref="Pawn"/> references.
/// Supersedes Missile Girl's heuristic Soyuz mothballing.
/// </summary>
public sealed class WorldPawnIndexModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-04";

  private const int SafetyTtlTicks = 250;
  private const int MaxCachedEntries = 4096;

  private readonly record struct LookupState(
    bool Track,
    ShardedVersionedCache<int, bool>? Cache,
    int PawnId,
    long Version,
    int Tick);

  private static readonly ConditionalWeakTable<QuestManager,
    ShardedVersionedCache<int, bool>> ManagerCaches = new();
  private static readonly GenerationCounter QuestVersion = new();
  private static volatile bool _active;

  /// <summary>Initializes the OPT-TPS-04 module descriptor.</summary>
  public WorldPawnIndexModule()
    : base(ModuleId, nameof(OptimizationSettings.EnableWorldPawnIndex)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableWorldPawnIndex;

  /// <inheritdoc />
  public override CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) =>
    compat.ResolveSupersede(compat.SoyuzActive, "Soyuz");

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    Type target = typeof(QuestManager);
    Type patch = typeof(WorldPawnIndexModule);
    int count = 0;

    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(QuestManager.IsReservedByAnyQuest),
      new[] { typeof(Pawn) }, patch,
      prefix: nameof(PrefixIsReservedByAnyQuest),
      postfix: nameof(PostfixIsReservedByAnyQuest));

    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(QuestManager.Add), new[] { typeof(Quest) },
      patch, postfix: nameof(Invalidate));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(QuestManager.Remove), new[] { typeof(Quest) },
      patch, postfix: nameof(Invalidate));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(QuestManager.Notify_PawnDiscarded),
      new[] { typeof(Pawn) }, patch, postfix: nameof(Invalidate));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(QuestManager.Notify_FactionRemoved),
      new[] { typeof(Faction) }, patch, postfix: nameof(Invalidate));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(QuestManager.ExposeData), Type.EmptyTypes,
      patch, postfix: nameof(Invalidate));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public override void OnWorldOrMapReset() {
    QuestVersion.Advance();
    ManagerCaches.Clear();
  }

  private static void Invalidate() {
    QuestVersion.Advance();
  }

  private static bool PrefixIsReservedByAnyQuest(
    QuestManager __instance,
    Pawn p,
    ref bool __result,
    ref LookupState __state) {
    if (!_active || p == null || __instance == null ||
        p.thingIDNumber < 0) {
      __state = default;
      return true;
    }

    ShardedVersionedCache<int, bool> cache = ManagerCaches.GetValue(
      __instance,
      static _ => new ShardedVersionedCache<int, bool>(
        shardCount: 16, totalCapacity: MaxCachedEntries));
    int pawnId = p.thingIDNumber;
    long ver = QuestVersion.Current;
    int tick = Find.TickManager?.TicksGame ?? 0;

    if (cache.TryGet(pawnId, ver, tick, SafetyTtlTicks, out bool cached)) {
      __result = cached;
      __state = default;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }

    __state = new LookupState(true, cache, pawnId, ver, tick);
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }

  private static void PostfixIsReservedByAnyQuest(
    bool __result,
    LookupState __state) {
    if (!__state.Track || __state.Cache == null) {
      return;
    }
    if (__state.Version != QuestVersion.Current) {
      return;
    }
    __state.Cache.Set(
      __state.PawnId, __result, __state.Version, __state.Tick);
  }
}
