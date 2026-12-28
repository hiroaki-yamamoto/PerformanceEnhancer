using System.Collections.Frozen;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using RimWorld;
using Verse;
using Verse.AI;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Thread-local scratch isolation for <see cref="WorkGiver_DoBill"/>
/// ingredient searching and <see cref="JobFailReason"/>, plus Level 3 leaf
/// RW snapshot guards for <see cref="HaulDestinationManager"/> haul sources
/// and <see cref="BillStack"/> so bill checks and ingredient searches run
/// concurrently outside <c>SimulationLock</c>.
/// </summary>
internal static partial class ParallelHazardGuards {
  // Level 3 pure leaf RW locks (never acquire Level 1, Level 2, or another
  // Level 3 lock; writers acquire Level 1 -> Level 3 write).
  private static readonly ReaderWriterLockSlim HaulSourcesLock =
    new(LockRecursionPolicy.SupportsRecursion);
  private static readonly ReaderWriterLockSlim BillStackLock =
    new(LockRecursionPolicy.SupportsRecursion);

  private static readonly ConditionalWeakTable<
    HaulDestinationManager,
    ListSnapshotCache<IHaulSource>> HaulSourcesSnapshots = new();
  private static readonly ConditionalWeakTable<
    BillStack,
    ListSnapshotCache<Bill>> BillStackSnapshots = new();

  // Captured vanilla WorkGiver_DoBill static scratch instances (initialized
  // once during PatchWorkGiverDoBillSafety).
  private static List<IngredientCount>? _vanillaDoBillMissingIngredients;
  private static List<Thing>? _vanillaDoBillTmpMissingUnique;
  private static List<Thing>? _vanillaDoBillRelevantThings;
  private static HashSet<Thing>? _vanillaDoBillProcessedThings;
  private static List<Thing>? _vanillaDoBillNewRelevantThings;
  private static List<Thing>? _vanillaDoBillTmpMedicine;
  private static object? _vanillaDoBillAvailableCounts;
  private static Func<object>? _createDoBillAvailableCounts;
  private static FieldInfo? _doBillAvailableCountsField;
  private static FieldInfo? _doBillChosenIngThingsField;
  private static Action<object>? _clearDoBillAvailableCounts;

  private static AccessTools.FieldRef<WorkGiver_DoBill, List<ThingCount>>?
    _doBillChosenIngThingsRef;
  private static AccessTools.FieldRef<
    HaulDestinationManager, List<IHaulSource>>? _haulSourcesListRef;
  private static AccessTools.FieldRef<BillStack, List<Bill>>?
    _billStackListRef;

  private static FrozenDictionary<FieldInfo, MethodInfo>
    _doBillStaticScratchMap = FrozenDictionary<FieldInfo, MethodInfo>.Empty;

  private static bool _doBillScratchIsolated;
  private static bool _doBillJobOnThingSafe;

  // Per-worker thread-local WorkGiver_DoBill scratch buffers.
  [ThreadStatic]
  private static List<IngredientCount>? _workerDoBillMissingIngredients;
  [ThreadStatic]
  private static List<Thing>? _workerDoBillTmpMissingUnique;
  [ThreadStatic]
  private static List<Thing>? _workerDoBillRelevantThings;
  [ThreadStatic]
  private static HashSet<Thing>? _workerDoBillProcessedThings;
  [ThreadStatic]
  private static List<Thing>? _workerDoBillNewRelevantThings;
  [ThreadStatic]
  private static List<Thing>? _workerDoBillTmpMedicine;
  [ThreadStatic]
  private static object? _workerDoBillAvailableCounts;
  [ThreadStatic]
  private static List<ThingCount>? _workerDoBillChosenIngThings;

  // Per-worker thread-local JobFailReason state.
  [ThreadStatic]
  private static string? _workerJobFailReason;
  [ThreadStatic]
  private static string? _workerJobFailCustomJobString;
  [ThreadStatic]
  private static bool _workerJobFailSilent;

  private static void ClearDoBillCaches() {
    HaulSourcesSnapshots.Clear();
    BillStackSnapshots.Clear();
  }

  private static void ClearWorkerDoBillBuffers() {
    ClearList(_workerDoBillMissingIngredients);
    ClearList(_workerDoBillTmpMissingUnique);
    ClearList(_workerDoBillRelevantThings);
    ClearHashSet(_workerDoBillProcessedThings);
    ClearList(_workerDoBillNewRelevantThings);
    ClearList(_workerDoBillTmpMedicine);
    ClearList(_workerDoBillChosenIngThings);
    if (_workerDoBillAvailableCounts != null &&
        _clearDoBillAvailableCounts != null) {
      _clearDoBillAvailableCounts(_workerDoBillAvailableCounts);
    }
    _workerJobFailReason = null;
    _workerJobFailCustomJobString = null;
    _workerJobFailSilent = false;
  }

  private static int PatchWorkGiverDoBillSafety(Harmony harmony) {
    _doBillScratchIsolated = false;
    _doBillJobOnThingSafe = false;

    int count = 0;
    count += PatchJobFailReasonTls(harmony);
    bool haulSourcesSafe = PatchHaulSourcesConcurrentSafety(
      harmony, ref count);
    bool billStackSafe = PatchBillStackConcurrentSafety(harmony, ref count);

    bool scratchOk = PatchDoBillScratchBuffers(harmony, ref count);
    _doBillScratchIsolated = scratchOk && haulSourcesSafe;
    _doBillJobOnThingSafe = _doBillScratchIsolated && billStackSafe;
    return count;
  }

  private static int PatchDoBillSearchLockIfNeeded(
    Harmony harmony,
    Type doBill,
    string methodName) {
    int count = 0;
    foreach (MethodInfo method in AccessTools.GetDeclaredMethods(doBill)) {
      if (method.Name != methodName ||
          method.IsAbstract ||
          method.IsGenericMethodDefinition) {
        continue;
      }
      if (!_doBillScratchIsolated ||
          HarmonyPatchHelper.HasForeignPatches(method)) {
        harmony.Patch(
          method,
          prefix: new HarmonyMethod(
            typeof(ParallelHazardGuards), nameof(EnterSimulationLock)) {
            priority = Priority.First
          },
          finalizer: new HarmonyMethod(
            typeof(ParallelHazardGuards), nameof(ExitSimulationLock)) {
            priority = Priority.Last
          });
        count++;
      }
    }
    return count;
  }

  private static int PatchDoBillJobOnThingLockIfNeeded(Harmony harmony) {
    Type doBill = typeof(WorkGiver_DoBill);
    MethodInfo? startBill = AccessTools.Method(
      doBill, "StartOrResumeBillJob",
      new[] { typeof(Pawn), typeof(IBillGiver), typeof(bool) });
    bool startHasForeign = startBill != null &&
      HarmonyPatchHelper.HasForeignPatches(startBill);

    int count = 0;
    foreach (MethodInfo method in AccessTools.GetDeclaredMethods(doBill)) {
      if (method.Name != nameof(WorkGiver_DoBill.JobOnThing) ||
          method.IsAbstract ||
          method.IsGenericMethodDefinition) {
        continue;
      }
      if (!_doBillJobOnThingSafe ||
          startHasForeign ||
          HarmonyPatchHelper.HasForeignPatches(method)) {
        harmony.Patch(
          method,
          prefix: new HarmonyMethod(
            typeof(ParallelHazardGuards), nameof(EnterSimulationLock)) {
            priority = Priority.First
          },
          finalizer: new HarmonyMethod(
            typeof(ParallelHazardGuards), nameof(ExitSimulationLock)) {
            priority = Priority.Last
          });
        count++;
      }
    }
    return count;
  }

  // ---- WorkGiver_DoBill scratch TLS isolation ----

  private static bool PatchDoBillScratchBuffers(
    Harmony harmony,
    ref int count) {
    Type doBill = typeof(WorkGiver_DoBill);
    var map = new Dictionary<FieldInfo, MethodInfo>(6);

    TryBindScratch<List<IngredientCount>>(
      doBill, "missingIngredients",
      ref _vanillaDoBillMissingIngredients,
      nameof(GetDoBillMissingIngredients), map);
    TryBindScratch<List<Thing>>(
      doBill, "tmpMissingUniqueIngredients",
      ref _vanillaDoBillTmpMissingUnique,
      nameof(GetDoBillTmpMissingUnique), map);
    TryBindScratch<List<Thing>>(
      doBill, "relevantThings",
      ref _vanillaDoBillRelevantThings,
      nameof(GetDoBillRelevantThings), map);
    TryBindScratch<HashSet<Thing>>(
      doBill, "processedThings",
      ref _vanillaDoBillProcessedThings,
      nameof(GetDoBillProcessedThings), map);
    TryBindScratch<List<Thing>>(
      doBill, "newRelevantThings",
      ref _vanillaDoBillNewRelevantThings,
      nameof(GetDoBillNewRelevantThings), map);
    TryBindScratch<List<Thing>>(
      doBill, "tmpMedicine",
      ref _vanillaDoBillTmpMedicine,
      nameof(GetDoBillTmpMedicine), map);

    Volatile.Write(ref _doBillStaticScratchMap, map.ToFrozenDictionary());

    // Bind private nested WorkGiver_DoBill+DefCountList (availableCounts).
    FieldInfo? availField = AccessTools.Field(doBill, "availableCounts");
    object? availVanilla = availField?.GetValue(null);
    if (availField == null || availVanilla == null) {
      return false;
    }
    Type defCountType = availField.FieldType;
    MethodInfo? clearMethod = AccessTools.Method(
      defCountType, "Clear", Type.EmptyTypes);
    ConstructorInfo? ctor = AccessTools.Constructor(
      defCountType, Type.EmptyTypes);
    if (clearMethod == null || ctor == null) {
      return false;
    }
    _doBillAvailableCountsField = availField;
    _createDoBillAvailableCounts = EmitCtorDelegate(
      ctor, "PE_NewDoBillDefCountList");
    _vanillaDoBillAvailableCounts = availVanilla;
    _clearDoBillAvailableCounts = CompileClearAction(
      defCountType, clearMethod);

    // Bind singleton instance scratch field chosenIngThings.
    FieldInfo? chosenField = AccessTools.Field(doBill, "chosenIngThings");
    if (chosenField == null ||
        chosenField.FieldType != typeof(List<ThingCount>)) {
      return false;
    }
    _doBillChosenIngThingsField = chosenField;
    _doBillChosenIngThingsRef =
      AccessTools.FieldRefAccess<WorkGiver_DoBill, List<ThingCount>>(
        "chosenIngThings");

    if (map.Count < 6) {
      return false;
    }

    var transpiler = new HarmonyMethod(
      typeof(ParallelHazardGuards), nameof(TranspileDoBillScratchFields));

    // Patch TryFindBestIngredientsHelper and its region-processor closure.
    MethodInfo? helper = AccessTools.Method(
      doBill,
      "TryFindBestIngredientsHelper",
      new[] {
        typeof(Predicate<Thing>),
        typeof(Predicate<List<Thing>>),
        typeof(List<IngredientCount>),
        typeof(Pawn),
        typeof(Thing),
        typeof(List<ThingCount>),
        typeof(float)
      });
    if (helper == null) {
      return false;
    }
    harmony.Patch(helper, transpiler: transpiler);
    count++;

    int closurePatched = 0;
    Type[] nested = doBill.GetNestedTypes(
      BindingFlags.NonPublic | BindingFlags.Public);
    for (int i = 0; i < nested.Length; i++) {
      foreach (MethodInfo m in AccessTools.GetDeclaredMethods(nested[i])) {
        if (!m.IsAbstract &&
            !m.IsGenericMethodDefinition &&
            m.Name.Contains(
              "TryFindBestIngredientsHelper", StringComparison.Ordinal)) {
          harmony.Patch(m, transpiler: transpiler);
          closurePatched++;
          count++;
        }
      }
    }
    if (closurePatched == 0) {
      return false;
    }

    // Patch AddEveryMedicineToRelevantThings (tmpMedicine).
    int medCount = HarmonyPatchHelper.PatchAllOverloads(
      harmony, doBill, "AddEveryMedicineToRelevantThings",
      typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileDoBillScratchFields));
    count += medCount;
    if (medCount == 0) {
      return false;
    }

    // Patch TryFindBestIngredientsInSet_NoMixHelper (availableCounts).
    int noMixCount = HarmonyPatchHelper.PatchAllOverloads(
      harmony, doBill, "TryFindBestIngredientsInSet_NoMixHelper",
      typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileDoBillScratchFields));
    count += noMixCount;
    if (noMixCount == 0) {
      return false;
    }

    // Patch StartOrResumeBillJob (missingIngredients,
    // tmpMissingUniqueIngredients, chosenIngThings).
    int startCount = HarmonyPatchHelper.PatchAllOverloads(
      harmony, doBill, "StartOrResumeBillJob",
      typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileDoBillScratchFields));
    count += startCount;
    if (startCount == 0) {
      return false;
    }

    return true;
  }

  private static Action<object> CompileClearAction(
    Type targetType,
    MethodInfo clearMethod) {
    var dm = new DynamicMethod(
      "PE_ClearDoBillDefCountList",
      typeof(void),
      new[] { typeof(object) },
      targetType,
      skipVisibility: true);
    ILGenerator il = dm.GetILGenerator();
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Castclass, targetType);
    il.Emit(OpCodes.Callvirt, clearMethod);
    il.Emit(OpCodes.Ret);
    return dm.CreateDelegate<Action<object>>();
  }

  private static IEnumerable<CodeInstruction> TranspileDoBillScratchFields(
    IEnumerable<CodeInstruction> instructions) {
    FrozenDictionary<FieldInfo, MethodInfo> staticMap =
      Volatile.Read(ref _doBillStaticScratchMap);
    FieldInfo? availField = _doBillAvailableCountsField;
    Type? availType = availField?.FieldType;
    FieldInfo? chosenField = _doBillChosenIngThingsField;

    MethodInfo availGetter = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(GetDoBillAvailableCounts));
    MethodInfo chosenGetter = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(GetDoBillChosenIngThings));

    foreach (CodeInstruction instr in instructions) {
      if (instr.opcode == OpCodes.Ldsfld && instr.operand is FieldInfo sf) {
        if (staticMap.TryGetValue(sf, out MethodInfo? getter)) {
          yield return new CodeInstruction(OpCodes.Call, getter) {
            labels = instr.labels,
            blocks = instr.blocks
          };
          continue;
        }
        if (availField != null && availType != null &&
            Equals(sf, availField)) {
          yield return new CodeInstruction(OpCodes.Call, availGetter) {
            labels = instr.labels,
            blocks = instr.blocks
          };
          yield return new CodeInstruction(OpCodes.Castclass, availType);
          continue;
        }
      } else if (instr.opcode == OpCodes.Ldfld &&
                 instr.operand is FieldInfo instField &&
                 chosenField != null &&
                 Equals(instField, chosenField)) {
        yield return new CodeInstruction(OpCodes.Call, chosenGetter) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
  }

  private static List<IngredientCount> GetDoBillMissingIngredients() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerDoBillMissingIngredients ??= new List<IngredientCount>())
      : _vanillaDoBillMissingIngredients!;

  private static List<Thing> GetDoBillTmpMissingUnique() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerDoBillTmpMissingUnique ??= new List<Thing>())
      : _vanillaDoBillTmpMissingUnique!;

  private static List<Thing> GetDoBillRelevantThings() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerDoBillRelevantThings ??= new List<Thing>())
      : _vanillaDoBillRelevantThings!;

  private static HashSet<Thing> GetDoBillProcessedThings() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerDoBillProcessedThings ??= new HashSet<Thing>())
      : _vanillaDoBillProcessedThings!;

  private static List<Thing> GetDoBillNewRelevantThings() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerDoBillNewRelevantThings ??= new List<Thing>())
      : _vanillaDoBillNewRelevantThings!;

  private static List<Thing> GetDoBillTmpMedicine() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerDoBillTmpMedicine ??= new List<Thing>())
      : _vanillaDoBillTmpMedicine!;

  private static object GetDoBillAvailableCounts() =>
    ParallelTickContext.IsWorkerThread
      ? (_workerDoBillAvailableCounts ??= _createDoBillAvailableCounts!())
      : _vanillaDoBillAvailableCounts!;

  private static List<ThingCount> GetDoBillChosenIngThings(
    WorkGiver_DoBill instance) =>
    ParallelTickContext.IsWorkerThread
      ? (_workerDoBillChosenIngThings ??= new List<ThingCount>())
      : _doBillChosenIngThingsRef!(instance);

  // ---- JobFailReason TLS isolation (lock-free) ----

  private static int PatchJobFailReasonTls(Harmony harmony) {
    Type jfr = typeof(JobFailReason);
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    count += HarmonyPatchHelper.PatchOptional(
      harmony, jfr, "get_Reason", Type.EmptyTypes, patch,
      prefix: nameof(PrefixJobFailReasonGetReason),
      prefixPriority: Priority.First);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, jfr, "get_HaveReason", Type.EmptyTypes, patch,
      prefix: nameof(PrefixJobFailReasonGetHaveReason),
      prefixPriority: Priority.First);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, jfr, "get_Silent", Type.EmptyTypes, patch,
      prefix: nameof(PrefixJobFailReasonGetSilent),
      prefixPriority: Priority.First);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, jfr, "get_CustomJobString", Type.EmptyTypes, patch,
      prefix: nameof(PrefixJobFailReasonGetCustomJobString),
      prefixPriority: Priority.First);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, jfr, nameof(JobFailReason.Is),
      new[] { typeof(string), typeof(string) }, patch,
      prefix: nameof(PrefixJobFailReasonIs),
      prefixPriority: Priority.First);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, jfr, nameof(JobFailReason.IsSilent), Type.EmptyTypes, patch,
      prefix: nameof(PrefixJobFailReasonIsSilent),
      prefixPriority: Priority.First);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, jfr, nameof(JobFailReason.Clear), Type.EmptyTypes, patch,
      prefix: nameof(PrefixJobFailReasonClear),
      prefixPriority: Priority.First);
    return count;
  }

  private static bool PrefixJobFailReasonGetReason(ref string? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    __result = _workerJobFailReason;
    return false;
  }

  private static bool PrefixJobFailReasonGetHaveReason(ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    __result = _workerJobFailReason != null;
    return false;
  }

  private static bool PrefixJobFailReasonGetSilent(ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    __result = _workerJobFailSilent;
    return false;
  }

  private static bool PrefixJobFailReasonGetCustomJobString(
    ref string? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    __result = _workerJobFailCustomJobString;
    return false;
  }

  private static bool PrefixJobFailReasonIs(
    string? reason,
    string? customJobString) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    _workerJobFailReason = reason;
    _workerJobFailCustomJobString = customJobString;
    return false;
  }

  private static bool PrefixJobFailReasonIsSilent() {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    _workerJobFailSilent = true;
    return false;
  }

  private static bool PrefixJobFailReasonClear() {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    _workerJobFailReason = null;
    _workerJobFailCustomJobString = null;
    _workerJobFailSilent = false;
    return false;
  }

  // ---- Level 3: HaulDestinationManager.AllHaulSourcesListForReading ----

  private static bool PatchHaulSourcesConcurrentSafety(
    Harmony harmony,
    ref int count) {
    Type hdm = typeof(HaulDestinationManager);
    if (AccessTools.Field(hdm, "allHaulSourcesInOrder") == null) {
      return false;
    }
    _haulSourcesListRef =
      AccessTools.FieldRefAccess<HaulDestinationManager, List<IHaulSource>>(
        "allHaulSourcesInOrder");

    int writers = 0;
    writers += PatchWrappedGuardByName(
      harmony, hdm, nameof(HaulDestinationManager.AddHaulSource),
      new[] { typeof(IHaulSource) },
      nameof(EnterSimAndHaulSourcesWrite),
      nameof(ExitSimAndHaulSourcesWrite));
    writers += PatchWrappedGuardByName(
      harmony, hdm, nameof(HaulDestinationManager.RemoveHaulSource),
      new[] { typeof(IHaulSource) },
      nameof(EnterSimAndHaulSourcesWrite),
      nameof(ExitSimAndHaulSourcesWrite));
    writers += PatchWrappedGuardByName(
      harmony, hdm,
      nameof(HaulDestinationManager.Notify_HaulDestinationChangedPriority),
      Type.EmptyTypes,
      nameof(EnterSimAndHaulSourcesWrite),
      nameof(ExitSimAndHaulSourcesWrite));

    int readers = 0;
    readers += HarmonyPatchHelper.PatchOptional(
      harmony, hdm, "get_AllHaulSourcesListForReading", Type.EmptyTypes,
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixGetAllHaulSourcesListForReading),
      prefixPriority: Priority.First);

    count += writers + readers;
    return writers == 3 && readers == 1;
  }

  private static void EnterSimAndHaulSourcesWrite(
    HaulDestinationManager __instance,
    out bool __state) {
    EnterLevel1AndWrite(HaulSourcesLock, out __state);
    InvalidateSnapshot(HaulSourcesSnapshots, __instance);
  }

  private static void ExitSimAndHaulSourcesWrite(
    HaulDestinationManager __instance,
    bool __state) {
    try {
      InvalidateSnapshot(HaulSourcesSnapshots, __instance);
    } finally {
      ExitLevel1AndWrite(HaulSourcesLock, __state);
    }
  }

  private static bool PrefixGetAllHaulSourcesListForReading(
    HaulDestinationManager __instance,
    ref List<IHaulSource> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    HaulSourcesLock.EnterReadLock();
    try {
      List<IHaulSource> live = _haulSourcesListRef!(__instance);
      __result = HaulSourcesSnapshots
        .GetOrCreateValue(__instance)
        .GetOrCreate(live);
      return false;
    } finally {
      HaulSourcesLock.ExitReadLock();
    }
  }

  // ---- Level 3: BillStack leaf RW lock + deferred incompletable cleanup ----

  private static bool PatchBillStackConcurrentSafety(
    Harmony harmony,
    ref int count) {
    Type bs = typeof(BillStack);
    if (AccessTools.Field(bs, "bills") == null) {
      return false;
    }
    _billStackListRef =
      AccessTools.FieldRefAccess<BillStack, List<Bill>>("bills");

    int writers = 0;
    writers += PatchWrappedGuardByName(
      harmony, bs, nameof(BillStack.AddBill), new[] { typeof(Bill) },
      nameof(EnterSimAndBillStackWrite),
      nameof(ExitSimAndBillStackWrite));
    writers += PatchWrappedGuardByName(
      harmony, bs, nameof(BillStack.Delete), new[] { typeof(Bill) },
      nameof(EnterSimAndBillStackWrite),
      nameof(ExitSimAndBillStackWrite));
    writers += PatchWrappedGuardByName(
      harmony, bs, nameof(BillStack.Clear), Type.EmptyTypes,
      nameof(EnterSimAndBillStackWrite),
      nameof(ExitSimAndBillStackWrite));
    writers += PatchWrappedGuardByName(
      harmony, bs, nameof(BillStack.Reorder),
      new[] { typeof(Bill), typeof(int) },
      nameof(EnterSimAndBillStackWrite),
      nameof(ExitSimAndBillStackWrite));

    int removePatch = HarmonyPatchHelper.PatchOptional(
      harmony, bs, nameof(BillStack.RemoveIncompletableBills), Type.EmptyTypes,
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixBillStackRemoveIncompletableBills),
      finalizer: nameof(ExitSimAndBillStackWrite),
      prefixPriority: Priority.First,
      finalizerPriority: Priority.Last);

    int readers = 0;
    readers += HarmonyPatchHelper.PatchOptional(
      harmony, bs, "get_AnyShouldDoNow", Type.EmptyTypes,
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixBillStackAnyShouldDoNow),
      prefixPriority: Priority.First);
    readers += HarmonyPatchHelper.PatchOptional(
      harmony, bs, "get_FirstShouldDoNow", Type.EmptyTypes,
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixBillStackFirstShouldDoNow),
      prefixPriority: Priority.First);

    count += writers + removePatch + readers;
    return writers == 4 && removePatch == 1 && readers == 2;
  }

  private static void EnterSimAndBillStackWrite(
    BillStack __instance,
    out bool __state) {
    EnterLevel1AndWrite(BillStackLock, out __state);
    InvalidateSnapshot(BillStackSnapshots, __instance);
  }

  private static void ExitSimAndBillStackWrite(
    BillStack __instance,
    bool __state) {
    try {
      InvalidateSnapshot(BillStackSnapshots, __instance);
    } finally {
      ExitLevel1AndWrite(BillStackLock, __state);
    }
  }

  private static List<Bill> SnapshotBillStack(BillStack stack) {
    BillStackLock.EnterReadLock();
    try {
      List<Bill> live = _billStackListRef!(stack);
      return BillStackSnapshots
        .GetOrCreateValue(stack)
        .GetOrCreate(live);
    } finally {
      BillStackLock.ExitReadLock();
    }
  }

  private static bool PrefixBillStackRemoveIncompletableBills(
    BillStack __instance,
    out bool __state) {
    __state = false;
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      if (__instance != null) {
        InvalidateSnapshot(BillStackSnapshots, __instance);
      }
      return true;
    }

    // Read a snapshot outside SimulationLock; skip completely when every bill
    // is still completable (the common case), otherwise defer deletion to the
    // main thread so concurrent JobOnThing loops never see list mutations.
    List<Bill> snapshot = SnapshotBillStack(__instance);
    for (int i = snapshot.Count - 1; i >= 0; i--) {
      Bill bill = snapshot[i];
      if (bill != null && !bill.CompletableEver) {
        ParallelPawnTickModule.CommitQueue.Enqueue(() => {
          if (__instance.billGiver is Thing { Destroyed: true }) {
            return;
          }
          __instance.RemoveIncompletableBills();
        });
        return false;
      }
    }
    return false;
  }

  private static bool PrefixBillStackAnyShouldDoNow(
    BillStack __instance,
    ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Bill> snapshot = SnapshotBillStack(__instance);
    for (int i = 0; i < snapshot.Count; i++) {
      Bill bill = snapshot[i];
      if (bill != null && bill.ShouldDoNow()) {
        __result = true;
        return false;
      }
    }
    __result = false;
    return false;
  }

  private static bool PrefixBillStackFirstShouldDoNow(
    BillStack __instance,
    ref Bill? __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Bill> snapshot = SnapshotBillStack(__instance);
    for (int i = 0; i < snapshot.Count; i++) {
      Bill bill = snapshot[i];
      if (bill != null && bill.ShouldDoNow()) {
        __result = bill;
        return false;
      }
    }
    __result = null;
    return false;
  }
}
