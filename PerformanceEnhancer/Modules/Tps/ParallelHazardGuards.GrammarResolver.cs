using System.Collections.Frozen;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using Verse;
using Verse.Grammar;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Lock-free thread-local isolation for
/// <see cref="Verse.Grammar.GrammarResolver"/> mutable static state and
/// wait-free cached reads with single-publication cold initialization for
/// <see cref="RulePackDef"/> / <see cref="RulePack"/> rule lists.
/// </summary>
internal static partial class ParallelHazardGuards {
  // Immutable-after-ApplyAll maps for lock-free Harmony transpilation.
  private static FrozenDictionary<FieldInfo, MethodInfo>
    _grammarResolverLoadMap = FrozenDictionary<FieldInfo, MethodInfo>.Empty;
  private static FrozenDictionary<FieldInfo, MethodInfo>
    _grammarResolverStoreMap = FrozenDictionary<FieldInfo, MethodInfo>.Empty;
  private static Action? _clearWorkerGrammarResolver;

  // Cold-path leaf lock protecting first-time lazy RulePackDef / RulePack
  // cache population only. Cached reads use Volatile.Read without locking.
  private static readonly Lock RulePackCacheLock = new();

  private static AccessTools.FieldRef<RulePackDef, List<Rule>?>?
    _rulePackDefCachedRulesRef;
  private static AccessTools.FieldRef<RulePackDef, List<Rule>?>?
    _rulePackDefCachedUntranslatedRulesRef;
  private static AccessTools.FieldRef<RulePackDef, RulePack?>?
    _rulePackDefRulePackRef;
  private static AccessTools.FieldRef<RulePack, List<Rule>?>?
    _rulePackRulesResolvedRef;
  private static AccessTools.FieldRef<RulePack, List<Rule>?>?
    _rulePackUntranslatedRulesResolvedRef;
  private static AccessTools.FieldRef<RulePack, List<Rule>>?
    _rulePackRulesRawRef;
  private static AccessTools.FieldRef<RulePack, List<string>>?
    _rulePackRulesStringsRef;
  private static AccessTools.FieldRef<RulePack, List<string>>?
    _rulePackRulesFilesRef;
  private static AccessTools.FieldRef<RulePack, List<Rule>>?
    _rulePackUntranslatedRulesRawRef;
  private static AccessTools.FieldRef<RulePack, List<string>>?
    _rulePackUntranslatedRulesStringsRef;
  private static AccessTools.FieldRef<RulePack, List<string>>?
    _rulePackUntranslatedRulesFilesRef;
  private static Func<List<Rule>, List<string>, List<string>, List<Rule>>?
    _rulePackGetRulesResolved;

  /// <summary>
  /// Isolates <see cref="GrammarResolver"/> mutable statics per worker
  /// thread and guards lazy <see cref="RulePackDef"/> /
  /// <see cref="RulePack"/> cache initialization.
  /// </summary>
  private static int PatchGrammarResolverSafety(Harmony harmony) {
    int count = PatchGrammarResolverTls(harmony);
    count += PatchRulePackLazyCaches(harmony);
    return count;
  }

  /// <summary>
  /// Clears thread-local <see cref="GrammarResolver"/> buffers owned by the
  /// calling worker thread so finished ticks retain no rule/pawn references.
  /// </summary>
  private static void ClearWorkerGrammarResolver() {
    _clearWorkerGrammarResolver?.Invoke();
  }

  private static int PatchGrammarResolverTls(Harmony harmony) {
    Type gr = typeof(GrammarResolver);
    Type? ruleEntryType = gr.GetNestedType(
      "RuleEntry", BindingFlags.NonPublic | BindingFlags.Public);
    if (ruleEntryType == null) {
      return 0;
    }

    FieldInfo? rulesField = AccessTools.Field(gr, "rules");
    FieldInfo? rulePoolField = AccessTools.Field(gr, "rulePool");
    FieldInfo? loopCountField = AccessTools.Field(gr, "loopCount");
    FieldInfo? logTraceField = AccessTools.Field(gr, "logSbTrace");
    FieldInfo? logMidField = AccessTools.Field(gr, "logSbMid");
    FieldInfo? logRulesField = AccessTools.Field(gr, "logSbRules");
    if (rulesField == null ||
        rulePoolField == null ||
        loopCountField == null ||
        logTraceField == null ||
        logMidField == null ||
        logRulesField == null) {
      return 0;
    }

    Type stateType = typeof(GrammarResolverTlsState<>)
      .MakeGenericType(ruleEntryType);
    MethodInfo? initMethod = stateType.GetMethod(
      "Initialize", BindingFlags.Static | BindingFlags.NonPublic);
    MethodInfo? clearMethod = stateType.GetMethod(
      "ClearWorkerState", BindingFlags.Static | BindingFlags.NonPublic);
    if (initMethod == null || clearMethod == null) {
      return 0;
    }

    bool initialized = (bool)(initMethod.Invoke(null, new object[] {
      rulesField,
      rulePoolField,
      loopCountField,
      logTraceField,
      logMidField,
      logRulesField
    }) ?? false);
    if (!initialized) {
      return 0;
    }

    _clearWorkerGrammarResolver = clearMethod.CreateDelegate<Action>();

    var loadMap = new Dictionary<FieldInfo, MethodInfo>(6) {
      [rulesField] = RequireStateMethod(stateType, "GetRules"),
      [rulePoolField] = RequireStateMethod(stateType, "GetRulePool"),
      [loopCountField] = RequireStateMethod(stateType, "GetLoopCount"),
      [logTraceField] = RequireStateMethod(stateType, "GetLogSbTrace"),
      [logMidField] = RequireStateMethod(stateType, "GetLogSbMid"),
      [logRulesField] = RequireStateMethod(stateType, "GetLogSbRules")
    };
    var storeMap = new Dictionary<FieldInfo, MethodInfo>(4) {
      [loopCountField] = RequireStateMethod(stateType, "SetLoopCount"),
      [logTraceField] = RequireStateMethod(stateType, "SetLogSbTrace"),
      [logMidField] = RequireStateMethod(stateType, "SetLogSbMid"),
      [logRulesField] = RequireStateMethod(stateType, "SetLogSbRules")
    };

    Volatile.Write(ref _grammarResolverLoadMap, loadMap.ToFrozenDictionary());
    Volatile.Write(
      ref _grammarResolverStoreMap, storeMap.ToFrozenDictionary());

    Type patch = typeof(ParallelHazardGuards);
    int count = 0;
    count += HarmonyPatchHelper.PatchAllOverloads(
      harmony, gr, nameof(GrammarResolver.ResolveUnsafe), patch,
      transpiler: nameof(TranspileGrammarResolverFields));
    count += HarmonyPatchHelper.PatchAllOverloads(
      harmony, gr, "AddRule", patch,
      transpiler: nameof(TranspileGrammarResolverFields));
    count += HarmonyPatchHelper.PatchAllOverloads(
      harmony, gr, "TryResolveRecursive", patch,
      transpiler: nameof(TranspileGrammarResolverFields));
    count += HarmonyPatchHelper.PatchAllOverloads(
      harmony, gr, "RandomPossiblyResolvableEntry", patch,
      transpiler: nameof(TranspileGrammarResolverFields));
    return count;
  }

  private static MethodInfo RequireStateMethod(Type stateType, string name) =>
    stateType.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)
      ?? throw new MissingMethodException(stateType.FullName, name);

  private static IEnumerable<CodeInstruction> TranspileGrammarResolverFields(
    IEnumerable<CodeInstruction> instructions) {
    FrozenDictionary<FieldInfo, MethodInfo> loadMap =
      Volatile.Read(ref _grammarResolverLoadMap);
    FrozenDictionary<FieldInfo, MethodInfo> storeMap =
      Volatile.Read(ref _grammarResolverStoreMap);

    foreach (CodeInstruction instr in instructions) {
      if (instr.opcode == OpCodes.Ldsfld &&
          instr.operand is FieldInfo loadField &&
          loadMap.TryGetValue(loadField, out MethodInfo? getter)) {
        yield return new CodeInstruction(OpCodes.Call, getter) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      if (instr.opcode == OpCodes.Stsfld &&
          instr.operand is FieldInfo storeField &&
          storeMap.TryGetValue(storeField, out MethodInfo? setter)) {
        yield return new CodeInstruction(OpCodes.Call, setter) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
  }

  // ---- Lazy RulePackDef / RulePack cache single-publication guards ----

  private static int PatchRulePackLazyCaches(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    Type rpd = typeof(RulePackDef);
    if (AccessTools.Field(rpd, "rulePack") != null) {
      _rulePackDefRulePackRef =
        AccessTools.FieldRefAccess<RulePackDef, RulePack?>("rulePack");
      if (AccessTools.Field(rpd, "cachedRules") != null) {
        _rulePackDefCachedRulesRef =
          AccessTools.FieldRefAccess<RulePackDef, List<Rule>?>("cachedRules");
        count += HarmonyPatchHelper.PatchOptional(
          harmony, rpd, "get_RulesPlusIncludes", Type.EmptyTypes, patch,
          prefix: nameof(PrefixRulePackDefRulesPlusIncludes));
      }
      if (AccessTools.Field(rpd, "cachedUntranslatedRules") != null) {
        _rulePackDefCachedUntranslatedRulesRef =
          AccessTools.FieldRefAccess<RulePackDef, List<Rule>?>(
            "cachedUntranslatedRules");
        count += HarmonyPatchHelper.PatchOptional(
          harmony, rpd, "get_UntranslatedRulesPlusIncludes", Type.EmptyTypes,
          patch,
          prefix: nameof(PrefixRulePackDefUntranslatedRulesPlusIncludes));
      }
    }

    Type rp = typeof(RulePack);
    MethodInfo? getResolved = AccessTools.Method(
      rp,
      "GetRulesResolved",
      new[] {
        typeof(List<Rule>),
        typeof(List<string>),
        typeof(List<string>)
      });
    if (getResolved != null) {
      _rulePackGetRulesResolved =
        getResolved.CreateDelegate<
          Func<List<Rule>, List<string>, List<string>, List<Rule>>>();

      if (AccessTools.Field(rp, "rulesResolved") != null &&
          AccessTools.Field(rp, "rulesRaw") != null &&
          AccessTools.Field(rp, "rulesStrings") != null &&
          AccessTools.Field(rp, "rulesFiles") != null) {
        _rulePackRulesResolvedRef =
          AccessTools.FieldRefAccess<RulePack, List<Rule>?>("rulesResolved");
        _rulePackRulesRawRef =
          AccessTools.FieldRefAccess<RulePack, List<Rule>>("rulesRaw");
        _rulePackRulesStringsRef =
          AccessTools.FieldRefAccess<RulePack, List<string>>("rulesStrings");
        _rulePackRulesFilesRef =
          AccessTools.FieldRefAccess<RulePack, List<string>>("rulesFiles");
        count += HarmonyPatchHelper.PatchOptional(
          harmony, rp, "get_Rules", Type.EmptyTypes, patch,
          prefix: nameof(PrefixRulePackRules));
      }
      if (AccessTools.Field(rp, "untranslatedRulesResolved") != null &&
          AccessTools.Field(rp, "untranslatedRulesRaw") != null &&
          AccessTools.Field(rp, "untranslatedRulesStrings") != null &&
          AccessTools.Field(rp, "untranslatedRulesFiles") != null) {
        _rulePackUntranslatedRulesResolvedRef =
          AccessTools.FieldRefAccess<RulePack, List<Rule>?>(
            "untranslatedRulesResolved");
        _rulePackUntranslatedRulesRawRef =
          AccessTools.FieldRefAccess<RulePack, List<Rule>>(
            "untranslatedRulesRaw");
        _rulePackUntranslatedRulesStringsRef =
          AccessTools.FieldRefAccess<RulePack, List<string>>(
            "untranslatedRulesStrings");
        _rulePackUntranslatedRulesFilesRef =
          AccessTools.FieldRefAccess<RulePack, List<string>>(
            "untranslatedRulesFiles");
        count += HarmonyPatchHelper.PatchOptional(
          harmony, rp, "get_UntranslatedRules", Type.EmptyTypes, patch,
          prefix: nameof(PrefixRulePackUntranslatedRules));
      }
    }

    return count;
  }

  private static bool PrefixRulePackDefRulesPlusIncludes(
    RulePackDef __instance,
    ref List<Rule> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    ref List<Rule>? slot = ref _rulePackDefCachedRulesRef!(__instance);
    List<Rule>? cached = Volatile.Read(ref slot);
    if (cached != null) {
      __result = cached;
      return false;
    }
    __result = BuildRulePackDefRules(
      __instance, ref slot, untranslated: false);
    return false;
  }

  private static bool PrefixRulePackDefUntranslatedRulesPlusIncludes(
    RulePackDef __instance,
    ref List<Rule> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    ref List<Rule>? slot =
      ref _rulePackDefCachedUntranslatedRulesRef!(__instance);
    List<Rule>? cached = Volatile.Read(ref slot);
    if (cached != null) {
      __result = cached;
      return false;
    }
    __result = BuildRulePackDefRules(__instance, ref slot, untranslated: true);
    return false;
  }

  private static List<Rule> BuildRulePackDefRules(
    RulePackDef def,
    ref List<Rule>? slot,
    bool untranslated) {
    RulePackCacheLock.Enter();
    try {
      List<Rule>? existing = Volatile.Read(ref slot);
      if (existing != null) {
        return existing;
      }
      var built = new List<Rule>();
      RulePack? pack = _rulePackDefRulePackRef!(def);
      if (pack != null) {
        built.AddRange(
          untranslated ? pack.UntranslatedRules : pack.Rules);
      }
      List<RulePackDef>? includes = def.include;
      if (includes != null) {
        for (int i = 0; i < includes.Count; i++) {
          RulePackDef inc = includes[i];
          built.AddRange(
            untranslated
              ? inc.UntranslatedRulesPlusIncludes
              : inc.RulesPlusIncludes);
        }
      }
      Volatile.Write(ref slot, built);
      return built;
    } finally {
      RulePackCacheLock.Exit();
    }
  }

  private static bool PrefixRulePackRules(
    RulePack __instance,
    ref List<Rule> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    ref List<Rule>? slot = ref _rulePackRulesResolvedRef!(__instance);
    List<Rule>? cached = Volatile.Read(ref slot);
    if (cached != null) {
      __result = cached;
      return false;
    }
    __result = BuildRulePackRules(__instance, ref slot, untranslated: false);
    return false;
  }

  private static bool PrefixRulePackUntranslatedRules(
    RulePack __instance,
    ref List<Rule> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    ref List<Rule>? slot =
      ref _rulePackUntranslatedRulesResolvedRef!(__instance);
    List<Rule>? cached = Volatile.Read(ref slot);
    if (cached != null) {
      __result = cached;
      return false;
    }
    __result = BuildRulePackRules(__instance, ref slot, untranslated: true);
    return false;
  }

  private static List<Rule> BuildRulePackRules(
    RulePack pack,
    ref List<Rule>? slot,
    bool untranslated) {
    RulePackCacheLock.Enter();
    try {
      List<Rule>? existing = Volatile.Read(ref slot);
      if (existing != null) {
        return existing;
      }
      List<Rule> built = untranslated
        ? _rulePackGetRulesResolved!(
          _rulePackUntranslatedRulesRawRef!(pack),
          _rulePackUntranslatedRulesStringsRef!(pack),
          _rulePackUntranslatedRulesFilesRef!(pack))
        : _rulePackGetRulesResolved!(
          _rulePackRulesRawRef!(pack),
          _rulePackRulesStringsRef!(pack),
          _rulePackRulesFilesRef!(pack));
      List<RulePackDef>? includes = pack.include;
      if (includes != null) {
        for (int i = 0; i < includes.Count; i++) {
          RulePackDef inc = includes[i];
          built.AddRange(
            untranslated
              ? inc.UntranslatedRulesPlusIncludes
              : inc.RulesPlusIncludes);
        }
      }
      Volatile.Write(ref slot, built);
      return built;
    } finally {
      RulePackCacheLock.Exit();
    }
  }

  /// <summary>
  /// Typed, lock-free thread-local state container for
  /// <see cref="GrammarResolver"/>'s private <c>RuleEntry</c> collections and
  /// trace/loop globals. Closed over the runtime <c>RuleEntry</c> type once
  /// during patching so hot-path calls avoid all reflection and locking.
  /// </summary>
  private static class GrammarResolverTlsState<TRuleEntry>
    where TRuleEntry : class {
    private static Dictionary<string, List<TRuleEntry>>? _vanillaRules;
    private static SimpleLinearPool<List<TRuleEntry>>? _vanillaRulePool;
    private static AccessTools.FieldRef<int>? _vanillaLoopCountRef;
    private static AccessTools.FieldRef<StringBuilder?>? _vanillaLogTraceRef;
    private static AccessTools.FieldRef<StringBuilder?>? _vanillaLogMidRef;
    private static AccessTools.FieldRef<StringBuilder?>? _vanillaLogRulesRef;

    [ThreadStatic]
    private static Dictionary<string, List<TRuleEntry>>? _workerRules;
    [ThreadStatic]
    private static SimpleLinearPool<List<TRuleEntry>>? _workerRulePool;
    [ThreadStatic]
    private static int _workerLoopCount;
    [ThreadStatic]
    private static StringBuilder? _workerLogTrace;
    [ThreadStatic]
    private static StringBuilder? _workerLogMid;
    [ThreadStatic]
    private static StringBuilder? _workerLogRules;

    internal static bool Initialize(
      FieldInfo rulesField,
      FieldInfo rulePoolField,
      FieldInfo loopCountField,
      FieldInfo logTraceField,
      FieldInfo logMidField,
      FieldInfo logRulesField) {
      if (rulesField.GetValue(null) is not
            Dictionary<string, List<TRuleEntry>> rules ||
          rulePoolField.GetValue(null) is not
            SimpleLinearPool<List<TRuleEntry>> rulePool) {
        return false;
      }
      if (loopCountField.FieldType != typeof(int) ||
          logTraceField.FieldType != typeof(StringBuilder) ||
          logMidField.FieldType != typeof(StringBuilder) ||
          logRulesField.FieldType != typeof(StringBuilder)) {
        return false;
      }

      _vanillaRules = rules;
      _vanillaRulePool = rulePool;
      _vanillaLoopCountRef =
        AccessTools.StaticFieldRefAccess<int>(loopCountField);
      _vanillaLogTraceRef =
        AccessTools.StaticFieldRefAccess<StringBuilder?>(logTraceField);
      _vanillaLogMidRef =
        AccessTools.StaticFieldRefAccess<StringBuilder?>(logMidField);
      _vanillaLogRulesRef =
        AccessTools.StaticFieldRefAccess<StringBuilder?>(logRulesField);
      return true;
    }

    internal static Dictionary<string, List<TRuleEntry>> GetRules() =>
      ParallelTickContext.IsWorkerThread
        ? (_workerRules ??= new Dictionary<string, List<TRuleEntry>>())
        : _vanillaRules!;

    internal static SimpleLinearPool<List<TRuleEntry>> GetRulePool() =>
      ParallelTickContext.IsWorkerThread
        ? (_workerRulePool ??= new SimpleLinearPool<List<TRuleEntry>>())
        : _vanillaRulePool!;

    internal static int GetLoopCount() =>
      ParallelTickContext.IsWorkerThread
        ? _workerLoopCount
        : _vanillaLoopCountRef!();

    internal static void SetLoopCount(int value) {
      if (ParallelTickContext.IsWorkerThread) {
        _workerLoopCount = value;
        return;
      }
      _vanillaLoopCountRef!() = value;
    }

    internal static StringBuilder? GetLogSbTrace() =>
      ParallelTickContext.IsWorkerThread
        ? _workerLogTrace
        : _vanillaLogTraceRef!();

    internal static void SetLogSbTrace(StringBuilder? value) {
      if (ParallelTickContext.IsWorkerThread) {
        _workerLogTrace = value;
        return;
      }
      _vanillaLogTraceRef!() = value;
    }

    internal static StringBuilder? GetLogSbMid() =>
      ParallelTickContext.IsWorkerThread
        ? _workerLogMid
        : _vanillaLogMidRef!();

    internal static void SetLogSbMid(StringBuilder? value) {
      if (ParallelTickContext.IsWorkerThread) {
        _workerLogMid = value;
        return;
      }
      _vanillaLogMidRef!() = value;
    }

    internal static StringBuilder? GetLogSbRules() =>
      ParallelTickContext.IsWorkerThread
        ? _workerLogRules
        : _vanillaLogRulesRef!();

    internal static void SetLogSbRules(StringBuilder? value) {
      if (ParallelTickContext.IsWorkerThread) {
        _workerLogRules = value;
        return;
      }
      _vanillaLogRulesRef!() = value;
    }

    internal static void ClearWorkerState() {
      Dictionary<string, List<TRuleEntry>>? rules = _workerRules;
      if (rules != null && rules.Count > 0) {
        foreach (List<TRuleEntry> list in rules.Values) {
          list.Clear();
        }
        rules.Clear();
      }
      _workerRulePool?.Clear();
      _workerLoopCount = 0;
      _workerLogTrace = null;
      _workerLogMid = null;
      _workerLogRules = null;
    }
  }
}
