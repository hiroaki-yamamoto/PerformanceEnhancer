using System.Collections.Concurrent;
using HarmonyLib;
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
/// quest-state generation (plus bounded safety TTL) so world-pawn ticks
/// resolve quest reservations in O(1) with zero false negatives or
/// positives. Supersedes Missile Girl's heuristic Soyuz mothballing.
/// </summary>
public sealed class WorldPawnIndexModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-04";

  private const int SafetyTtlTicks = 250;
  private const int MaxCachedEntries = 4096;

  private sealed class CacheEpoch(
    QuestManager manager,
    long version,
    int startTick) {
    public readonly QuestManager Manager = manager;
    public readonly long Version = version;
    public readonly int StartTick = startTick;
    public readonly ConcurrentDictionary<Pawn, bool> Results = new();
    public int ApproxCount;
  }

  private readonly record struct LookupState(
    CacheEpoch? Epoch,
    Pawn? Pawn);

  private static readonly GenerationCounter QuestVersion = new();
  private static CacheEpoch? _epoch;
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
    Volatile.Write(ref _epoch, null);
    QuestVersion.Advance();
  }

  private static void Invalidate() {
    QuestVersion.Advance();
  }

  private static bool PrefixIsReservedByAnyQuest(
    QuestManager __instance,
    Pawn p,
    ref bool __result,
    ref LookupState __state) {
    if (!_active || p == null || __instance == null) {
      __state = default;
      return true;
    }

    int tick = Find.TickManager?.TicksGame ?? 0;
    long ver = QuestVersion.Current;
    CacheEpoch? epoch = Volatile.Read(ref _epoch);

    if (epoch == null ||
        !ReferenceEquals(epoch.Manager, __instance) ||
        epoch.Version != ver ||
        (uint)(tick - epoch.StartTick) > SafetyTtlTicks) {
      var next = new CacheEpoch(__instance, ver, tick);
      CacheEpoch? previous = Interlocked.CompareExchange(
        ref _epoch, next, epoch);
      epoch = ReferenceEquals(previous, epoch) ? next : previous ?? next;
    } else if (epoch.Results.TryGetValue(p, out bool cached)) {
      __result = cached;
      __state = default;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }

    __state = new LookupState(epoch, p);
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }

  private static void PostfixIsReservedByAnyQuest(
    bool __result,
    LookupState __state) {
    CacheEpoch? epoch = __state.Epoch;
    if (epoch == null || __state.Pawn == null) {
      return;
    }
    if (epoch.Version != QuestVersion.Current) {
      return;
    }
    if (Volatile.Read(ref epoch.ApproxCount) >= MaxCachedEntries) {
      epoch.Results.Clear();
      Volatile.Write(ref epoch.ApproxCount, 0);
    }
    if (epoch.Results.TryAdd(__state.Pawn, __result)) {
      Interlocked.Increment(ref epoch.ApproxCount);
    } else {
      epoch.Results[__state.Pawn] = __result;
    }
  }
}
