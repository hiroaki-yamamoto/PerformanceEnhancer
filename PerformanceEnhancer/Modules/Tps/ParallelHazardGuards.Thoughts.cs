using System.Collections;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using RimWorld;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Thread-safety guards for <see cref="MemoryThoughtHandler"/>,
/// <see cref="SituationalThoughtHandler"/>, and <see cref="ThoughtHandler"/>.
///
/// Concurrency design (strict 3-level lock DAG, zero AB-BA possibility):
/// - <see cref="SituationalThoughtHandler"/>:
///   - Each handler owns a <see cref="SituationalThoughtCoordinator{T}"/>
///     whose <c>Gate</c> is a pure Level 3 leaf lock (never invokes
///     <see cref="ThoughtWorker"/>, <see cref="Precept"/>,
///     <see cref="MemoryThoughtHandler"/>, or Level 1/2 locks).
///   - <c>Notify_SituationalThoughtsDirty</c> is wait-free (bumps dirty
///     generations, sets pending-clear flags, drops mood snapshot; tries
///     <c>TryEnterGate</c> or defers list clear to <c>CommitQueue</c>).
///   - <c>AppendMoodThoughts(List&lt;Thought&gt;)</c> serves an immutable
///     active-thought snapshot lock-free via <see cref="Volatile.Read{T}"/>.
///   - <c>UpdateAllMoodThoughts</c>,
///     <c>AppendMoodThoughts(ThoughtDef, List&lt;Thought&gt;)</c>, and
///     <c>AppendSocialThoughts</c> / <c>CheckRecalculateSocialThoughts</c>
///     evaluate <see cref="ThoughtWorker"/> and <see cref="Precept"/> logic
///     optimistically outside ALL locks, commit under the leaf <c>Gate</c>
///     only when generations still match, and invoke
///     <c>Notify_BecameActive</c> / <c>Notify_BecameInactive</c> after
///     releasing the gate.
///   - <c>RemoveExpiredThoughtsFromCache</c> runs under the leaf <c>Gate</c>
///     only (no <c>SimulationLock</c>).
/// - <see cref="MemoryThoughtHandler"/>:
///   - <c>memories</c> uses copy-on-write (COW) <see cref="List{T}"/>
///     replacement synchronized by a per-handler pure Level 3 leaf lock
///     (<c>MemoryLocks</c>).
///   - Readers (<c>get_Memories</c>, query helpers, and
///     <see cref="ThoughtHandler"/> mood/social collectors) are wait-free
///     single-snapshot reads via <see cref="Volatile.Read{T}"/>.
///   - <c>RemoveMemory</c>, <c>RemoveExpiredMemories</c>, and all
///     <c>RemoveMemories*</c> / <c>Notify_PawnDiscarded</c> methods perform
///     lock-free snapshot scans (zero locks on miss) and single O(N) COW
///     rebuilds under the leaf <c>MemoryLock</c>; predicates and
///     <c>nextThought</c> follow-ups execute outside the lock.
///   - <c>TryGainMemoryFast</c> and <c>TryGainMemory(ThoughtDef,...)</c>
///     avoid redundant outer <c>SimulationLock</c> wrappers; only
///     <c>TryGainMemory(Thought_Memory, Pawn)</c> retains Level 1
///     <c>SimulationLock</c> (strict Level 1 -&gt; Level 3 <c>MemLock</c>)
///     so arbitrary virtual overrides cannot deadlock.
/// </summary>
internal static partial class ParallelHazardGuards {
  private const int ThoughtInactiveStageIndex = -1;
  private const int SocialRecalcIntervalTicks = 100;
  private const int SocialExpireAfterTicks = 300;
  private const int MaxThoughtOptimisticAttempts = 2;

  private readonly struct ThoughtEval {
    public readonly Thought_Situational Thought;
    public readonly ThoughtState State;

    public ThoughtEval(Thought_Situational thought, ThoughtState state) {
      Thought = thought;
      State = state;
    }
  }

  private readonly struct SocialThoughtEval {
    public readonly Thought_SituationalSocial Thought;
    public readonly ThoughtState State;

    public SocialThoughtEval(
      Thought_SituationalSocial thought,
      ThoughtState state) {
      Thought = thought;
      State = state;
    }
  }

  private readonly struct ThoughtTransition {
    public readonly Thought_Situational Thought;
    public readonly bool BecameActive;

    public ThoughtTransition(
      Thought_Situational thought,
      bool becameActive) {
      Thought = thought;
      BecameActive = becameActive;
    }
  }

  // Per-handler pure Level 3 leaf synchronization state.
  private static readonly ConditionalWeakTable<
    SituationalThoughtHandler,
    SituationalThoughtCoordinator<Thought_Situational>>
    SituationalCoordinators = new();

  private static readonly ConditionalWeakTable<MemoryThoughtHandler, Lock>
    MemoryLocks = new();

  // MemoryThoughtHandler bindings.
  private static FieldInfo? _memMemoriesField;
  private static AccessTools.FieldRef<
    MemoryThoughtHandler, List<Thought_Memory>>? _memMemoriesRef;
  private static Action<MemoryThoughtHandler>? _memRemoveExpired;
  private static MethodInfo? _listMemoryAddMethod;
  private static MethodInfo? _listMemoryRemoveMethod;
  private static int _memAddPatched;
  private static int _memRemovePatched;
  private static bool _memoryCowFastPath;

  // SituationalThoughtHandler bindings.
  private static AccessTools.FieldRef<
    SituationalThoughtHandler, List<Thought_Situational>>? _sitCachedRef;
  private static AccessTools.FieldRef<
    SituationalThoughtHandler, bool>? _sitDirtyRef;
  private static AccessTools.FieldRef<
    Thought_Situational, int>? _sitCurStageIndexRef;
  private static AccessTools.FieldRef<
    Thought_Situational, string?>? _sitReasonRef;

  private static Func<Thought_Situational, ThoughtState>? _sitCurrentState;
  private static Action<Thought_Situational>? _sitNotifyBecameActive;
  private static Action<Thought_Situational>? _sitNotifyBecameInactive;

  // Typed DynamicMethod accessors for private CachedSocialThoughts & dict.
  private static Func<SituationalThoughtHandler, IDictionary>?
    _sitGetSocialDict;
  private static Action<SituationalThoughtHandler, int>?
    _sitRemoveExpiredSocial;
  private static Func<object>? _socialEntryCtor;
  private static Func<object, List<Thought_SituationalSocial>>?
    _socialEntryThoughts;
  private static Func<object, List<Thought_SituationalSocial>>?
    _socialEntryActiveThoughts;
  private static Func<object, int>? _socialEntryGetLastRecalc;
  private static Action<object, int>? _socialEntrySetLastRecalc;
  private static Action<object, int>? _socialEntrySetLastQuery;

  private static bool _sitMoodFastPath;
  private static bool _sitSocialFastPath;

  // Per-worker reusable list for non-recursive social key/def tracking.
  [ThreadStatic]
  private static HashSet<ThoughtDef>? _workerSeenThoughtDefs;

  private static void ClearThoughtCaches() {
    SituationalCoordinators.Clear();
    MemoryLocks.Clear();
  }

  private static void ClearWorkerThoughtBuffers() {
    HashSet<ThoughtDef>? seen = _workerSeenThoughtDefs;
    if (seen != null && seen.Count > 0) {
      seen.Clear();
    }
  }

  private static void PreloadThoughtDefs() {
    // ThoughtDef.Worker lazily allocates workerInt before assigning .def,
    // and IsMemory lazily writes isMemoryCached. Preloading on the main
    // thread avoids first-tick initialization races on worker threads.
    List<ThoughtDef> thoughtDefs =
      DefDatabase<ThoughtDef>.AllDefsListForReading;
    for (int i = 0; i < thoughtDefs.Count; i++) {
      ThoughtDef def = thoughtDefs[i];
      if (def == null) {
        continue;
      }
      _ = def.IsMemory;
      _ = def.ThoughtClass;
      if (def.workerClass != null) {
        _ = def.Worker;
      }
    }
  }

  private static int PatchThoughtConcurrentSafety(Harmony harmony) {
    _memAddPatched = 0;
    _memRemovePatched = 0;
    _memoryCowFastPath = false;
    _sitMoodFastPath = false;
    _sitSocialFastPath = false;

    int count = 0;
    count += PatchSituationalThoughtSafety(harmony);
    count += PatchMemoryThoughtSafety(harmony);
    return count;
  }

  // ---- SituationalThoughtHandler setup ----

  private static int PatchSituationalThoughtSafety(Harmony harmony) {
    Type sit = typeof(SituationalThoughtHandler);
    bool moodBound = TryBindSituationalMoodFields(sit);
    bool socialBound = moodBound && TryBindSituationalSocialFields(sit);

    MethodInfo? appendAll = AccessTools.Method(
      sit, nameof(SituationalThoughtHandler.AppendMoodThoughts),
      new[] { typeof(List<Thought>) });
    MethodInfo? appendDef = AccessTools.Method(
      sit, nameof(SituationalThoughtHandler.AppendMoodThoughts),
      new[] { typeof(ThoughtDef), typeof(List<Thought>) });
    MethodInfo? updateAll = AccessTools.Method(
      sit, "UpdateAllMoodThoughts", Type.EmptyTypes);
    MethodInfo? notifyDirty = AccessTools.Method(
      sit, nameof(SituationalThoughtHandler.Notify_SituationalThoughtsDirty),
      Type.EmptyTypes);

    MethodInfo? appendSocial = AccessTools.Method(
      sit, nameof(SituationalThoughtHandler.AppendSocialThoughts),
      new[] { typeof(Pawn), typeof(List<ISocialThought>) });
    MethodInfo? checkSocial = AccessTools.Method(
      sit, "CheckRecalculateSocialThoughts", new[] { typeof(Pawn) });
    MethodInfo? removeExpiredSocial = AccessTools.Method(
      sit, "RemoveExpiredThoughtsFromCache", Type.EmptyTypes);

    // Note: ThoughtIndexModule (OPT-TPS-03a) is our own mod's patch on
    // AppendMoodThoughts(ThoughtDef, List<Thought>), so only check foreign
    // patches from other mods.
    _sitMoodFastPath = moodBound &&
      appendAll != null && !HarmonyPatchHelper.HasForeignPatches(appendAll) &&
      appendDef != null && !HarmonyPatchHelper.HasForeignPatches(appendDef) &&
      updateAll != null && !HarmonyPatchHelper.HasForeignPatches(updateAll) &&
      notifyDirty != null &&
      !HarmonyPatchHelper.HasForeignPatches(notifyDirty);

    _sitSocialFastPath = socialBound &&
      _sitMoodFastPath &&
      appendSocial != null &&
      !HarmonyPatchHelper.HasForeignPatches(appendSocial) &&
      checkSocial != null &&
      !HarmonyPatchHelper.HasForeignPatches(checkSocial) &&
      removeExpiredSocial != null &&
      !HarmonyPatchHelper.HasForeignPatches(removeExpiredSocial);

    int count = 0;

    if (_sitMoodFastPath) {
      count += HarmonyPatchHelper.PatchOptional(
        harmony, sit, nameof(SituationalThoughtHandler.AppendMoodThoughts),
        new[] { typeof(List<Thought>) }, typeof(ParallelHazardGuards),
        prefix: nameof(PrefixAppendMoodThoughtsAll),
        prefixPriority: Priority.First);
      count += HarmonyPatchHelper.PatchOptional(
        harmony, sit, nameof(SituationalThoughtHandler.AppendMoodThoughts),
        new[] { typeof(ThoughtDef), typeof(List<Thought>) },
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixAppendMoodThoughtsByDefOptimistic),
        prefixPriority: Priority.First);
      count += HarmonyPatchHelper.PatchOptional(
        harmony, sit, "UpdateAllMoodThoughts", Type.EmptyTypes,
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixUpdateAllMoodThoughts),
        prefixPriority: Priority.First);
      count += HarmonyPatchHelper.PatchOptional(
        harmony, sit,
        nameof(SituationalThoughtHandler.Notify_SituationalThoughtsDirty),
        Type.EmptyTypes, typeof(ParallelHazardGuards),
        prefix: nameof(PrefixNotifySituationalThoughtsDirty),
        prefixPriority: Priority.First);
    } else {
      count += PatchWrappedSimulationLock(
        harmony, sit, nameof(SituationalThoughtHandler.AppendMoodThoughts),
        new[] { typeof(List<Thought>) });
      count += PatchWrappedSimulationLock(
        harmony, sit, nameof(SituationalThoughtHandler.AppendMoodThoughts),
        new[] { typeof(ThoughtDef), typeof(List<Thought>) });
      count += PatchWrappedSimulationLock(
        harmony, sit, "UpdateAllMoodThoughts", Type.EmptyTypes);
      count += PatchWrappedSimulationLock(
        harmony, sit,
        nameof(SituationalThoughtHandler.Notify_SituationalThoughtsDirty),
        Type.EmptyTypes);
    }

    if (_sitSocialFastPath) {
      count += HarmonyPatchHelper.PatchOptional(
        harmony, sit, nameof(SituationalThoughtHandler.AppendSocialThoughts),
        new[] { typeof(Pawn), typeof(List<ISocialThought>) },
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixAppendSocialThoughts),
        prefixPriority: Priority.First);
      count += HarmonyPatchHelper.PatchOptional(
        harmony, sit, "CheckRecalculateSocialThoughts",
        new[] { typeof(Pawn) }, typeof(ParallelHazardGuards),
        prefix: nameof(PrefixCheckRecalculateSocialThoughts),
        prefixPriority: Priority.First);
      count += HarmonyPatchHelper.PatchOptional(
        harmony, sit, "RemoveExpiredThoughtsFromCache", Type.EmptyTypes,
        typeof(ParallelHazardGuards),
        prefix: nameof(PrefixRemoveExpiredSocialThoughts),
        prefixPriority: Priority.First);
    } else {
      count += PatchWrappedSimulationLock(
        harmony, sit, nameof(SituationalThoughtHandler.AppendSocialThoughts),
        new[] { typeof(Pawn), typeof(List<ISocialThought>) });
      count += PatchWrappedSimulationLock(
        harmony, sit, "CheckRecalculateSocialThoughts",
        new[] { typeof(Pawn) });
      count += PatchWrappedSimulationLock(
        harmony, sit, "RemoveExpiredThoughtsFromCache", Type.EmptyTypes);
    }

    return count;
  }

  private static bool TryBindSituationalMoodFields(Type sit) {
    Type ts = typeof(Thought_Situational);
    if (AccessTools.Field(sit, "cachedThoughts") == null ||
        AccessTools.Field(sit, "thoughtsDirty") == null ||
        AccessTools.Field(ts, "curStageIndex") == null ||
        AccessTools.Field(ts, "reason") == null) {
      return false;
    }

    MethodInfo? curState = AccessTools.Method(
      ts, "CurrentStateInternal", Type.EmptyTypes);
    MethodInfo? becameActive = AccessTools.Method(
      ts, "Notify_BecameActive", Type.EmptyTypes);
    MethodInfo? becameInactive = AccessTools.Method(
      ts, "Notify_BecameInactive", Type.EmptyTypes);
    if (curState == null || becameActive == null || becameInactive == null) {
      return false;
    }

    _sitCachedRef = AccessTools.FieldRefAccess<
      SituationalThoughtHandler, List<Thought_Situational>>("cachedThoughts");
    _sitDirtyRef = AccessTools.FieldRefAccess<
      SituationalThoughtHandler, bool>("thoughtsDirty");
    _sitCurStageIndexRef =
      AccessTools.FieldRefAccess<Thought_Situational, int>("curStageIndex");
    _sitReasonRef =
      AccessTools.FieldRefAccess<Thought_Situational, string?>("reason");

    _sitCurrentState = EmitVirtualFunc<Thought_Situational, ThoughtState>(
      curState, "PE_ThoughtCurrentState");
    _sitNotifyBecameActive = EmitVirtualAction(
      becameActive, "PE_ThoughtBecameActive");
    _sitNotifyBecameInactive = EmitVirtualAction(
      becameInactive, "PE_ThoughtBecameInactive");
    return true;
  }

  private static bool TryBindSituationalSocialFields(Type sit) {
    FieldInfo? dictField = AccessTools.Field(sit, "cachedSocialThoughts");
    Type? entryType = AccessTools.Inner(sit, "CachedSocialThoughts");
    if (dictField == null || entryType == null) {
      return false;
    }
    ConstructorInfo? ctor = AccessTools.Constructor(
      entryType, Type.EmptyTypes);
    FieldInfo? fThoughts = AccessTools.Field(entryType, "thoughts");
    FieldInfo? fActive = AccessTools.Field(entryType, "activeThoughts");
    FieldInfo? fRecalc = AccessTools.Field(entryType, "lastRecalculationTick");
    FieldInfo? fQuery = AccessTools.Field(entryType, "lastQueryTick");
    if (ctor == null ||
        fThoughts == null ||
        fActive == null ||
        fRecalc == null ||
        fQuery == null) {
      return false;
    }

    _sitGetSocialDict =
      EmitFieldGetter<SituationalThoughtHandler, IDictionary>(
      dictField, "PE_GetSocialDict");
    _sitRemoveExpiredSocial = EmitRemoveExpiredSocialDelegate(
      dictField, fQuery, "PE_RemoveExpiredSocial");
    _socialEntryCtor = EmitCtorDelegate(ctor, "PE_SocialEntryCtor");
    _socialEntryThoughts =
      EmitBoxedFieldGetter<List<Thought_SituationalSocial>>(
        entryType, fThoughts, "PE_SocialThoughts");
    _socialEntryActiveThoughts =
      EmitBoxedFieldGetter<List<Thought_SituationalSocial>>(
        entryType, fActive, "PE_SocialActiveThoughts");
    _socialEntryGetLastRecalc = EmitBoxedFieldGetter<int>(
      entryType, fRecalc, "PE_SocialGetRecalc");
    _socialEntrySetLastRecalc = EmitBoxedFieldSetter<int>(
      entryType, fRecalc, "PE_SocialSetRecalc");
    _socialEntrySetLastQuery = EmitBoxedFieldSetter<int>(
      entryType, fQuery, "PE_SocialSetQuery");
    return true;
  }

  private static Func<TInstance, TResult> EmitVirtualFunc<TInstance, TResult>(
    MethodInfo method,
    string name) {
    var dm = new DynamicMethod(
      name,
      typeof(TResult),
      new[] { typeof(TInstance) },
      typeof(ParallelHazardGuards),
      skipVisibility: true);
    ILGenerator il = dm.GetILGenerator();
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Callvirt, method);
    il.Emit(OpCodes.Ret);
    return dm.CreateDelegate<Func<TInstance, TResult>>();
  }

  private static Action<Thought_Situational> EmitVirtualAction(
    MethodInfo method,
    string name) {
    var dm = new DynamicMethod(
      name,
      typeof(void),
      new[] { typeof(Thought_Situational) },
      typeof(ParallelHazardGuards),
      skipVisibility: true);
    ILGenerator il = dm.GetILGenerator();
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Callvirt, method);
    il.Emit(OpCodes.Ret);
    return dm.CreateDelegate<Action<Thought_Situational>>();
  }

  private static Func<TInstance, TResult> EmitFieldGetter<TInstance, TResult>(
    FieldInfo field,
    string name) {
    var dm = new DynamicMethod(
      name,
      typeof(TResult),
      new[] { typeof(TInstance) },
      typeof(ParallelHazardGuards),
      skipVisibility: true);
    ILGenerator il = dm.GetILGenerator();
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldfld, field);
    il.Emit(OpCodes.Ret);
    return dm.CreateDelegate<Func<TInstance, TResult>>();
  }

  private static Func<object> EmitCtorDelegate(
    ConstructorInfo ctor,
    string name) {
    var dm = new DynamicMethod(
      name,
      typeof(object),
      Type.EmptyTypes,
      typeof(ParallelHazardGuards),
      skipVisibility: true);
    ILGenerator il = dm.GetILGenerator();
    il.Emit(OpCodes.Newobj, ctor);
    il.Emit(OpCodes.Ret);
    return dm.CreateDelegate<Func<object>>();
  }

  private static Func<object, TField> EmitBoxedFieldGetter<TField>(
    Type ownerType,
    FieldInfo field,
    string name) {
    var dm = new DynamicMethod(
      name,
      typeof(TField),
      new[] { typeof(object) },
      typeof(ParallelHazardGuards),
      skipVisibility: true);
    ILGenerator il = dm.GetILGenerator();
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Castclass, ownerType);
    il.Emit(OpCodes.Ldfld, field);
    il.Emit(OpCodes.Ret);
    return dm.CreateDelegate<Func<object, TField>>();
  }

  private static Action<object, TField> EmitBoxedFieldSetter<TField>(
    Type ownerType,
    FieldInfo field,
    string name) {
    var dm = new DynamicMethod(
      name,
      typeof(void),
      new[] { typeof(object), typeof(TField) },
      typeof(ParallelHazardGuards),
      skipVisibility: true);
    ILGenerator il = dm.GetILGenerator();
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Castclass, ownerType);
    il.Emit(OpCodes.Ldarg_1);
    il.Emit(OpCodes.Stfld, field);
    il.Emit(OpCodes.Ret);
    return dm.CreateDelegate<Action<object, TField>>();
  }

  private static Action<SituationalThoughtHandler, int>
    EmitRemoveExpiredSocialDelegate(
      FieldInfo dictField,
      FieldInfo lastQueryField,
      string name) {
    Type dictType = dictField.FieldType;
    Type entryType = lastQueryField.DeclaringType!;
    Type kvType = typeof(KeyValuePair<,>).MakeGenericType(
      typeof(Pawn), entryType);
    MethodInfo getEnum = dictType.GetMethod("GetEnumerator")!;
    Type enumType = getEnum.ReturnType;
    MethodInfo getCurrent = enumType.GetProperty("Current")!.GetGetMethod()!;
    MethodInfo moveNext = enumType.GetMethod("MoveNext")!;
    MethodInfo dispose = typeof(IDisposable).GetMethod("Dispose")!;
    MethodInfo kvKey = kvType.GetProperty("Key")!.GetGetMethod()!;
    MethodInfo kvValue = kvType.GetProperty("Value")!.GetGetMethod()!;
    MethodInfo remove = dictType.GetMethod(
      "Remove", new[] { typeof(Pawn) })!;
    ConstructorInfo listCtor = typeof(List<Pawn>).GetConstructor(
      Type.EmptyTypes)!;
    MethodInfo listAdd = typeof(List<Pawn>).GetMethod(
      "Add", new[] { typeof(Pawn) })!;
    MethodInfo listCount = typeof(List<Pawn>).GetProperty("Count")!
      .GetGetMethod()!;
    MethodInfo listItem = typeof(List<Pawn>).GetProperty("Item")!
      .GetGetMethod()!;

    var dm = new DynamicMethod(
      name,
      typeof(void),
      new[] { typeof(SituationalThoughtHandler), typeof(int) },
      typeof(ParallelHazardGuards),
      skipVisibility: true);
    ILGenerator il = dm.GetILGenerator();

    LocalBuilder dictLoc = il.DeclareLocal(dictType);
    LocalBuilder toRemoveLoc = il.DeclareLocal(typeof(List<Pawn>));
    LocalBuilder enumLoc = il.DeclareLocal(enumType);
    LocalBuilder kvLoc = il.DeclareLocal(kvType);
    LocalBuilder iLoc = il.DeclareLocal(typeof(int));

    Label loopStart = il.DefineLabel();
    Label loopCheck = il.DefineLabel();
    Label skipAdd = il.DefineLabel();
    Label haveList = il.DefineLabel();
    Label doneEnum = il.DefineLabel();
    Label remStart = il.DefineLabel();
    Label remCheck = il.DefineLabel();
    Label retLabel = il.DefineLabel();

    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldfld, dictField);
    il.Emit(OpCodes.Stloc, dictLoc);

    il.Emit(OpCodes.Ldnull);
    il.Emit(OpCodes.Stloc, toRemoveLoc);

    il.Emit(OpCodes.Ldloc, dictLoc);
    il.Emit(OpCodes.Callvirt, getEnum);
    il.Emit(OpCodes.Stloc, enumLoc);

    il.BeginExceptionBlock();
    il.Emit(OpCodes.Br, loopCheck);

    il.MarkLabel(loopStart);
    il.Emit(OpCodes.Ldloca, enumLoc);
    il.Emit(OpCodes.Call, getCurrent);
    il.Emit(OpCodes.Stloc, kvLoc);

    // if (nowTick - kv.Value.lastQueryTick >= SocialExpireAfterTicks)
    il.Emit(OpCodes.Ldarg_1);
    il.Emit(OpCodes.Ldloca, kvLoc);
    il.Emit(OpCodes.Call, kvValue);
    il.Emit(OpCodes.Ldfld, lastQueryField);
    il.Emit(OpCodes.Sub);
    il.Emit(OpCodes.Ldc_I4, SocialExpireAfterTicks);
    il.Emit(OpCodes.Blt, skipAdd);

    il.Emit(OpCodes.Ldloc, toRemoveLoc);
    il.Emit(OpCodes.Brtrue_S, haveList);
    il.Emit(OpCodes.Newobj, listCtor);
    il.Emit(OpCodes.Stloc, toRemoveLoc);
    il.MarkLabel(haveList);

    il.Emit(OpCodes.Ldloc, toRemoveLoc);
    il.Emit(OpCodes.Ldloca, kvLoc);
    il.Emit(OpCodes.Call, kvKey);
    il.Emit(OpCodes.Callvirt, listAdd);

    il.MarkLabel(skipAdd);
    il.MarkLabel(loopCheck);
    il.Emit(OpCodes.Ldloca, enumLoc);
    il.Emit(OpCodes.Call, moveNext);
    il.Emit(OpCodes.Brtrue, loopStart);
    il.Emit(OpCodes.Leave, doneEnum);

    il.BeginFinallyBlock();
    il.Emit(OpCodes.Ldloca, enumLoc);
    il.Emit(OpCodes.Constrained, enumType);
    il.Emit(OpCodes.Callvirt, dispose);
    il.EndExceptionBlock();

    il.MarkLabel(doneEnum);
    il.Emit(OpCodes.Ldloc, toRemoveLoc);
    il.Emit(OpCodes.Brfalse, retLabel);
    il.Emit(OpCodes.Ldc_I4_0);
    il.Emit(OpCodes.Stloc, iLoc);
    il.Emit(OpCodes.Br, remCheck);

    il.MarkLabel(remStart);
    il.Emit(OpCodes.Ldloc, dictLoc);
    il.Emit(OpCodes.Ldloc, toRemoveLoc);
    il.Emit(OpCodes.Ldloc, iLoc);
    il.Emit(OpCodes.Callvirt, listItem);
    il.Emit(OpCodes.Callvirt, remove);
    il.Emit(OpCodes.Pop);
    il.Emit(OpCodes.Ldloc, iLoc);
    il.Emit(OpCodes.Ldc_I4_1);
    il.Emit(OpCodes.Add);
    il.Emit(OpCodes.Stloc, iLoc);

    il.MarkLabel(remCheck);
    il.Emit(OpCodes.Ldloc, iLoc);
    il.Emit(OpCodes.Ldloc, toRemoveLoc);
    il.Emit(OpCodes.Callvirt, listCount);
    il.Emit(OpCodes.Blt, remStart);

    il.MarkLabel(retLabel);
    il.Emit(OpCodes.Ret);

    return dm.CreateDelegate<Action<SituationalThoughtHandler, int>>();
  }

  // ---- SituationalThoughtHandler prefixes & optimistic logic ----

  private static void FlushPendingClearsUnlocked(
    SituationalThoughtHandler handler,
    SituationalThoughtCoordinator<Thought_Situational> coord) {
    if (coord.ConsumeMoodClearPending()) {
      _sitCachedRef!(handler).Clear();
      Volatile.Write(ref _sitDirtyRef!(handler), true);
    }
    if (coord.ConsumeSocialClearPending() && _sitGetSocialDict != null) {
      _sitGetSocialDict(handler).Clear();
    }
  }

  private static void FlushPendingClearsDeferred(
    SituationalThoughtHandler handler,
    SituationalThoughtCoordinator<Thought_Situational> coord) {
    coord.EnterGate();
    try {
      FlushPendingClearsUnlocked(handler, coord);
    } finally {
      coord.ExitGate();
    }
  }

  private static bool PrefixNotifySituationalThoughtsDirty(
    SituationalThoughtHandler? __instance) {
    if (__instance == null) {
      return true;
    }

    if (!ParallelTickContext.IsWorkerThread) {
      if (SituationalCoordinators.TryGetValue(
            __instance,
            out SituationalThoughtCoordinator<Thought_Situational>? mc)) {
        mc.MarkDirty();
      }
      return true;
    }

    SituationalThoughtCoordinator<Thought_Situational> coord =
      SituationalCoordinators.GetOrCreateValue(__instance);
    // MarkDirty is wait-free: safe even while holding SimulationLock.
    coord.MarkDirty();
    Volatile.Write(ref _sitDirtyRef!(__instance), true);

    if (coord.TryEnterGate()) {
      try {
        FlushPendingClearsUnlocked(__instance, coord);
      } finally {
        coord.ExitGate();
      }
    } else {
      ParallelPawnTickModule.CommitQueue.Enqueue(
        () => FlushPendingClearsDeferred(__instance, coord));
    }
    return false;
  }

  private static bool PrefixAppendMoodThoughtsAll(
    SituationalThoughtHandler? __instance,
    List<Thought>? outThoughts) {
    if (!_sitMoodFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null ||
        outThoughts == null) {
      return true;
    }

    SituationalThoughtCoordinator<Thought_Situational> coord =
      SituationalCoordinators.GetOrCreateValue(__instance);

    // Wait-free fast path: single volatile read when clean and published.
    if (!Volatile.Read(ref _sitDirtyRef!(__instance)) &&
        coord.TryGetActiveMoodSnapshot(out List<Thought_Situational>? snap) &&
        snap != null) {
      for (int i = 0; i < snap.Count; i++) {
        outThoughts.Add(snap[i]);
      }
      return false;
    }

    UpdateAllMoodThoughtsOptimistic(__instance, coord);

    if (coord.TryGetActiveMoodSnapshot(out snap) && snap != null) {
      for (int i = 0; i < snap.Count; i++) {
        outThoughts.Add(snap[i]);
      }
      return false;
    }

    // Extreme dirty-storm fallback: copy currently active thoughts under the
    // pure leaf gate.
    coord.EnterGate();
    try {
      List<Thought_Situational> live = _sitCachedRef!(__instance);
      for (int i = 0; i < live.Count; i++) {
        Thought_Situational t = live[i];
        if (t.Active) {
          outThoughts.Add(t);
        }
      }
    } finally {
      coord.ExitGate();
    }
    return false;
  }

  private static bool PrefixUpdateAllMoodThoughts(
    SituationalThoughtHandler? __instance) {
    if (!_sitMoodFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      return true;
    }

    SituationalThoughtCoordinator<Thought_Situational> coord =
      SituationalCoordinators.GetOrCreateValue(__instance);
    UpdateAllMoodThoughtsOptimistic(__instance, coord);
    return false;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static bool IsPawnTornDownForThoughts(Pawn pawn) {
    Pawn_HealthTracker? health = Volatile.Read(ref pawn.health);
    return pawn.Destroyed ||
      health == null ||
      health.Dead ||
      Volatile.Read(ref pawn.needs) == null;
  }

  private static void UpdateAllMoodThoughtsOptimistic(
    SituationalThoughtHandler handler,
    SituationalThoughtCoordinator<Thought_Situational> coord) {
    Pawn? pawn = handler.pawn;
    if (pawn == null || IsPawnTornDownForThoughts(pawn)) {
      return;
    }

    for (int attempt = 0; attempt < MaxThoughtOptimisticAttempts; attempt++) {
      if (IsPawnTornDownForThoughts(pawn)) {
        return;
      }

      // Phase 1: Snapshot under pure leaf gate.
      List<Thought_Situational> existing;
      int observedGen;
      coord.EnterGate();
      try {
        FlushPendingClearsUnlocked(handler, coord);
        observedGen = coord.MoodDirtyGeneration;
        List<Thought_Situational> live = _sitCachedRef!(handler);
        existing = live.Count == 0
          ? new List<Thought_Situational>(0)
          : new List<Thought_Situational>(live);
      } finally {
        coord.ExitGate();
      }

      // Phase 2: Evaluate all ThoughtWorkers & Precepts outside ALL locks.
      // Abort cleanly if Pawn.Kill tears down pawn.needs concurrently.
      var seenDefs = new HashSet<ThoughtDef>(existing.Count + 16);
      var existingEvals = new List<ThoughtEval>(existing.Count);
      for (int i = 0; i < existing.Count; i++) {
        if (IsPawnTornDownForThoughts(pawn)) {
          return;
        }
        Thought_Situational t = existing[i];
        seenDefs.Add(t.def);
        ThoughtState state;
        try {
          state = _sitCurrentState!(t);
        } catch (NullReferenceException)
            when (IsPawnTornDownForThoughts(pawn)) {
          return;
        }
        existingEvals.Add(new ThoughtEval(t, state));
      }

      List<ThoughtEval>? newEvals = null;
      List<Thought_Situational>? combinedForPrecepts = null;
      List<ThoughtDef> nonSocialDefs =
        ThoughtUtility.situationalNonSocialThoughtDefs;
      for (int i = 0; i < nonSocialDefs.Count; i++) {
        if (IsPawnTornDownForThoughts(pawn)) {
          return;
        }
        ThoughtDef def = nonSocialDefs[i];
        if (!seenDefs.Add(def)) {
          continue;
        }
        Thought_Situational? created = TryCreateThoughtNoNotify(
          pawn, def, out ThoughtState state, out bool aborted);
        if (aborted) {
          return;
        }
        if (created != null) {
          (newEvals ??= new List<ThoughtEval>(8)).Add(
            new ThoughtEval(created, state));
          if (combinedForPrecepts == null &&
              ModsConfig.IdeologyActive &&
              pawn.Ideo != null) {
            combinedForPrecepts = new List<Thought_Situational>(
              existing.Count + 8);
            combinedForPrecepts.AddRange(existing);
          }
          combinedForPrecepts?.Add(created);
        }
      }

      if (ModsConfig.IdeologyActive && pawn.Ideo != null) {
        List<Thought_Situational> preceptTarget =
          combinedForPrecepts ?? existing;
        List<Precept> precepts = pawn.Ideo.PreceptsListForReading;
        for (int i = 0; i < precepts.Count; i++) {
          if (IsPawnTornDownForThoughts(pawn)) {
            return;
          }
          Precept? precept = precepts[i];
          if (precept == null) {
            continue;
          }
          List<Thought_Situational> toAdd;
          try {
            toAdd = precept.SituationThoughtsToAdd(pawn, preceptTarget);
          } catch (NullReferenceException)
              when (IsPawnTornDownForThoughts(pawn)) {
            return;
          }
          for (int j = 0; j < toAdd.Count; j++) {
            if (IsPawnTornDownForThoughts(pawn)) {
              return;
            }
            Thought_Situational pt = toAdd[j];
            ThoughtState state;
            try {
              state = _sitCurrentState!(pt);
            } catch (NullReferenceException)
                when (IsPawnTornDownForThoughts(pawn)) {
              return;
            }
            (newEvals ??= new List<ThoughtEval>(4)).Add(
              new ThoughtEval(pt, state));
            if (combinedForPrecepts == null) {
              combinedForPrecepts = new List<Thought_Situational>(
                existing.Count + 4);
              combinedForPrecepts.AddRange(existing);
              preceptTarget = combinedForPrecepts;
            }
            combinedForPrecepts.Add(pt);
          }
        }
      }

      // Phase 3: Commit under pure leaf gate if generation is unchanged.
      List<ThoughtTransition>? transitions = null;
      bool committed = false;
      bool tornDown = false;
      coord.EnterGate();
      try {
        if (coord.ConsumeSocialClearPending() && _sitGetSocialDict != null) {
          _sitGetSocialDict(handler).Clear();
        }
        if (IsPawnTornDownForThoughts(pawn)) {
          tornDown = true;
        } else if (coord.CanCommitMood(observedGen)) {
          List<Thought_Situational> live = _sitCachedRef!(handler);
          for (int i = 0; i < existingEvals.Count; i++) {
            ApplyEvaluatedState(existingEvals[i], ref transitions);
          }
          if (newEvals != null) {
            for (int i = 0; i < newEvals.Count; i++) {
              ThoughtEval eval = newEvals[i];
              if (!ContainsEquivalentThought(live, eval.Thought)) {
                ApplyEvaluatedState(eval, ref transitions);
                live.Add(eval.Thought);
              }
            }
          }

          Volatile.Write(ref _sitDirtyRef!(handler), false);
          var allSnap = new List<Thought_Situational>(live);
          var activeSnap = new List<Thought_Situational>(live.Count);
          for (int i = 0; i < live.Count; i++) {
            Thought_Situational t = live[i];
            if (t.Active) {
              activeSnap.Add(t);
            }
          }
          coord.TryPublishMoodSnapshot(observedGen, allSnap, activeSnap);
          committed = true;
        }
      } finally {
        coord.ExitGate();
      }

      if (tornDown) {
        return;
      }

      // Phase 4: Fire memory transitions outside the leaf gate.
      if (transitions != null) {
        FlushTransitions(transitions);
      }
      if (committed) {
        return;
      }
    }
  }

  private static bool PrefixAppendMoodThoughtsByDefOptimistic(
    SituationalThoughtHandler? __instance,
    ThoughtDef? def,
    List<Thought>? thoughts) {
    if (!_sitMoodFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null ||
        def == null ||
        thoughts == null) {
      return true;
    }

    Pawn? pawn = __instance.pawn;
    if (pawn == null || IsPawnTornDownForThoughts(pawn)) {
      return false;
    }

    SituationalThoughtCoordinator<Thought_Situational> coord =
      SituationalCoordinators.GetOrCreateValue(__instance);

    // Phase 1: Snapshot matching active thoughts under pure leaf gate.
    List<Thought_Situational>? matching = null;
    coord.EnterGate();
    try {
      FlushPendingClearsUnlocked(__instance, coord);
      List<Thought_Situational> live = _sitCachedRef!(__instance);
      for (int i = 0; i < live.Count; i++) {
        Thought_Situational t = live[i];
        if (t.def == def && t.Active) {
          (matching ??= new List<Thought_Situational>(2)).Add(t);
        }
      }
    } finally {
      coord.ExitGate();
    }

    if (matching != null) {
      // Phase 2: Evaluate outside ALL locks.
      var evals = new List<ThoughtEval>(matching.Count);
      for (int i = 0; i < matching.Count; i++) {
        if (IsPawnTornDownForThoughts(pawn)) {
          return false;
        }
        Thought_Situational t = matching[i];
        ThoughtState state;
        try {
          state = _sitCurrentState!(t);
        } catch (NullReferenceException)
            when (IsPawnTornDownForThoughts(pawn)) {
          return false;
        }
        evals.Add(new ThoughtEval(t, state));
      }

      // Phase 3: Apply state under leaf gate and invalidate snapshot on flip.
      List<ThoughtTransition>? transitions = null;
      bool flipped = false;
      bool foundAny = false;
      bool tornDown = false;
      coord.EnterGate();
      try {
        if (IsPawnTornDownForThoughts(pawn)) {
          tornDown = true;
        } else {
          for (int i = 0; i < evals.Count; i++) {
            ThoughtEval ev = evals[i];
            bool wasActive = ev.Thought.Active;
            ApplyEvaluatedState(ev, ref transitions);
            bool nowActive = ev.Thought.Active;
            if (wasActive != nowActive) {
              flipped = true;
            }
            if (nowActive) {
              foundAny = true;
              thoughts.Add(ev.Thought);
            }
          }
          if (flipped) {
            coord.InvalidateMoodSnapshot();
          }
        }
      } finally {
        coord.ExitGate();
      }

      if (tornDown) {
        return false;
      }
      if (transitions != null) {
        FlushTransitions(transitions);
      }
      if (foundAny) {
        return false;
      }
    }

    // No active cached thought matched: evaluate TryCreateThought outside all
    // locks (matches vanilla, does not insert into cachedThoughts).
    Thought_Situational? created = TryCreateThoughtNoNotify(
      pawn, def, out ThoughtState createdState, out bool aborted);
    if (aborted || IsPawnTornDownForThoughts(pawn)) {
      return false;
    }
    if (created != null) {
      List<ThoughtTransition>? createTransitions = null;
      ApplyEvaluatedState(
        new ThoughtEval(created, createdState), ref createTransitions);
      if (createTransitions != null) {
        FlushTransitions(createTransitions);
      }
      thoughts.Add(created);
    }
    return false;
  }

  private static bool PrefixAppendSocialThoughts(
    SituationalThoughtHandler? __instance,
    Pawn? otherPawn,
    List<ISocialThought>? outThoughts) {
    if (!_sitSocialFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null ||
        otherPawn == null ||
        outThoughts == null) {
      return true;
    }

    RecalculateOrReadSocialOptimistic(__instance, otherPawn, outThoughts);
    return false;
  }

  private static bool PrefixCheckRecalculateSocialThoughts(
    SituationalThoughtHandler? __instance,
    Pawn? otherPawn) {
    if (!_sitSocialFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null ||
        otherPawn == null) {
      return true;
    }

    RecalculateOrReadSocialOptimistic(__instance, otherPawn, appendTo: null);
    return false;
  }

  private static bool PrefixRemoveExpiredSocialThoughts(
    SituationalThoughtHandler? __instance) {
    if (!_sitSocialFastPath ||
        !ParallelTickContext.IsWorkerThread ||
        __instance == null) {
      return true;
    }

    SituationalThoughtCoordinator<Thought_Situational> coord =
      SituationalCoordinators.GetOrCreateValue(__instance);
    int nowTick = Find.TickManager?.TicksGame ?? 0;
    coord.EnterGate();
    try {
      if (coord.ConsumeMoodClearPending()) {
        _sitCachedRef!(__instance).Clear();
        Volatile.Write(ref _sitDirtyRef!(__instance), true);
      }
      if (coord.ConsumeSocialClearPending()) {
        _sitGetSocialDict!(__instance).Clear();
      } else {
        _sitRemoveExpiredSocial!(__instance, nowTick);
      }
    } finally {
      coord.ExitGate();
    }
    return false;
  }

  private static void RecalculateOrReadSocialOptimistic(
    SituationalThoughtHandler handler,
    Pawn otherPawn,
    List<ISocialThought>? appendTo) {
    Pawn? pawn = handler.pawn;
    if (pawn == null || IsPawnTornDownForThoughts(pawn)) {
      return;
    }

    SituationalThoughtCoordinator<Thought_Situational> coord =
      SituationalCoordinators.GetOrCreateValue(handler);
    int nowTick = Find.TickManager?.TicksGame ?? 0;

    for (int attempt = 0; attempt < MaxThoughtOptimisticAttempts; attempt++) {
      if (IsPawnTornDownForThoughts(pawn)) {
        return;
      }

      // Phase 1: Check cache or snapshot existing thoughts under leaf gate.
      int observedGen;
      List<Thought_SituationalSocial>? existing = null;
      coord.EnterGate();
      try {
        FlushPendingClearsUnlocked(handler, coord);
        observedGen = coord.SocialGeneration;
        IDictionary dict = _sitGetSocialDict!(handler);
        object? entry = dict[otherPawn];
        if (entry != null) {
          int lastRecalc = _socialEntryGetLastRecalc!(entry);
          if (nowTick - lastRecalc < SocialRecalcIntervalTicks) {
            if (appendTo != null) {
              List<Thought_SituationalSocial> active =
                _socialEntryActiveThoughts!(entry);
              for (int i = 0; i < active.Count; i++) {
                appendTo.Add(active[i]);
              }
              _socialEntrySetLastQuery!(entry, nowTick);
            }
            return;
          }
          List<Thought_SituationalSocial> liveThoughts =
            _socialEntryThoughts!(entry);
          if (liveThoughts.Count > 0) {
            existing = new List<Thought_SituationalSocial>(liveThoughts);
          }
        }
      } finally {
        coord.ExitGate();
      }

      // Phase 2: Evaluate all social ThoughtWorkers outside ALL locks.
      HashSet<ThoughtDef> seenDefs =
        _workerSeenThoughtDefs ??= new HashSet<ThoughtDef>(32);
      seenDefs.Clear();
      List<SocialThoughtEval>? existingEvals = null;
      List<SocialThoughtEval>? newEvals = null;
      try {
        if (existing != null) {
          existingEvals = new List<SocialThoughtEval>(existing.Count);
          for (int i = 0; i < existing.Count; i++) {
            if (IsPawnTornDownForThoughts(pawn)) {
              return;
            }
            Thought_SituationalSocial t = existing[i];
            seenDefs.Add(t.def);
            try {
              ThoughtState state = _sitCurrentState!(t);
              existingEvals.Add(new SocialThoughtEval(t, state));
            } catch (Exception ex) {
              if (ex is NullReferenceException &&
                  IsPawnTornDownForThoughts(pawn)) {
                return;
              }
              Log.Error(
                $"Exception while recalculating {t.def} thought state " +
                $"for pawn {pawn}: {ex}");
            }
          }
        }

        List<ThoughtDef> socialDefs =
          ThoughtUtility.situationalSocialThoughtDefs;
        for (int i = 0; i < socialDefs.Count; i++) {
          if (IsPawnTornDownForThoughts(pawn)) {
            return;
          }
          ThoughtDef def = socialDefs[i];
          if (seenDefs.Contains(def)) {
            continue;
          }
          Thought_SituationalSocial? created = TryCreateSocialThoughtNoNotify(
            pawn, otherPawn, def, out ThoughtState state, out bool aborted);
          if (aborted) {
            return;
          }
          if (created != null) {
            (newEvals ??= new List<SocialThoughtEval>(4)).Add(
              new SocialThoughtEval(created, state));
          }
        }
      } finally {
        seenDefs.Clear();
      }

      // Phase 3: Commit under pure leaf gate if social generation is intact.
      List<ThoughtTransition>? transitions = null;
      bool committed = false;
      bool tornDown = false;
      coord.EnterGate();
      try {
        if (coord.ConsumeMoodClearPending()) {
          _sitCachedRef!(handler).Clear();
          Volatile.Write(ref _sitDirtyRef!(handler), true);
        }
        if (IsPawnTornDownForThoughts(pawn)) {
          tornDown = true;
        } else if (coord.CanCommitSocial(observedGen)) {
          IDictionary dict = _sitGetSocialDict!(handler);
          object? entry = dict[otherPawn];
          if (entry == null) {
            entry = _socialEntryCtor!();
            dict[otherPawn] = entry;
          }

          List<Thought_SituationalSocial> liveThoughts =
            _socialEntryThoughts!(entry);
          List<Thought_SituationalSocial> liveActive =
            _socialEntryActiveThoughts!(entry);

          if (existingEvals != null) {
            for (int i = 0; i < existingEvals.Count; i++) {
              SocialThoughtEval ev = existingEvals[i];
              ApplyEvaluatedState(
                new ThoughtEval(ev.Thought, ev.State), ref transitions);
            }
          }
          if (newEvals != null) {
            for (int i = 0; i < newEvals.Count; i++) {
              SocialThoughtEval ev = newEvals[i];
              if (!ContainsSocialDef(liveThoughts, ev.Thought.def)) {
                ApplyEvaluatedState(
                  new ThoughtEval(ev.Thought, ev.State), ref transitions);
                liveThoughts.Add(ev.Thought);
              }
            }
          }

          liveActive.Clear();
          for (int i = 0; i < liveThoughts.Count; i++) {
            Thought_SituationalSocial t = liveThoughts[i];
            if (t.Active) {
              liveActive.Add(t);
            }
          }

          _socialEntrySetLastRecalc!(entry, nowTick);
          if (appendTo != null) {
            for (int i = 0; i < liveActive.Count; i++) {
              appendTo.Add(liveActive[i]);
            }
            _socialEntrySetLastQuery!(entry, nowTick);
          }
          committed = true;
        }
      } finally {
        coord.ExitGate();
      }

      if (tornDown) {
        return;
      }

      // Phase 4: Fire memory transitions outside the leaf gate.
      if (transitions != null) {
        FlushTransitions(transitions);
      }
      if (committed) {
        return;
      }
    }
  }

  private static Thought_Situational? TryCreateThoughtNoNotify(
    Pawn pawn,
    ThoughtDef def,
    out ThoughtState state,
    out bool aborted) {
    state = ThoughtState.Inactive;
    aborted = false;
    if (IsPawnTornDownForThoughts(pawn)) {
      aborted = true;
      return null;
    }
    if (!ThoughtUtility.CanGetThought(pawn, def)) {
      return null;
    }
    try {
      ThoughtWorker? worker = def.Worker;
      if (worker == null) {
        return null;
      }
      state = worker.CurrentState(pawn);
      if (!state.ActiveFor(def)) {
        return null;
      }
      var thought = (Thought_Situational)ThoughtMaker.MakeThought(def);
      thought.pawn = pawn;
      thought.sourcePrecept =
        pawn.Ideo?.GetFirstPreceptAllowingSituationalThought(def);
      return thought;
    } catch (Exception ex) {
      if (ex is NullReferenceException && IsPawnTornDownForThoughts(pawn)) {
        aborted = true;
        return null;
      }
      Log.Error(
        $"Exception while recalculating {def} thought state " +
        $"for pawn {pawn}: {ex}");
      return null;
    }
  }

  private static Thought_SituationalSocial? TryCreateSocialThoughtNoNotify(
    Pawn pawn,
    Pawn otherPawn,
    ThoughtDef def,
    out ThoughtState state,
    out bool aborted) {
    state = ThoughtState.Inactive;
    aborted = false;
    if (IsPawnTornDownForThoughts(pawn)) {
      aborted = true;
      return null;
    }
    if (!ThoughtUtility.CanGetThought(pawn, def)) {
      return null;
    }
    try {
      ThoughtWorker? worker = def.Worker;
      if (worker == null) {
        return null;
      }
      state = worker.CurrentSocialState(pawn, otherPawn);
      if (!state.ActiveFor(def)) {
        return null;
      }
      if (!def.socialTargetDevelopmentalStageFilter.HasAny(
            otherPawn.DevelopmentalStage)) {
        return null;
      }
      if (def.ignoreSubhumans && otherPawn.IsSubhuman) {
        return null;
      }
      var thought =
        (Thought_SituationalSocial)ThoughtMaker.MakeThought(def);
      thought.pawn = pawn;
      thought.otherPawn = otherPawn;
      thought.sourcePrecept =
        pawn.Ideo?.GetFirstPreceptAllowingSituationalThought(def);
      return thought;
    } catch (Exception ex) {
      if (ex is NullReferenceException && IsPawnTornDownForThoughts(pawn)) {
        aborted = true;
        return null;
      }
      Log.Error(
        $"Exception while recalculating {def} thought state " +
        $"for pawn {pawn}: {ex}");
      return null;
    }
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static void ApplyEvaluatedState(
    ThoughtEval eval,
    ref List<ThoughtTransition>? transitions) {
    Thought_Situational t = eval.Thought;
    bool wasActive = t.Active;
    if (eval.State.ActiveFor(t.def)) {
      _sitCurStageIndexRef!(t) = eval.State.StageIndexFor(t.def);
      _sitReasonRef!(t) = eval.State.Reason;
    } else {
      _sitCurStageIndexRef!(t) = ThoughtInactiveStageIndex;
    }
    bool nowActive = t.Active;
    if (wasActive != nowActive) {
      (transitions ??= new List<ThoughtTransition>(2)).Add(
        new ThoughtTransition(t, nowActive));
    }
  }

  private static void FlushTransitions(List<ThoughtTransition> transitions) {
    for (int i = 0; i < transitions.Count; i++) {
      ThoughtTransition tr = transitions[i];
      if (tr.BecameActive) {
        _sitNotifyBecameActive!(tr.Thought);
      } else {
        _sitNotifyBecameInactive!(tr.Thought);
      }
    }
  }

  private static bool ContainsEquivalentThought(
    List<Thought_Situational> live,
    Thought_Situational candidate) {
    for (int i = 0; i < live.Count; i++) {
      Thought_Situational existing = live[i];
      if (ReferenceEquals(existing, candidate)) {
        return true;
      }
      if (existing.def == candidate.def &&
          ReferenceEquals(existing.sourcePrecept, candidate.sourcePrecept)) {
        return true;
      }
    }
    return false;
  }

  private static bool ContainsSocialDef(
    List<Thought_SituationalSocial> live,
    ThoughtDef def) {
    for (int i = 0; i < live.Count; i++) {
      if (live[i].def == def) {
        return true;
      }
    }
    return false;
  }

  // ---- MemoryThoughtHandler setup ----

  private static int PatchMemoryThoughtSafety(Harmony harmony) {
    int count = 0;
    Type mem = typeof(MemoryThoughtHandler);

    FieldInfo? memoriesField = AccessTools.Field(mem, "memories");
    MethodInfo? removeExpired = AccessTools.Method(
      mem, "RemoveExpiredMemories", Type.EmptyTypes);
    _listMemoryAddMethod = AccessTools.Method(
      typeof(List<Thought_Memory>),
      nameof(List<Thought_Memory>.Add),
      new[] { typeof(Thought_Memory) });
    _listMemoryRemoveMethod = AccessTools.Method(
      typeof(List<Thought_Memory>),
      nameof(List<Thought_Memory>.Remove),
      new[] { typeof(Thought_Memory) });

    if (memoriesField != null &&
        _listMemoryAddMethod != null &&
        _listMemoryRemoveMethod != null) {
      _memMemoriesField = memoriesField;
      _memMemoriesRef = AccessTools.FieldRefAccess<
        MemoryThoughtHandler, List<Thought_Memory>>("memories");
      _memRemoveExpired = removeExpired
        ?.CreateDelegate<Action<MemoryThoughtHandler>>();

      count += HarmonyPatchHelper.PatchOptional(
        harmony,
        mem,
        nameof(MemoryThoughtHandler.TryGainMemory),
        new[] { typeof(Thought_Memory), typeof(Pawn) },
        typeof(ParallelHazardGuards),
        transpiler: nameof(TranspileMemoryListMutations));
      count += HarmonyPatchHelper.PatchOptional(
        harmony,
        mem,
        nameof(MemoryThoughtHandler.RemoveMemory),
        new[] { typeof(Thought_Memory) },
        typeof(ParallelHazardGuards),
        transpiler: nameof(TranspileMemoryListMutations));

      _memoryCowFastPath =
        Volatile.Read(ref _memAddPatched) != 0 &&
        Volatile.Read(ref _memRemovePatched) != 0;
    }

    // TryGainMemory(Thought_Memory, Pawn) keeps Level 1 SimulationLock
    // (strict Level 1 -> Level 3 MemLock) because virtual overrides on
    // Thought_Memory may touch global simulation state.
    count += PatchWrappedSimulationLock(
      harmony, mem, nameof(MemoryThoughtHandler.TryGainMemory),
      new[] { typeof(Thought_Memory), typeof(Pawn) });

    if (_memoryCowFastPath) {
      // TryGainMemoryFast and TryGainMemory(ThoughtDef, ...) delegate into
      // wait-free GetFirstMemoryOfDef / Renew or TryGainMemory(Thought_Memory)
      // so they do not need redundant outer SimulationLock wrappers.
      count += PatchCowReadOrLock(
        harmony, mem, nameof(MemoryThoughtHandler.RemoveMemory),
        new[] { typeof(Thought_Memory) }, nameof(PrefixRemoveMemoryLeaf));
      count += PatchCowReadOrLock(
        harmony, mem, "RemoveExpiredMemories", Type.EmptyTypes,
        nameof(PrefixRemoveExpiredMemoriesLeaf));
      count += PatchCowReadOrLock(
        harmony,
        mem,
        nameof(MemoryThoughtHandler.RemoveMemoriesOfDefWhereOtherPawnIs),
        new[] { typeof(ThoughtDef), typeof(Pawn) },
        nameof(PrefixRemoveMemoriesOfDefWhereOtherPawnIsLeaf));
      count += PatchCowReadOrLock(
        harmony,
        mem,
        nameof(MemoryThoughtHandler.RemoveMemoriesWhereOtherPawnIs),
        new[] { typeof(Pawn) },
        nameof(PrefixRemoveMemoriesWhereOtherPawnIsLeaf));
      count += PatchCowReadOrLock(
        harmony,
        mem,
        nameof(MemoryThoughtHandler.RemoveMemoriesOfDef),
        new[] { typeof(ThoughtDef) },
        nameof(PrefixRemoveMemoriesOfDefLeaf));
      count += PatchCowReadOrLock(
        harmony,
        mem,
        nameof(MemoryThoughtHandler.RemoveMemoriesOfDefIf),
        new[] { typeof(ThoughtDef), typeof(Func<Thought_Memory, bool>) },
        nameof(PrefixRemoveMemoriesOfDefIfLeaf));

      count += PatchMemoryCowReaders(harmony, mem);
    } else {
      count += PatchWrappedSimulationLock(
        harmony, mem, nameof(MemoryThoughtHandler.TryGainMemoryFast),
        new[] { typeof(ThoughtDef), typeof(Precept) });
      count += PatchWrappedSimulationLock(
        harmony, mem, nameof(MemoryThoughtHandler.TryGainMemoryFast),
        new[] { typeof(ThoughtDef), typeof(int), typeof(Precept) });
      count += PatchWrappedSimulationLock(
        harmony, mem, nameof(MemoryThoughtHandler.TryGainMemory),
        new[] { typeof(ThoughtDef), typeof(Pawn), typeof(Precept) });
      count += PatchWrappedSimulationLock(
        harmony, mem, nameof(MemoryThoughtHandler.RemoveMemory),
        new[] { typeof(Thought_Memory) });
      count += PatchWrappedSimulationLock(
        harmony, mem, "RemoveExpiredMemories", Type.EmptyTypes);
      count += PatchMethodsWrappedSimulationLock(
        harmony,
        mem,
        nameof(MemoryThoughtHandler.RemoveMemoriesOfDefWhereOtherPawnIs),
        nameof(MemoryThoughtHandler.RemoveMemoriesWhereOtherPawnIs),
        nameof(MemoryThoughtHandler.RemoveMemoriesOfDef),
        nameof(MemoryThoughtHandler.RemoveMemoriesOfDefIf),
        nameof(MemoryThoughtHandler.Notify_PawnDiscarded));

      count += PatchThoughtReadersFallbackLock(harmony, mem);
    }

    return count;
  }

  private static int PatchMemoryCowReaders(Harmony harmony, Type mem) {
    int count = 0;

    // Make Memories getter an acquire load on all threads (single mov on x64,
    // ldar on ARM64) so every external caller sees a complete immutable list.
    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      mem,
      "get_Memories",
      Type.EmptyTypes,
      typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileGetMemoriesVolatile));

    if (_memRemoveExpired != null) {
      count += PatchCowReadOrLock(
        harmony, mem, nameof(MemoryThoughtHandler.MemoryThoughtInterval),
        Type.EmptyTypes, nameof(PrefixMemoryThoughtInterval));
    } else {
      count += PatchWrappedSimulationLock(
        harmony, mem, nameof(MemoryThoughtHandler.MemoryThoughtInterval),
        Type.EmptyTypes);
    }

    count += PatchCowReadOrLock(
      harmony, mem, nameof(MemoryThoughtHandler.OldestMemoryInGroup),
      new[] { typeof(Thought_Memory) }, nameof(PrefixOldestMemoryInGroup));
    count += PatchCowReadOrLock(
      harmony, mem, nameof(MemoryThoughtHandler.OldestMemoryOfDef),
      new[] { typeof(ThoughtDef) }, nameof(PrefixOldestMemoryOfDef));
    count += PatchCowReadOrLock(
      harmony, mem, nameof(MemoryThoughtHandler.NumMemoriesInGroup),
      new[] { typeof(Thought_Memory) }, nameof(PrefixNumMemoriesInGroup));
    count += PatchCowReadOrLock(
      harmony, mem, nameof(MemoryThoughtHandler.NumMemoriesOfDef),
      new[] { typeof(ThoughtDef) }, nameof(PrefixNumMemoriesOfDef));
    count += PatchCowReadOrLock(
      harmony, mem, nameof(MemoryThoughtHandler.GetFirstMemoryOfDef),
      new[] { typeof(ThoughtDef) }, nameof(PrefixGetFirstMemoryOfDef));
    count += PatchCowReadOrLock(
      harmony, mem, nameof(MemoryThoughtHandler.AnyMemoryConcerns),
      new[] { typeof(Pawn) }, nameof(PrefixAnyMemoryConcerns));

    Type th = typeof(ThoughtHandler);
    count += PatchCowReadOrLock(
      harmony,
      th,
      nameof(ThoughtHandler.GetMoodThoughtsFor),
      new[] { typeof(ThoughtDef), typeof(List<Thought>) },
      nameof(PrefixGetMoodThoughtsFor));
    count += PatchCowReadOrLock(
      harmony,
      th,
      nameof(ThoughtHandler.GetAllMoodThoughts),
      new[] { typeof(List<Thought>) },
      nameof(PrefixGetAllMoodThoughts));
    count += PatchCowReadOrLock(
      harmony,
      th,
      nameof(ThoughtHandler.GetSocialThoughts),
      new[] { typeof(Pawn), typeof(List<ISocialThought>) },
      nameof(PrefixGetSocialThoughts));

    return count;
  }

  private static int PatchCowReadOrLock(
    Harmony harmony,
    Type target,
    string name,
    Type[] args,
    string prefix) {
    MethodInfo? method = AccessTools.Method(target, name, args);
    if (method == null) {
      return 0;
    }
    if (HarmonyPatchHelper.HasForeignPatches(method)) {
      return PatchWrappedSimulationLock(harmony, target, name, args);
    }
    return HarmonyPatchHelper.PatchOptional(
      harmony,
      target,
      name,
      args,
      typeof(ParallelHazardGuards),
      prefix: prefix,
      prefixPriority: Priority.First);
  }

  private static int PatchThoughtReadersFallbackLock(
    Harmony harmony,
    Type mem) {
    int count = 0;
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      mem,
      nameof(MemoryThoughtHandler.MemoryThoughtInterval),
      nameof(MemoryThoughtHandler.OldestMemoryInGroup),
      nameof(MemoryThoughtHandler.OldestMemoryOfDef),
      nameof(MemoryThoughtHandler.NumMemoriesInGroup),
      nameof(MemoryThoughtHandler.NumMemoriesOfDef),
      nameof(MemoryThoughtHandler.GetFirstMemoryOfDef),
      nameof(MemoryThoughtHandler.AnyMemoryConcerns));

    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(ThoughtHandler),
      nameof(ThoughtHandler.GetAllMoodThoughts),
      nameof(ThoughtHandler.GetMoodThoughtsFor),
      nameof(ThoughtHandler.GetSocialThoughts));
    return count;
  }

  private static IEnumerable<CodeInstruction> TranspileMemoryListMutations(
    IEnumerable<CodeInstruction> instructions) {
    var list = new List<CodeInstruction>(instructions);
    FieldInfo field = _memMemoriesField!;
    MethodInfo listAdd = _listMemoryAddMethod!;
    MethodInfo listRemove = _listMemoryRemoveMethod!;
    MethodInfo cowAdd = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(CowAddMemory));
    MethodInfo cowRemove = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(CowRemoveMemory));

    for (int i = 0; i < list.Count; i++) {
      if (i + 3 < list.Count &&
          list[i].opcode == OpCodes.Ldarg_0 &&
          list[i + 1].opcode == OpCodes.Ldfld &&
          Equals(list[i + 1].operand, field) &&
          list[i + 1].labels.Count == 0 &&
          list[i + 1].blocks.Count == 0 &&
          IsSimpleSingleValueLoad(list[i + 2]) &&
          list[i + 2].labels.Count == 0 &&
          list[i + 2].blocks.Count == 0 &&
          list[i + 3].opcode == OpCodes.Callvirt &&
          list[i + 3].labels.Count == 0 &&
          list[i + 3].blocks.Count == 0) {
        if (Equals(list[i + 3].operand, listAdd)) {
          Volatile.Write(ref _memAddPatched, 1);
          yield return list[i];
          yield return list[i + 2];
          yield return new CodeInstruction(OpCodes.Call, cowAdd);
          i += 3;
          continue;
        }
        if (Equals(list[i + 3].operand, listRemove)) {
          Volatile.Write(ref _memRemovePatched, 1);
          yield return list[i];
          yield return list[i + 2];
          yield return new CodeInstruction(OpCodes.Call, cowRemove);
          i += 3;
          continue;
        }
      }
      yield return list[i];
    }
  }

  private static bool IsSimpleSingleValueLoad(CodeInstruction instr) {
    OpCode op = instr.opcode;
    return op == OpCodes.Ldarg_1 ||
      op == OpCodes.Ldarg_2 ||
      op == OpCodes.Ldarg_3 ||
      op == OpCodes.Ldarg_S ||
      op == OpCodes.Ldarg ||
      op == OpCodes.Ldloc_0 ||
      op == OpCodes.Ldloc_1 ||
      op == OpCodes.Ldloc_2 ||
      op == OpCodes.Ldloc_3 ||
      op == OpCodes.Ldloc_S ||
      op == OpCodes.Ldloc;
  }

  private static IEnumerable<CodeInstruction> TranspileGetMemoriesVolatile(
    IEnumerable<CodeInstruction> instructions) {
    FieldInfo field = _memMemoriesField!;
    MethodInfo getter = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(GetMemoriesReadSafe));
    foreach (CodeInstruction instr in instructions) {
      if (instr.opcode == OpCodes.Ldfld && Equals(instr.operand, field)) {
        yield return new CodeInstruction(OpCodes.Call, getter) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static List<Thought_Memory> GetMemoriesReadSafe(
    MemoryThoughtHandler handler) =>
    Volatile.Read(ref _memMemoriesRef!(handler));

  // ---- Per-handler Level 3 leaf COW mutations ----

  private static void CowAddMemory(
    MemoryThoughtHandler handler,
    Thought_Memory thought) {
    if (!ParallelTickContext.IsWorkerThread) {
      _memMemoriesRef!(handler).Add(thought);
      return;
    }
    Lock gate = MemoryLocks.GetOrCreateValue(handler);
    gate.Enter();
    try {
      List<Thought_Memory> current =
        Volatile.Read(ref _memMemoriesRef!(handler));
      var next = new List<Thought_Memory>(current.Count + 1);
      next.AddRange(current);
      next.Add(thought);
      Volatile.Write(ref _memMemoriesRef(handler), next);
    } finally {
      gate.Exit();
    }
  }

  private static bool CowRemoveMemory(
    MemoryThoughtHandler handler,
    Thought_Memory thought) {
    if (!ParallelTickContext.IsWorkerThread) {
      return _memMemoriesRef!(handler).Remove(thought);
    }
    Lock gate = MemoryLocks.GetOrCreateValue(handler);
    gate.Enter();
    try {
      List<Thought_Memory> current =
        Volatile.Read(ref _memMemoriesRef!(handler));
      int idx = current.IndexOf(thought);
      if (idx < 0) {
        return false;
      }
      var next = new List<Thought_Memory>(
        current.Count > 1 ? current.Count - 1 : 0);
      for (int i = 0; i < current.Count; i++) {
        if (i != idx) {
          next.Add(current[i]);
        }
      }
      Volatile.Write(ref _memMemoriesRef(handler), next);
      return true;
    } finally {
      gate.Exit();
    }
  }

  private static bool PrefixRemoveMemoryLeaf(
    MemoryThoughtHandler? __instance,
    Thought_Memory th) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    if (!CowRemoveMemory(__instance, th)) {
      Log.Warning(
        "Tried to remove memory thought of def " +
        th.def.defName +
        " but it's not here.");
    }
    return false;
  }

  private static bool PrefixRemoveExpiredMemoriesLeaf(
    MemoryThoughtHandler? __instance) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }

    // Wait-free scan: skip MemoryLock entirely when nothing expired.
    List<Thought_Memory> snap =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    bool anyExpired = false;
    for (int i = 0; i < snap.Count; i++) {
      if (snap[i].ShouldDiscard) {
        anyExpired = true;
        break;
      }
    }
    if (!anyExpired) {
      return false;
    }

    List<ThoughtDef>? nextThoughts = null;
    Lock gate = MemoryLocks.GetOrCreateValue(__instance);
    gate.Enter();
    try {
      List<Thought_Memory> current =
        Volatile.Read(ref _memMemoriesRef!(__instance));
      List<Thought_Memory>? next = null;
      for (int i = 0; i < current.Count; i++) {
        Thought_Memory mem = current[i];
        if (mem.ShouldDiscard) {
          if (next == null) {
            next = new List<Thought_Memory>(current.Count - 1);
            for (int j = 0; j < i; j++) {
              next.Add(current[j]);
            }
          }
          if (mem.def.nextThought != null) {
            (nextThoughts ??= new List<ThoughtDef>(2)).Add(
              mem.def.nextThought);
          }
        } else {
          next?.Add(mem);
        }
      }
      if (next != null) {
        Volatile.Write(ref _memMemoriesRef(__instance), next);
      }
    } finally {
      gate.Exit();
    }

    if (nextThoughts != null) {
      // Iterate in reverse to match vanilla's backward removal loop order.
      for (int i = nextThoughts.Count - 1; i >= 0; i--) {
        __instance.TryGainMemory(nextThoughts[i]);
      }
    }
    return false;
  }

  private static bool PrefixRemoveMemoriesOfDefWhereOtherPawnIsLeaf(
    MemoryThoughtHandler? __instance,
    ThoughtDef def,
    Pawn otherPawn) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }

    List<Thought_Memory> snap =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    bool anyMatch = false;
    for (int i = 0; i < snap.Count; i++) {
      Thought_Memory mem = snap[i];
      if (mem.def == def && mem.otherPawn == otherPawn) {
        anyMatch = true;
        break;
      }
    }
    if (!anyMatch) {
      return false;
    }

    Lock gate = MemoryLocks.GetOrCreateValue(__instance);
    gate.Enter();
    try {
      List<Thought_Memory> current =
        Volatile.Read(ref _memMemoriesRef!(__instance));
      List<Thought_Memory>? next = null;
      for (int i = 0; i < current.Count; i++) {
        Thought_Memory mem = current[i];
        if (mem.def == def && mem.otherPawn == otherPawn) {
          if (next == null) {
            next = new List<Thought_Memory>(current.Count - 1);
            for (int j = 0; j < i; j++) {
              next.Add(current[j]);
            }
          }
        } else {
          next?.Add(mem);
        }
      }
      if (next != null) {
        Volatile.Write(ref _memMemoriesRef(__instance), next);
      }
    } finally {
      gate.Exit();
    }
    return false;
  }

  private static bool PrefixRemoveMemoriesWhereOtherPawnIsLeaf(
    MemoryThoughtHandler? __instance,
    Pawn otherPawn) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }

    List<Thought_Memory> snap =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    bool anyMatch = false;
    for (int i = 0; i < snap.Count; i++) {
      if (snap[i].otherPawn == otherPawn) {
        anyMatch = true;
        break;
      }
    }
    if (!anyMatch) {
      return false;
    }

    Lock gate = MemoryLocks.GetOrCreateValue(__instance);
    gate.Enter();
    try {
      List<Thought_Memory> current =
        Volatile.Read(ref _memMemoriesRef!(__instance));
      List<Thought_Memory>? next = null;
      for (int i = 0; i < current.Count; i++) {
        Thought_Memory mem = current[i];
        if (mem.otherPawn == otherPawn) {
          if (next == null) {
            next = new List<Thought_Memory>(current.Count - 1);
            for (int j = 0; j < i; j++) {
              next.Add(current[j]);
            }
          }
        } else {
          next?.Add(mem);
        }
      }
      if (next != null) {
        Volatile.Write(ref _memMemoriesRef(__instance), next);
      }
    } finally {
      gate.Exit();
    }
    return false;
  }

  private static bool PrefixRemoveMemoriesOfDefLeaf(
    MemoryThoughtHandler? __instance,
    ThoughtDef def) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    if (!def.IsMemory) {
      Log.Warning(
        def + " is not a memory thought.");
      return false;
    }

    List<Thought_Memory> snap =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    bool anyMatch = false;
    for (int i = 0; i < snap.Count; i++) {
      if (snap[i].def == def) {
        anyMatch = true;
        break;
      }
    }
    if (!anyMatch) {
      return false;
    }

    Lock gate = MemoryLocks.GetOrCreateValue(__instance);
    gate.Enter();
    try {
      List<Thought_Memory> current =
        Volatile.Read(ref _memMemoriesRef!(__instance));
      List<Thought_Memory>? next = null;
      for (int i = 0; i < current.Count; i++) {
        Thought_Memory mem = current[i];
        if (mem.def == def) {
          if (next == null) {
            next = new List<Thought_Memory>(current.Count - 1);
            for (int j = 0; j < i; j++) {
              next.Add(current[j]);
            }
          }
        } else {
          next?.Add(mem);
        }
      }
      if (next != null) {
        Volatile.Write(ref _memMemoriesRef(__instance), next);
      }
    } finally {
      gate.Exit();
    }
    return false;
  }

  private static bool PrefixRemoveMemoriesOfDefIfLeaf(
    MemoryThoughtHandler? __instance,
    ThoughtDef def,
    Func<Thought_Memory, bool> predicate) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    if (!def.IsMemory) {
      Log.Warning(
        def + " is not a memory thought.");
      return false;
    }

    // Evaluate arbitrary caller predicate on the immutable snapshot outside
    // ALL locks so it can safely inspect simulation state or other pawns.
    List<Thought_Memory> snap =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    List<Thought_Memory>? toRemove = null;
    for (int i = 0; i < snap.Count; i++) {
      Thought_Memory mem = snap[i];
      if (mem.def == def && predicate(mem)) {
        (toRemove ??= new List<Thought_Memory>(4)).Add(mem);
      }
    }
    if (toRemove == null) {
      return false;
    }

    Lock gate = MemoryLocks.GetOrCreateValue(__instance);
    gate.Enter();
    try {
      List<Thought_Memory> current =
        Volatile.Read(ref _memMemoriesRef!(__instance));
      List<Thought_Memory>? next = null;
      for (int i = 0; i < current.Count; i++) {
        Thought_Memory mem = current[i];
        if (ContainsMemoryReference(toRemove, mem)) {
          if (next == null) {
            next = new List<Thought_Memory>(current.Count - 1);
            for (int j = 0; j < i; j++) {
              next.Add(current[j]);
            }
          }
        } else {
          next?.Add(mem);
        }
      }
      if (next != null) {
        Volatile.Write(ref _memMemoriesRef(__instance), next);
      }
    } finally {
      gate.Exit();
    }
    return false;
  }

  private static bool ContainsMemoryReference(
    List<Thought_Memory> list,
    Thought_Memory candidate) {
    for (int i = 0; i < list.Count; i++) {
      if (ReferenceEquals(list[i], candidate)) {
        return true;
      }
    }
    return false;
  }

  // ---- Wait-free single-snapshot read prefixes ----

  private static bool PrefixMemoryThoughtInterval(
    MemoryThoughtHandler __instance) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    for (int i = 0; i < list.Count; i++) {
      list[i].ThoughtInterval();
    }
    _memRemoveExpired!(__instance);
    return false;
  }

  private static bool PrefixOldestMemoryInGroup(
    MemoryThoughtHandler __instance,
    Thought_Memory group,
    ref Thought_Memory? __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    Thought_Memory? result = null;
    int maxAge = -9999;
    for (int i = 0; i < list.Count; i++) {
      Thought_Memory mem = list[i];
      if (mem.GroupsWith(group) && mem.age > maxAge) {
        result = mem;
        maxAge = mem.age;
      }
    }
    __result = result;
    return false;
  }

  private static bool PrefixOldestMemoryOfDef(
    MemoryThoughtHandler __instance,
    ThoughtDef def,
    ref Thought_Memory? __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    Thought_Memory? result = null;
    int maxAge = -9999;
    for (int i = 0; i < list.Count; i++) {
      Thought_Memory mem = list[i];
      if (mem.def == def && mem.age > maxAge) {
        result = mem;
        maxAge = mem.age;
      }
    }
    __result = result;
    return false;
  }

  private static bool PrefixNumMemoriesInGroup(
    MemoryThoughtHandler __instance,
    Thought_Memory group,
    ref int __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    int total = 0;
    for (int i = 0; i < list.Count; i++) {
      if (list[i].GroupsWith(group)) {
        total++;
      }
    }
    __result = total;
    return false;
  }

  private static bool PrefixNumMemoriesOfDef(
    MemoryThoughtHandler __instance,
    ThoughtDef def,
    ref int __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    int total = 0;
    for (int i = 0; i < list.Count; i++) {
      if (list[i].def == def) {
        total++;
      }
    }
    __result = total;
    return false;
  }

  private static bool PrefixGetFirstMemoryOfDef(
    MemoryThoughtHandler __instance,
    ThoughtDef def,
    ref Thought_Memory? __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    for (int i = 0; i < list.Count; i++) {
      Thought_Memory mem = list[i];
      if (mem.def == def) {
        __result = mem;
        return false;
      }
    }
    __result = null;
    return false;
  }

  private static bool PrefixAnyMemoryConcerns(
    MemoryThoughtHandler __instance,
    Pawn otherPawn,
    ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    for (int i = 0; i < list.Count; i++) {
      if (list[i].otherPawn == otherPawn) {
        __result = true;
        return false;
      }
    }
    __result = false;
    return false;
  }

  private static bool PrefixGetMoodThoughtsFor(
    ThoughtHandler __instance,
    ThoughtDef def,
    List<Thought> thoughts) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    thoughts.Clear();
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance.memories));
    for (int i = 0; i < list.Count; i++) {
      Thought_Memory mem = list[i];
      if (mem.def == def && mem.MoodOffset() != 0f) {
        thoughts.Add(mem);
      }
    }
    __instance.situational.AppendMoodThoughts(def, thoughts);
    return false;
  }

  private static bool PrefixGetAllMoodThoughts(
    ThoughtHandler __instance,
    List<Thought> outThoughts) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    outThoughts.Clear();
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance.memories));
    for (int i = 0; i < list.Count; i++) {
      Thought_Memory mem = list[i];
      if (mem.MoodOffset() != 0f) {
        outThoughts.Add(mem);
      }
    }
    __instance.situational.AppendMoodThoughts(outThoughts);
    return false;
  }

  private static bool PrefixGetSocialThoughts(
    ThoughtHandler __instance,
    Pawn otherPawn,
    List<ISocialThought> outThoughts) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    outThoughts.Clear();
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance.memories));
    for (int i = 0; i < list.Count; i++) {
      Thought_Memory mem = list[i];
      if (mem is ISocialThought social && social.OtherPawn() == otherPawn) {
        outThoughts.Add(social);
      }
    }
    __instance.situational.AppendSocialThoughts(otherPawn, outThoughts);
    return false;
  }
}
