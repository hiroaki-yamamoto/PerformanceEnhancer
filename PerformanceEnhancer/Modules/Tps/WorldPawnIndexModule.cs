using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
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
public sealed class WorldPawnIndexModule : IPatchModule {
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
  }

  private readonly record struct LookupState(
    CacheEpoch? Epoch,
    Pawn? Pawn);

  private static readonly GenerationCounter QuestVersion = new();
  private static CacheEpoch? _epoch;
  private static bool _active;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableWorldPawnIndex);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableWorldPawnIndex;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) =>
    compat.ResolveSupersede(compat.SoyuzActive, "Soyuz");

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    int count = 0;

    MethodInfo isReserved = AccessTools.Method(
      typeof(QuestManager),
      nameof(QuestManager.IsReservedByAnyQuest),
      new[] { typeof(Pawn) })
      ?? throw new MissingMethodException(
        nameof(QuestManager), nameof(QuestManager.IsReservedByAnyQuest));

    harmony.Patch(
      isReserved,
      prefix: new HarmonyMethod(
        typeof(WorldPawnIndexModule), nameof(PrefixIsReservedByAnyQuest)),
      postfix: new HarmonyMethod(
        typeof(WorldPawnIndexModule), nameof(PostfixIsReservedByAnyQuest)));
    count++;

    count += Postfix(
      harmony, typeof(QuestManager), nameof(QuestManager.Add),
      new[] { typeof(Quest) });
    count += Postfix(
      harmony, typeof(QuestManager), nameof(QuestManager.Remove),
      new[] { typeof(Quest) });
    count += Postfix(
      harmony, typeof(QuestManager),
      nameof(QuestManager.Notify_PawnDiscarded),
      new[] { typeof(Pawn) });
    count += Postfix(
      harmony, typeof(QuestManager),
      nameof(QuestManager.Notify_FactionRemoved),
      new[] { typeof(Faction) });
    count += Postfix(
      harmony, typeof(QuestManager), nameof(QuestManager.ExposeData),
      Type.EmptyTypes);

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    Volatile.Write(ref _epoch, null);
    QuestVersion.Advance();
  }

  private static int Postfix(
    Harmony harmony,
    Type type,
    string name,
    Type[] args) {
    MethodInfo? method = AccessTools.Method(type, name, args);
    if (method == null) {
      throw new MissingMethodException(type.FullName, name);
    }
    harmony.Patch(
      method,
      postfix: new HarmonyMethod(
        typeof(WorldPawnIndexModule), nameof(Invalidate)));
    return 1;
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
      Interlocked.CompareExchange(ref _epoch, next, epoch);
      epoch = next;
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
    if (epoch.Results.Count >= MaxCachedEntries) {
      epoch.Results.Clear();
    }
    epoch.Results[__state.Pawn] = __result;
  }
}
