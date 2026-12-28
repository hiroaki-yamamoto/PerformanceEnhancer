using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using RimWorld;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Lock-free read fast paths and per-instance immutable snapshot caching for
/// <see cref="Pawn_WorkSettings"/> priority lookups and ordered
/// <see cref="WorkGiver"/> lists. Falls back to <c>SimulationLock</c> when
/// foreign Harmony patches (such as WorkRoles) are attached.
/// </summary>
internal static partial class ParallelHazardGuards {
  private struct WorkTypeSortEntry {
    public WorkTypeDef Def;
    public int Priority;
    public float Key;
  }

  private readonly struct WorkSettingsBuildState {
    public readonly Pawn_WorkSettings Settings;
    public readonly DefMap<WorkTypeDef, int> Priorities;
    public readonly bool CopyLiveIfClean;

    public WorkSettingsBuildState(
      Pawn_WorkSettings settings,
      DefMap<WorkTypeDef, int> priorities,
      bool copyLiveIfClean) {
      Settings = settings;
      Priorities = priorities;
      CopyLiveIfClean = copyLiveIfClean;
    }
  }

  // Match RimWorld 1.7.5041 Pawn_WorkSettings.CacheWorkGiversInOrder
  // constants (initial emergency priority ceiling and sort bucket stride).
  private const int WorkSettingsMaxEmergencyPriorityInit = 999;
  private const int WorkSettingsPrioritySortStride = 100000;
  private const int WorkSettingsPriorityBase = 4;

  private static readonly List<WorkGiver> EmptyWorkGiverList = new(0);

  private static readonly ConditionalWeakTable<
    Pawn_WorkSettings,
    DualListSnapshotCache<WorkGiver>> WorkSettingsSnapshots = new();

  private static AccessTools.FieldRef<Pawn_WorkSettings, Pawn?>?
    _workSettingsPawnRef;
  private static AccessTools.FieldRef<
    Pawn_WorkSettings, DefMap<WorkTypeDef, int>?>? _workSettingsPrioritiesRef;
  private static AccessTools.FieldRef<Pawn_WorkSettings, bool>?
    _workSettingsDirtyRef;
  private static AccessTools.FieldRef<Pawn_WorkSettings, List<WorkGiver>>?
    _workSettingsEmergRef;
  private static AccessTools.FieldRef<Pawn_WorkSettings, List<WorkGiver>>?
    _workSettingsNormalRef;

  private static bool _workSettingsFastPathBound;

  [ThreadStatic]
  private static List<WorkTypeSortEntry>? _workerWorkTypeSortBuffer;

  private static void ClearWorkSettingsCaches() {
    WorkSettingsSnapshots.Clear();
  }

  private static void ClearWorkerWorkSettingsBuffers() {
    List<WorkTypeSortEntry>? sortBuf = _workerWorkTypeSortBuffer;
    if (sortBuf != null && sortBuf.Count > 0) {
      sortBuf.Clear();
    }
  }

  private static void PreloadWorkGiverWorkers() {
    // WorkGiverDef.Worker lazily allocates workerInt before assigning .def,
    // so concurrent first reads in Pawn_WorkSettings.CacheWorkGiversInOrder
    // can observe a half-initialized WorkGiver.
    List<WorkGiverDef> workGiverDefs =
      DefDatabase<WorkGiverDef>.AllDefsListForReading;
    for (int i = 0; i < workGiverDefs.Count; i++) {
      WorkGiverDef def = workGiverDefs[i];
      if (def != null) {
        _ = def.Worker;
      }
    }
  }

  private static bool TryBindWorkSettingsFields() {
    Type ws = typeof(Pawn_WorkSettings);
    if (AccessTools.Field(ws, "pawn") == null ||
        AccessTools.Field(ws, "priorities") == null ||
        AccessTools.Field(ws, "workGiversDirty") == null ||
        AccessTools.Field(ws, "workGiversInOrderEmerg") == null ||
        AccessTools.Field(ws, "workGiversInOrderNormal") == null) {
      return false;
    }

    _workSettingsPawnRef =
      AccessTools.FieldRefAccess<Pawn_WorkSettings, Pawn?>("pawn");
    _workSettingsPrioritiesRef = AccessTools.FieldRefAccess<
      Pawn_WorkSettings, DefMap<WorkTypeDef, int>?>("priorities");
    _workSettingsDirtyRef =
      AccessTools.FieldRefAccess<Pawn_WorkSettings, bool>("workGiversDirty");
    _workSettingsEmergRef = AccessTools.FieldRefAccess<
      Pawn_WorkSettings, List<WorkGiver>>("workGiversInOrderEmerg");
    _workSettingsNormalRef = AccessTools.FieldRefAccess<
      Pawn_WorkSettings, List<WorkGiver>>("workGiversInOrderNormal");
    return true;
  }

  private static int PatchWorkSettingsConcurrentSafety(Harmony harmony) {
    Type ws = typeof(Pawn_WorkSettings);
    _workSettingsFastPathBound = TryBindWorkSettingsFields();
    int count = 0;

    MethodInfo? cacheMethod = AccessTools.Method(
      ws, "CacheWorkGiversInOrder", Type.EmptyTypes);
    bool cacheHasForeign = cacheMethod != null &&
      HarmonyPatchHelper.HasForeignPatches(cacheMethod);

    count += PatchWorkSettingsGetter(
      harmony, ws, "get_WorkGiversInOrderNormal",
      cacheHasForeign, isEmergency: false);
    count += PatchWorkSettingsGetter(
      harmony, ws, "get_WorkGiversInOrderEmergency",
      cacheHasForeign, isEmergency: true);
    count += PatchWorkSettingsGetPriority(harmony, ws);
    count += PatchWorkSettingsCacheMethod(harmony, ws, cacheMethod,
      cacheHasForeign);

    // Mutators keep Level 1 SimulationLock (e.g. SetPriority can call
    // Pawn_JobTracker.Notify_WorkTypeDisabled) while BeginWrite/EndWrite
    // fence per-instance snapshot publication on both main and worker runs.
    ReadOnlySpan<string> mutators = new[] {
      nameof(Pawn_WorkSettings.SetPriority),
      nameof(Pawn_WorkSettings.Disable),
      nameof(Pawn_WorkSettings.DisableAll),
      nameof(Pawn_WorkSettings.EnableAndInitialize),
      nameof(Pawn_WorkSettings.EnableAndInitializeIfNotAlreadyInitialized),
      nameof(Pawn_WorkSettings.Notify_DisabledWorkTypesChanged),
      nameof(Pawn_WorkSettings.Notify_UseWorkPrioritiesChanged),
      nameof(Pawn_WorkSettings.ExposeData)
    };
    for (int i = 0; i < mutators.Length; i++) {
      count += PatchAllWrappedGuard(
        harmony,
        ws,
        mutators[i],
        nameof(EnterSimAndWorkSettingsWrite),
        nameof(ExitSimAndWorkSettingsWrite));
    }

    return count;
  }

  private static int PatchWorkSettingsGetter(
    Harmony harmony,
    Type ws,
    string methodName,
    bool cacheHasForeign,
    bool isEmergency) {
    MethodInfo? method = AccessTools.Method(ws, methodName, Type.EmptyTypes);
    if (method == null) {
      return 0;
    }
    if (!_workSettingsFastPathBound ||
        cacheHasForeign ||
        HarmonyPatchHelper.HasForeignPatches(method)) {
      return PatchWrappedSimulationLock(
        harmony, ws, methodName, Type.EmptyTypes);
    }

    string prefixName = isEmergency
      ? nameof(PrefixWorkSettingsGetEmergency)
      : nameof(PrefixWorkSettingsGetNormal);
    return HarmonyPatchHelper.PatchOptional(
      harmony,
      ws,
      methodName,
      Type.EmptyTypes,
      typeof(ParallelHazardGuards),
      prefix: prefixName,
      finalizer: nameof(ExitSimulationLock),
      prefixPriority: Priority.First,
      finalizerPriority: Priority.Last);
  }

  private static int PatchWorkSettingsGetPriority(Harmony harmony, Type ws) {
    MethodInfo? method = AccessTools.Method(
      ws,
      nameof(Pawn_WorkSettings.GetPriority),
      new[] { typeof(WorkTypeDef) });
    if (method == null) {
      return 0;
    }
    if (!_workSettingsFastPathBound ||
        HarmonyPatchHelper.HasForeignPatches(method)) {
      return PatchWrappedSimulationLock(
        harmony,
        ws,
        nameof(Pawn_WorkSettings.GetPriority),
        new[] { typeof(WorkTypeDef) });
    }

    return HarmonyPatchHelper.PatchOptional(
      harmony,
      ws,
      nameof(Pawn_WorkSettings.GetPriority),
      new[] { typeof(WorkTypeDef) },
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixWorkSettingsGetPriority),
      finalizer: nameof(ExitSimulationLock),
      prefixPriority: Priority.First,
      finalizerPriority: Priority.Last);
  }

  private static int PatchWorkSettingsCacheMethod(
    Harmony harmony,
    Type ws,
    MethodInfo? cacheMethod,
    bool cacheHasForeign) {
    if (cacheMethod == null) {
      return 0;
    }
    if (!_workSettingsFastPathBound || cacheHasForeign) {
      return PatchWrappedGuardByName(
        harmony,
        ws,
        "CacheWorkGiversInOrder",
        Type.EmptyTypes,
        nameof(EnterSimAndWorkSettingsWrite),
        nameof(ExitSimAndWorkSettingsWrite));
    }

    return HarmonyPatchHelper.PatchOptional(
      harmony,
      ws,
      "CacheWorkGiversInOrder",
      Type.EmptyTypes,
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixWorkSettingsCache),
      finalizer: nameof(FinalizerWorkSettingsCache),
      prefixPriority: Priority.First,
      finalizerPriority: Priority.Last);
  }

  // ---- Write fencing (Level 1 SimulationLock + per-instance gate) ----

  private readonly struct WorkSettingsWriteState {
    public readonly bool SimAcquired;
    public readonly DualListSnapshotCache<WorkGiver>? Cache;

    public WorkSettingsWriteState(
      bool simAcquired,
      DualListSnapshotCache<WorkGiver>? cache) {
      SimAcquired = simAcquired;
      Cache = cache;
    }
  }

  private static void EnterSimAndWorkSettingsWrite(
    Pawn_WorkSettings? __instance,
    out WorkSettingsWriteState __state) {
    bool simAcquired = false;
    if (ParallelTickContext.IsWorkerThread) {
      SimulationLock.Enter();
      simAcquired = true;
    }

    DualListSnapshotCache<WorkGiver>? cache = null;
    if (__instance != null) {
      if (ParallelTickContext.InParallelPhase) {
        cache = WorkSettingsSnapshots.GetOrCreateValue(__instance);
      } else {
        WorkSettingsSnapshots.TryGetValue(__instance, out cache);
      }
      cache?.BeginWrite();
    }

    __state = new WorkSettingsWriteState(simAcquired, cache);
  }

  private static void ExitSimAndWorkSettingsWrite(
    WorkSettingsWriteState __state) {
    try {
      __state.Cache?.EndWrite();
    } finally {
      if (__state.SimAcquired) {
        SimulationLock.Exit();
      }
    }
  }

  // ---- Lock-free GetPriority fast path ----

  private static bool PrefixWorkSettingsGetPriority(
    Pawn_WorkSettings? __instance,
    WorkTypeDef w,
    ref int __result,
    out bool __state) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      __state = false;
      return true;
    }

    DefMap<WorkTypeDef, int>? priorities =
      _workSettingsPrioritiesRef!(__instance);
    if (priorities == null) {
      // Uninitialized pawn: ConfirmInitializedDebug() triggers
      // EnableAndInitialize(), which must run under SimulationLock.
      SimulationLock.Enter();
      __state = true;
      return true;
    }

    __result = ReadPriorityFast(__instance, priorities, w);
    __state = false;
    return false;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static int ReadPriorityFast(
    Pawn_WorkSettings ws,
    DefMap<WorkTypeDef, int> priorities,
    WorkTypeDef w) {
    int prio = priorities[w];
    if (prio > 0) {
      Pawn? pawn = _workSettingsPawnRef!(ws);
      if (pawn != null &&
          pawn.RaceProps.Humanlike &&
          Find.PlaySettings is { useWorkPriorities: false }) {
        return Pawn_WorkSettings.DefaultPriority;
      }
    }
    return prio;
  }

  // ---- Lock-free WorkGiversInOrder snapshot fast paths ----

  private static bool PrefixWorkSettingsGetNormal(
    Pawn_WorkSettings? __instance,
    ref List<WorkGiver> __result,
    out bool __state) =>
    TryGetWorkGiversSnapshot(
      __instance, isEmergency: false, ref __result, out __state);

  private static bool PrefixWorkSettingsGetEmergency(
    Pawn_WorkSettings? __instance,
    ref List<WorkGiver> __result,
    out bool __state) =>
    TryGetWorkGiversSnapshot(
      __instance, isEmergency: true, ref __result, out __state);

  private static bool TryGetWorkGiversSnapshot(
    Pawn_WorkSettings? ws,
    bool isEmergency,
    ref List<WorkGiver> result,
    out bool simAcquired) {
    if (!ParallelTickContext.IsWorkerThread || ws == null) {
      simAcquired = false;
      return true;
    }

    bool dirty = _workSettingsDirtyRef!(ws);
    DualListSnapshotCache<WorkGiver> cache =
      WorkSettingsSnapshots.GetOrCreateValue(ws);

    if (!dirty) {
      DualListSnapshotCache<WorkGiver>.Snapshot? fast = cache.Current;
      if (fast != null) {
        result = isEmergency ? fast.Secondary : fast.Primary;
        simAcquired = false;
        return false;
      }
    }

    DefMap<WorkTypeDef, int>? priorities = _workSettingsPrioritiesRef!(ws);
    if (priorities == null) {
      // Uninitialized pawn: fall back to SimulationLock so vanilla
      // ConfirmInitializedDebug() can safely initialize priorities.
      SimulationLock.Enter();
      simAcquired = true;
      return true;
    }

    var state = new WorkSettingsBuildState(
      ws, priorities, copyLiveIfClean: !dirty);
    DualListSnapshotCache<WorkGiver>.Snapshot snap = cache.GetOrBuild(
      state,
      BuildWorkGiverSnapshot,
      PublishWorkGiverSnapshot,
      IsWorkSettingsDirty);
    result = isEmergency ? snap.Secondary : snap.Primary;
    simAcquired = false;
    return false;
  }

  private static bool IsWorkSettingsDirty(WorkSettingsBuildState state) =>
    _workSettingsDirtyRef!(state.Settings);

  private static bool AlwaysRebuild(WorkSettingsBuildState _) => true;

  private static bool PrefixWorkSettingsCache(
    Pawn_WorkSettings? __instance,
    out WorkSettingsWriteState __state) {
    if (__instance == null) {
      __state = default;
      return true;
    }
    if (!ParallelTickContext.IsWorkerThread) {
      WorkSettingsSnapshots.TryGetValue(
        __instance, out DualListSnapshotCache<WorkGiver>? mainCache);
      mainCache?.BeginWrite();
      __state = new WorkSettingsWriteState(simAcquired: false, mainCache);
      return true;
    }

    DefMap<WorkTypeDef, int>? priorities =
      _workSettingsPrioritiesRef!(__instance);
    if (priorities == null) {
      SimulationLock.Enter();
      DualListSnapshotCache<WorkGiver> initCache =
        WorkSettingsSnapshots.GetOrCreateValue(__instance);
      initCache.BeginWrite();
      __state = new WorkSettingsWriteState(simAcquired: true, initCache);
      return true;
    }

    DualListSnapshotCache<WorkGiver> cache =
      WorkSettingsSnapshots.GetOrCreateValue(__instance);
    var state = new WorkSettingsBuildState(
      __instance, priorities, copyLiveIfClean: false);
    cache.GetOrBuild(
      state,
      BuildWorkGiverSnapshot,
      PublishWorkGiverSnapshot,
      AlwaysRebuild);
    __state = default;
    return false;
  }

  private static void FinalizerWorkSettingsCache(
    WorkSettingsWriteState __state) {
    try {
      __state.Cache?.EndWrite();
    } finally {
      if (__state.SimAcquired) {
        SimulationLock.Exit();
      }
    }
  }

  // ---- Snapshot construction (exact vanilla 1.7.5041 semantics) ----

  private static DualListSnapshotCache<WorkGiver>.Snapshot
    BuildWorkGiverSnapshot(WorkSettingsBuildState state) {
    Pawn_WorkSettings ws = state.Settings;
    if (state.CopyLiveIfClean && !_workSettingsDirtyRef!(ws)) {
      List<WorkGiver> liveNormal = _workSettingsNormalRef!(ws);
      List<WorkGiver> liveEmerg = _workSettingsEmergRef!(ws);
      return new DualListSnapshotCache<WorkGiver>.Snapshot(
        liveNormal.Count == 0
          ? EmptyWorkGiverList
          : new List<WorkGiver>(liveNormal),
        liveEmerg.Count == 0
          ? EmptyWorkGiverList
          : new List<WorkGiver>(liveEmerg));
    }

    DefMap<WorkTypeDef, int> priorities = state.Priorities;
    List<WorkTypeSortEntry> entries =
      _workerWorkTypeSortBuffer ??= new List<WorkTypeSortEntry>(32);
    entries.Clear();

    try {
      List<WorkTypeDef> allDefs =
        DefDatabase<WorkTypeDef>.AllDefsListForReading;
      int maxEmergencyPrio = WorkSettingsMaxEmergencyPriorityInit;

      for (int i = 0; i < allDefs.Count; i++) {
        WorkTypeDef wt = allDefs[i];
        int prio = ReadPriorityFast(ws, priorities, wt);
        if (prio <= 0) {
          continue;
        }
        if (prio < maxEmergencyPrio && HasNonEmergencyWorkGiver(wt)) {
          maxEmergencyPrio = prio;
        }
        float key = wt.naturalPriority +
          (WorkSettingsPriorityBase - prio) * WorkSettingsPrioritySortStride;
        entries.Add(new WorkTypeSortEntry {
          Def = wt,
          Priority = prio,
          Key = key
        });
      }

      // Stable descending insertion sort matching RimWorld's
      // GenCollection.InsertionSort tie-breaking semantics.
      for (int i = 1; i < entries.Count; i++) {
        WorkTypeSortEntry cur = entries[i];
        int j = i - 1;
        while (j >= 0 && entries[j].Key < cur.Key) {
          entries[j + 1] = entries[j];
          j--;
        }
        entries[j + 1] = cur;
      }

      var emerg = new List<WorkGiver>(16);
      var normal = new List<WorkGiver>(32);

      for (int i = 0; i < entries.Count; i++) {
        WorkTypeSortEntry entry = entries[i];
        List<WorkGiverDef> givers = entry.Def.workGiversByPriority;
        for (int j = 0; j < givers.Count; j++) {
          WorkGiver worker = givers[j].Worker;
          WorkGiverDef def = worker.def;
          int prio = ReferenceEquals(def.workType, entry.Def)
            ? entry.Priority
            : ReadPriorityFast(ws, priorities, def.workType);
          if (def.emergency) {
            if (prio <= maxEmergencyPrio) {
              emerg.Add(worker);
            } else {
              normal.Add(worker);
            }
          } else {
            normal.Add(worker);
          }
        }
      }

      return new DualListSnapshotCache<WorkGiver>.Snapshot(normal, emerg);
    } finally {
      entries.Clear();
    }
  }

  private static void PublishWorkGiverSnapshot(
    WorkSettingsBuildState state,
    DualListSnapshotCache<WorkGiver>.Snapshot snapshot) {
    if (state.CopyLiveIfClean && !_workSettingsDirtyRef!(state.Settings)) {
      return;
    }
    Pawn_WorkSettings ws = state.Settings;
    _workSettingsEmergRef!(ws) = snapshot.Secondary;
    _workSettingsNormalRef!(ws) = snapshot.Primary;
    _workSettingsDirtyRef!(ws) = false;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static bool HasNonEmergencyWorkGiver(WorkTypeDef wt) {
    List<WorkGiverDef> givers = wt.workGiversByPriority;
    for (int i = 0; i < givers.Count; i++) {
      if (!givers[i].emergency) {
        return true;
      }
    }
    return false;
  }
}
