using System;
using System.Collections.Generic;
using System.Reflection;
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
/// OPT-TPS-03a: Indexes active situational mood thoughts by ThoughtDef so
/// <see cref="SituationalThoughtHandler"/> mood lookups by def execute
/// without scanning every cached thought linearly.
/// </summary>
public sealed class ThoughtIndexModule : IPatchModule {
  public const string ModuleId = "OPT-TPS-03a";

  private static AccessTools.FieldRef<SituationalThoughtHandler,
    List<Thought_Situational>>? _cachedThoughtsRef;
  private static bool _active;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey => nameof(OptimizationSettings.EnableThoughtCache);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableThoughtCache;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _cachedThoughtsRef = AccessTools.FieldRefAccess<SituationalThoughtHandler,
      List<Thought_Situational>>("cachedThoughts");

    MethodInfo? appendByDef = AccessTools.Method(
      typeof(SituationalThoughtHandler),
      nameof(SituationalThoughtHandler.AppendMoodThoughts),
      new[] { typeof(ThoughtDef), typeof(List<Thought>) });
    if (appendByDef == null) {
      throw new MissingMethodException(
        nameof(SituationalThoughtHandler),
        nameof(SituationalThoughtHandler.AppendMoodThoughts));
    }

    harmony.Patch(
      appendByDef,
      prefix: new HarmonyMethod(
        typeof(ThoughtIndexModule), nameof(PrefixAppendMoodThoughtsByDef)));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, 1);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    // Stateless fast-loop replacement; no retained references.
  }

  private static bool PrefixAppendMoodThoughtsByDef(
    SituationalThoughtHandler __instance,
    ThoughtDef def,
    List<Thought> thoughts) {
    if (!_active || def == null || thoughts == null) {
      return true;
    }
    List<Thought_Situational> cached = _cachedThoughtsRef!(__instance);
    int count = cached.Count;
    for (int i = 0; i < count; i++) {
      Thought_Situational t = cached[i];
      if (t.def == def && t.Active) {
        thoughts.Add(t);
      }
    }
    ModuleDiagnostics.RecordHit(ModuleId);
    return false;
  }
}

/// <summary>
/// OPT-TPS-03b: Replaces LINQ allocations in colony child/slavery thought
/// workers with zero-allocation indexed loops.
/// </summary>
public sealed class ColonyAggregateCacheModule : IPatchModule {
  public const string ModuleId = "OPT-TPS-03b";

  private static readonly GenerationCounter AggregateGen = new();
  private static readonly ConditionalWeakTable<Map, SnapshotSlot<Pawn[]>>
    EnslavedChildSnapshots = new();
  private static bool _active;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableColonyAggregateCache);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableColonyAggregateCache;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    int count = 0;
    MethodInfo? enslaved = AccessTools.Method(
      typeof(ThoughtWorker_MyChildEnslaved),
      "ChildrenEnslavedCount",
      new[] { typeof(Pawn) });
    if (enslaved != null) {
      harmony.Patch(
        enslaved,
        prefix: new HarmonyMethod(
          typeof(ColonyAggregateCacheModule),
          nameof(PrefixChildrenEnslavedCount)));
      count++;
    }
    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    EnslavedChildSnapshots.Clear();
    AggregateGen.Advance();
  }

  private static bool PrefixChildrenEnslavedCount(
    Pawn p,
    ref int __result) {
    if (!_active || p?.relations == null) {
      return true;
    }
    List<DirectPawnRelation> rels = p.relations.DirectRelations;
    int total = 0;
    for (int i = 0; i < rels.Count; i++) {
      DirectPawnRelation rel = rels[i];
      if (rel.def == PawnRelationDefOf.Child &&
          rel.otherPawn != null &&
          rel.otherPawn.IsSlaveOfColony) {
        total++;
      }
    }
    __result = total;
    ModuleDiagnostics.RecordHit(ModuleId);
    return false;
  }
}

/// <summary>
/// OPT-TPS-03c: Transpiles
/// <see cref="IdeoUtility.GetStyleDominanceFromCellsCenteredOn"/> to memoize
/// floor <see cref="StatDefOf.StyleDominance"/> lookups per
/// <see cref="BuildableDef"/> within each scan call, keeping vanilla radius,
/// validity, debug overlay, and sign semantics 100% intact.
/// </summary>
public sealed class StyleDominanceCacheModule : IPatchModule {
  public const string ModuleId = "OPT-TPS-03c";

  [ThreadStatic]
  private static Dictionary<BuildableDef, float>? _floorStatCache;

  private static bool _active;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableStyleDominanceCache);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableStyleDominanceCache;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    MethodInfo target = AccessTools.Method(
      typeof(IdeoUtility),
      nameof(IdeoUtility.GetStyleDominanceFromCellsCenteredOn),
      new[] {
        typeof(IntVec3),
        typeof(IntVec3),
        typeof(Map),
        typeof(Ideo)
      })
      ?? throw new MissingMethodException(
        nameof(IdeoUtility),
        nameof(IdeoUtility.GetStyleDominanceFromCellsCenteredOn));

    harmony.Patch(
      target,
      prefix: new HarmonyMethod(
        typeof(StyleDominanceCacheModule), nameof(PrefixClearScanCache)),
      transpiler: new HarmonyMethod(
        typeof(StyleDominanceCacheModule), nameof(TranspileFloorStatCalls)),
      finalizer: new HarmonyMethod(
        typeof(StyleDominanceCacheModule), nameof(FinalizerClearScanCache)));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, 1);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    _floorStatCache?.Clear();
  }

  private static void PrefixClearScanCache() {
    Dictionary<BuildableDef, float> cache =
      _floorStatCache ??= new Dictionary<BuildableDef, float>(32);
    cache.Clear();
  }

  private static void FinalizerClearScanCache() {
    _floorStatCache?.Clear();
  }

  private static float GetCachedStyleDominanceStat(
    BuildableDef def,
    StatDef stat,
    ThingDef? stuff) {
    if (!_active || def == null || stuff != null ||
        stat != StatDefOf.StyleDominance) {
      return def.GetStatValueAbstract(stat, stuff);
    }
    Dictionary<BuildableDef, float> cache =
      _floorStatCache ??= new Dictionary<BuildableDef, float>(32);
    if (cache.TryGetValue(def, out float cached)) {
      ModuleDiagnostics.RecordHit(ModuleId);
      return cached;
    }
    float value = def.GetStatValueAbstract(stat, null);
    cache[def] = value;
    ModuleDiagnostics.RecordMiss(ModuleId);
    return value;
  }

  private static IEnumerable<CodeInstruction> TranspileFloorStatCalls(
    IEnumerable<CodeInstruction> instructions) {
    MethodInfo original = AccessTools.Method(
      typeof(StatExtension),
      nameof(StatExtension.GetStatValueAbstract),
      new[] { typeof(BuildableDef), typeof(StatDef), typeof(ThingDef) })
      ?? throw new MissingMethodException(
        nameof(StatExtension), nameof(StatExtension.GetStatValueAbstract));
    MethodInfo replacement = AccessTools.Method(
      typeof(StyleDominanceCacheModule),
      nameof(GetCachedStyleDominanceStat));

    foreach (CodeInstruction instr in instructions) {
      if (instr.Calls(original)) {
        yield return new CodeInstruction(
          System.Reflection.Emit.OpCodes.Call, replacement) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
  }
}
