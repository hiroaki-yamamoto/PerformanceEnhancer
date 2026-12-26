using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Settings;
using RimWorld;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// OPT-TPS-03a: Replaces <c>SituationalThoughtHandler.AppendMoodThoughts</c>
/// (by <see cref="ThoughtDef"/>) with a direct indexed loop over
/// <c>cachedThoughts</c> to avoid enumerator overhead when appending active
/// mood thoughts.
/// </summary>
public sealed class ThoughtIndexModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-03a";

  private static AccessTools.FieldRef<SituationalThoughtHandler,
    List<Thought_Situational>>? _cachedThoughtsRef;
  private static volatile bool _active;

  /// <summary>Initializes the OPT-TPS-03a module descriptor.</summary>
  public ThoughtIndexModule()
    : base(ModuleId, nameof(OptimizationSettings.EnableThoughtCache)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableThoughtCache;

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _cachedThoughtsRef = AccessTools.FieldRefAccess<SituationalThoughtHandler,
      List<Thought_Situational>>("cachedThoughts");

    int count = HarmonyPatchHelper.PatchRequired(
      harmony,
      typeof(SituationalThoughtHandler),
      nameof(SituationalThoughtHandler.AppendMoodThoughts),
      new[] { typeof(ThoughtDef), typeof(List<Thought>) },
      typeof(ThoughtIndexModule),
      prefix: nameof(PrefixAppendMoodThoughtsByDef));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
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
    bool foundAny = false;
    for (int i = 0; i < count; i++) {
      Thought_Situational t = cached[i];
      if (t.def == def && t.Active) {
        t.RecalculateState();
        if (t.Active) {
          foundAny = true;
          thoughts.Add(t);
        }
      }
    }
    if (foundAny) {
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    // Preserve vanilla TryCreateThought(def) when no active cached thought
    // matched (or when RecalculateState deactivated all matches).
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }
}

/// <summary>
/// OPT-TPS-03b: Replaces LINQ allocations in
/// <see cref="ThoughtWorker_MyChildEnslaved"/> with a zero-allocation
/// indexed loop over direct pawn relations.
/// </summary>
public sealed class ColonyAggregateCacheModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-03b";

  private static volatile bool _active;

  /// <summary>Initializes the OPT-TPS-03b module descriptor.</summary>
  public ColonyAggregateCacheModule()
    : base(
      ModuleId,
      nameof(OptimizationSettings.EnableColonyAggregateCache)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableColonyAggregateCache;

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    int count = HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(ThoughtWorker_MyChildEnslaved),
      "ChildrenEnslavedCount",
      new[] { typeof(Pawn) },
      typeof(ColonyAggregateCacheModule),
      prefix: nameof(PrefixChildrenEnslavedCount));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  private static bool PrefixChildrenEnslavedCount(
    Pawn parent,
    ref int __result) {
    if (!_active || parent?.relations == null) {
      return true;
    }
    List<DirectPawnRelation> rels = parent.relations.DirectRelations;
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
public sealed class StyleDominanceCacheModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-03c";

  [ThreadStatic]
  private static Dictionary<BuildableDef, float>? _floorStatCache;

  [ThreadStatic]
  private static int _scanDepth;

  private static volatile bool _active;

  /// <summary>Initializes the OPT-TPS-03c module descriptor.</summary>
  public StyleDominanceCacheModule()
    : base(
      ModuleId,
      nameof(OptimizationSettings.EnableStyleDominanceCache)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableStyleDominanceCache;

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    int count = HarmonyPatchHelper.PatchRequired(
      harmony,
      typeof(IdeoUtility),
      nameof(IdeoUtility.GetStyleDominanceFromCellsCenteredOn),
      new[] {
        typeof(IntVec3),
        typeof(IntVec3),
        typeof(Map),
        typeof(Ideo)
      },
      typeof(StyleDominanceCacheModule),
      prefix: nameof(PrefixClearScanCache),
      transpiler: nameof(TranspileFloorStatCalls),
      finalizer: nameof(FinalizerClearScanCache));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public override void OnWorldOrMapReset() {
    if (_scanDepth == 0) {
      _floorStatCache?.Clear();
    }
  }

  private static void PrefixClearScanCache() {
    if (_scanDepth++ == 0) {
      Dictionary<BuildableDef, float> cache =
        _floorStatCache ??= new Dictionary<BuildableDef, float>(32);
      cache.Clear();
    }
  }

  private static void FinalizerClearScanCache() {
    if (_scanDepth > 0 && --_scanDepth == 0) {
      _floorStatCache?.Clear();
    }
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
    MethodInfo original = HarmonyPatchHelper.RequireMethod(
      typeof(StatExtension),
      nameof(StatExtension.GetStatValueAbstract),
      new[] { typeof(BuildableDef), typeof(StatDef), typeof(ThingDef) });
    MethodInfo replacement = HarmonyPatchHelper.RequireMethod(
      typeof(StyleDominanceCacheModule),
      nameof(GetCachedStyleDominanceStat));

    foreach (CodeInstruction instr in instructions) {
      if (instr.Calls(original)) {
        yield return new CodeInstruction(OpCodes.Call, replacement) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
  }
}
