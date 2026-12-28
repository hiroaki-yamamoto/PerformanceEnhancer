using System.Collections.Frozen;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using RimWorld;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Concurrent cached snapshot fast paths and lock-free derived queries for
/// <see cref="MapPawns"/> and spawned-map <see cref="PawnsFinder"/> entry
/// points under Level 2e <c>MapPawnsSpawnedLock</c>. Unspawned and
/// world-level queries remain serialized on Level 1 <c>SimulationLock</c>.
/// </summary>
internal static partial class ParallelHazardGuards {
  private static readonly FrozenSet<string> MapPawnsMutators = new[] {
    nameof(MapPawns.RegisterPawn),
    nameof(MapPawns.DeRegisterPawn),
    nameof(MapPawns.UpdateRegistryForPawn),
    nameof(MapPawns.RegisterShambler),
    nameof(MapPawns.DeregisterShambler)
  }.ToFrozenSet(StringComparer.Ordinal);

  private static readonly List<Pawn> EmptyPawnList = new(0);

  // Per-MapPawns cache of immutable backing list snapshots keyed by live
  // backing list reference (covers pawnsSpawned, prisonersOfColonySpawned,
  // slavesOfColonySpawned, shamblersSpawned, and per-faction lists).
  private static readonly ConditionalWeakTable<
    MapPawns,
    ListSnapshotCache<Pawn>> MapPawnsSpawnedSnapshots = new();

  private static AccessTools.FieldRef<MapPawns, List<Pawn>>?
    _mapPawnsSpawnedRef;
  private static AccessTools.FieldRef<MapPawns, List<Pawn>>?
    _mapPawnsPrisonersSpawnedRef;
  private static AccessTools.FieldRef<MapPawns, List<Pawn>>?
    _mapPawnsSlavesSpawnedRef;
  private static AccessTools.FieldRef<MapPawns, List<Pawn>>?
    _mapPawnsShamblersSpawnedRef;

  private static Func<MapPawns, object?>? _mapPawnsFactionDictGetter;
  private static Func<object, Dictionary<Faction, List<Pawn>>>?
    _factionDictMapGetter;
  private static Func<object, List<Pawn>>? _factionDictNullListGetter;

  private static bool _mapPawnsSpawnedBound;
  private static bool _mapPawnsFactionBound;
  private static bool _pfCanBypassAllSpawned;
  private static bool _pfCanBypassPrisonersSpawned;
  private static bool _pfCanBypassFreeColonistsSpawned;
  private static bool _pfCanBypassFreeColonistsAndPrisonersSpawned;
  private static bool _pfCanBypassColonySubhumansSpawned;
  private static bool _pfCanBypassSpawnedInFaction;

  [ThreadStatic]
  private static int _mapPawnsReadDepth;

  private static void ClearMapPawnsCaches() {
    MapPawnsSpawnedSnapshots.Clear();
  }

  private static bool TryBindMapPawnsFields() {
    Type mp = typeof(MapPawns);
    if (AccessTools.Field(mp, "pawnsSpawned") == null ||
        AccessTools.Field(mp, "prisonersOfColonySpawned") == null ||
        AccessTools.Field(mp, "slavesOfColonySpawned") == null ||
        AccessTools.Field(mp, "shamblersSpawned") == null) {
      return false;
    }

    _mapPawnsSpawnedRef =
      AccessTools.FieldRefAccess<MapPawns, List<Pawn>>("pawnsSpawned");
    _mapPawnsPrisonersSpawnedRef =
      AccessTools.FieldRefAccess<MapPawns, List<Pawn>>(
        "prisonersOfColonySpawned");
    _mapPawnsSlavesSpawnedRef =
      AccessTools.FieldRefAccess<MapPawns, List<Pawn>>(
        "slavesOfColonySpawned");
    _mapPawnsShamblersSpawnedRef =
      AccessTools.FieldRefAccess<MapPawns, List<Pawn>>("shamblersSpawned");

    _mapPawnsFactionBound = TryBindFactionDictionaryFields(mp);
    return true;
  }

  private static bool TryBindFactionDictionaryFields(Type mp) {
    FieldInfo? factionDictField = AccessTools.Field(
      mp, "pawnsInFactionSpawned");
    if (factionDictField == null) {
      return false;
    }

    Type fdType = factionDictField.FieldType;
    FieldInfo? mapField = AccessTools.Field(fdType, "pawnList");
    FieldInfo? nullListField = AccessTools.Field(fdType, "nullFactionPawns");
    if (mapField == null ||
        nullListField == null ||
        mapField.FieldType != typeof(Dictionary<Faction, List<Pawn>>) ||
        nullListField.FieldType != typeof(List<Pawn>)) {
      return false;
    }

    _mapPawnsFactionDictGetter =
      CreateFieldGetter<MapPawns, object?>(factionDictField);
    _factionDictMapGetter =
      CreateFieldGetter<object, Dictionary<Faction, List<Pawn>>>(mapField);
    _factionDictNullListGetter =
      CreateFieldGetter<object, List<Pawn>>(nullListField);
    return true;
  }

  private static Func<TTarget, TField> CreateFieldGetter<TTarget, TField>(
    FieldInfo field) {
    var dm = new DynamicMethod(
      $"PE_Get_{field.DeclaringType?.Name}_{field.Name}",
      typeof(TField),
      new[] { typeof(TTarget) },
      typeof(ParallelHazardGuards).Module,
      skipVisibility: true);

    ILGenerator il = dm.GetILGenerator();
    il.Emit(OpCodes.Ldarg_0);
    if (field.DeclaringType != null &&
        typeof(TTarget) != field.DeclaringType) {
      il.Emit(OpCodes.Castclass, field.DeclaringType);
    }
    il.Emit(OpCodes.Ldfld, field);
    il.Emit(OpCodes.Ret);

    return (Func<TTarget, TField>)dm.CreateDelegate(
      typeof(Func<TTarget, TField>));
  }

  private static int PatchMapPawnsAndPawnsFinder(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    Type mp = typeof(MapPawns);
    int count = 0;

    // Bypass MapPawns.AssertMainThread only on active parallel workers
    // because every public MapPawns entry point is guarded under
    // MapPawnsSpawnedLock or SimulationLock with snapshotted results.
    count += HarmonyPatchHelper.PatchOptional(
      harmony, mp, "AssertMainThread", Type.EmptyTypes, patch,
      prefix: nameof(PrefixAssertMainThread));

    _mapPawnsSpawnedBound = TryBindMapPawnsFields();

    Type[] pawnArgs = { typeof(Pawn) };
    foreach (string mutator in MapPawnsMutators) {
      if (_mapPawnsSpawnedBound) {
        count += PatchWrappedGuardByName(
          harmony, mp, mutator, pawnArgs,
          nameof(EnterSimAndMapPawnsSpawnedWrite),
          nameof(ExitSimAndMapPawnsSpawnedWrite));
      } else {
        count += PatchSimulationLock(harmony, mp, mutator, pawnArgs);
      }
    }

    var simPrefix = new HarmonyMethod(patch, nameof(EnterMapPawnsReadLock)) {
      priority = Priority.First
    };
    var simFinalizer = new HarmonyMethod(
      patch, nameof(ExitMapPawnsReadLock)) {
      priority = Priority.Last
    };
    var pawnListPostfix = new HarmonyMethod(
      patch, nameof(SnapshotPawnListPostfix));
    var pawnReadOnlyPostfix = new HarmonyMethod(
      patch, nameof(SnapshotPawnReadOnlyListPostfix));
    var factionListPostfix = new HarmonyMethod(
      patch, nameof(SnapshotFactionListPostfix));

    HarmonyMethod? ResolvePostfix(Type returnType) {
      if (returnType == typeof(List<Pawn>)) {
        return pawnListPostfix;
      }
      if (returnType == typeof(IReadOnlyList<Pawn>)) {
        return pawnReadOnlyPostfix;
      }
      if (returnType == typeof(List<Faction>)) {
        return factionListPostfix;
      }
      return null;
    }

    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(mp)) {
      if (!m.IsPublic || m.IsStatic || m.IsAbstract ||
          m.IsGenericMethodDefinition || m.Name.StartsWith('<') ||
          m.Name == nameof(MapPawns.LogListedPawns) ||
          MapPawnsMutators.Contains(m.Name)) {
        continue;
      }

      string? fastPrefixName = ResolveMapPawnsFastPrefix(m);
      if (fastPrefixName != null && !HarmonyPatchHelper.HasForeignPatches(m)) {
        harmony.Patch(
          m,
          prefix: new HarmonyMethod(patch, fastPrefixName) {
            priority = Priority.First
          });
        RecordMapPawnsFastPathEnabled(m.Name);
        count++;
        continue;
      }

      harmony.Patch(
        m,
        prefix: simPrefix,
        postfix: ResolvePostfix(m.ReturnType),
        finalizer: simFinalizer);
      count++;
    }

    Type pf = typeof(PawnsFinder);
    count += PatchSimulationLock(
      harmony, pf, nameof(PawnsFinder.Clear), Type.EmptyTypes);
    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(pf)) {
      if (!m.IsPublic || !m.IsStatic || m.IsAbstract ||
          m.IsGenericMethodDefinition || m.Name.StartsWith('<') ||
          m.Name == nameof(PawnsFinder.Clear)) {
        continue;
      }

      string? pfPrefixName = ResolvePawnsFinderFastPrefix(m);
      if (pfPrefixName != null && !HarmonyPatchHelper.HasForeignPatches(m)) {
        harmony.Patch(
          m,
          prefix: new HarmonyMethod(patch, pfPrefixName) {
            priority = Priority.First
          });
        count++;
        continue;
      }

      harmony.Patch(
        m,
        prefix: simPrefix,
        postfix: ResolvePostfix(m.ReturnType),
        finalizer: simFinalizer);
      count++;
    }

    return count;
  }

  private static string? ResolveMapPawnsFastPrefix(MethodInfo m) {
    if (!_mapPawnsSpawnedBound) {
      return null;
    }

    string name = m.Name;
    int paramCount = m.GetParameters().Length;

    if (paramCount == 0) {
      switch (name) {
        case "get_AllPawnsSpawned":
          return nameof(PrefixMapPawnsAllPawnsSpawned);
        case "get_AllPawnsSpawnedCount":
          return nameof(PrefixMapPawnsAllPawnsSpawnedCount);
        case "get_PrisonersOfColonySpawned":
          return nameof(PrefixMapPawnsPrisonersSpawned);
        case "get_PrisonersOfColonySpawnedCount":
          return nameof(PrefixMapPawnsPrisonersSpawnedCount);
        case "get_SlavesOfColonySpawned":
          return nameof(PrefixMapPawnsSlavesSpawned);
        case "get_SpawnedShamblers":
          return nameof(PrefixMapPawnsSpawnedShamblers);
        case "get_SlavesAndPrisonersOfColonySpawned":
          return nameof(PrefixMapPawnsSlavesAndPrisonersSpawned);
        case "get_SlavesAndPrisonersOfColonySpawnedCount":
          return nameof(PrefixMapPawnsSlavesAndPrisonersSpawnedCount);
        case "get_AllHumanlikeSpawned":
          return nameof(PrefixMapPawnsAllHumanlikeSpawned);
        case "get_SpawnedPawnsWithAnyHediff":
          return nameof(PrefixMapPawnsSpawnedWithAnyHediff);
        case "get_SpawnedHumanlikesWithAnyHediff":
          return nameof(PrefixMapPawnsSpawnedHumanlikesWithAnyHediff);
        case "get_SpawnedAnimalsWithAnyHediff":
          return nameof(PrefixMapPawnsSpawnedAnimalsWithAnyHediff);
        case "get_SpawnedHungryPawns":
          return nameof(PrefixMapPawnsSpawnedHungry);
        case "get_SpawnedPawnsWithMiscNeeds":
          return nameof(PrefixMapPawnsSpawnedWithMiscNeeds);
        case "get_SpawnedDownedPawns":
          return nameof(PrefixMapPawnsSpawnedDowned);
        case "get_SpawnedPawnsWhoShouldHaveSurgeryDoneNow":
          return nameof(PrefixMapPawnsSpawnedSurgeryNow);
        case "get_SpawnedPawnsWhoShouldHaveInventoryUnloaded":
          return nameof(PrefixMapPawnsSpawnedInventoryUnload);
      }

      if (_mapPawnsFactionBound) {
        switch (name) {
          case "get_FreeColonistsSpawned":
            return nameof(PrefixMapPawnsFreeColonistsSpawned);
          case "get_FreeColonistsSpawnedCount":
            return nameof(PrefixMapPawnsFreeColonistsSpawnedCount);
          case "get_FreeAdultColonistsSpawned":
            return nameof(PrefixMapPawnsFreeAdultColonistsSpawned);
          case "get_FreeAdultColonistsSpawnedCount":
            return nameof(PrefixMapPawnsFreeAdultColonistsSpawnedCount);
          case "get_FreeColonistsAndPrisonersSpawned":
            return nameof(PrefixMapPawnsFreeColonistsAndPrisonersSpawned);
          case "get_FreeColonistsAndPrisonersSpawnedCount":
            return nameof(
              PrefixMapPawnsFreeColonistsAndPrisonersSpawnedCount);
          case "get_ColonistsSpawnedCount":
            return nameof(PrefixMapPawnsColonistsSpawnedCount);
          case "get_AnyColonistSpawned":
            return nameof(PrefixMapPawnsAnyColonistSpawned);
          case "get_AnyFreeColonistSpawned":
            return nameof(PrefixMapPawnsAnyFreeColonistSpawned);
          case "get_SpawnedColonyAnimals":
            return nameof(PrefixMapPawnsSpawnedColonyAnimals);
          case "get_SpawnedColonyMechs":
            return nameof(PrefixMapPawnsSpawnedColonyMechs);
          case "get_SpawnedColonySubhumansPlayerControlled":
            return nameof(PrefixMapPawnsSpawnedColonySubhumans);
        }
      }
      return null;
    }

    if (paramCount == 1 &&
        _mapPawnsFactionBound &&
        m.GetParameters()[0].ParameterType == typeof(Faction)) {
      return name switch {
        nameof(MapPawns.SpawnedPawnsInFaction) =>
          nameof(PrefixMapPawnsSpawnedPawnsInFaction),
        nameof(MapPawns.FreeHumanlikesSpawnedOfFaction) =>
          nameof(PrefixMapPawnsFreeHumanlikesSpawnedOfFaction),
        nameof(MapPawns.SpawnedBabiesInFaction) =>
          nameof(PrefixMapPawnsSpawnedBabiesInFaction),
        _ => null
      };
    }

    return null;
  }

  private static void RecordMapPawnsFastPathEnabled(string name) {
    switch (name) {
      case "get_AllPawnsSpawned":
        _pfCanBypassAllSpawned = true;
        break;
      case "get_PrisonersOfColonySpawned":
        _pfCanBypassPrisonersSpawned = true;
        break;
      case "get_FreeColonistsSpawned":
        _pfCanBypassFreeColonistsSpawned = true;
        break;
      case "get_FreeColonistsAndPrisonersSpawned":
        _pfCanBypassFreeColonistsAndPrisonersSpawned = true;
        break;
      case "get_SpawnedColonySubhumansPlayerControlled":
        _pfCanBypassColonySubhumansSpawned = true;
        break;
      case nameof(MapPawns.SpawnedPawnsInFaction):
        _pfCanBypassSpawnedInFaction = true;
        break;
    }
  }

  private static string? ResolvePawnsFinderFastPrefix(MethodInfo m) {
    if (!_mapPawnsSpawnedBound) {
      return null;
    }

    int paramCount = m.GetParameters().Length;
    if (paramCount == 0) {
      return m.Name switch {
        "get_AllMaps_Spawned" when _pfCanBypassAllSpawned =>
          nameof(PrefixPawnsFinderAllMapsSpawned),
        "get_AllMaps_PrisonersOfColonySpawned"
          when _pfCanBypassPrisonersSpawned =>
          nameof(PrefixPawnsFinderAllMapsPrisonersSpawned),
        "get_AllMaps_FreeColonistsSpawned"
          when _pfCanBypassFreeColonistsSpawned =>
          nameof(PrefixPawnsFinderAllMapsFreeColonistsSpawned),
        "get_AllMaps_FreeColonistsAndPrisonersSpawned"
          when _pfCanBypassFreeColonistsAndPrisonersSpawned =>
          nameof(PrefixPawnsFinderAllMapsFreeColonistsAndPrisonersSpawned),
        "get_AllMaps_ColonySubhumansSpawnedPlayerControlled"
          when _pfCanBypassColonySubhumansSpawned =>
          nameof(PrefixPawnsFinderAllMapsColonySubhumansSpawned),
        "get_HomeMaps_FreeColonistsSpawned"
          when _pfCanBypassFreeColonistsSpawned =>
          nameof(PrefixPawnsFinderHomeMapsFreeColonistsSpawned),
        _ => null
      };
    }

    if (paramCount == 1 &&
        m.Name == nameof(PawnsFinder.AllMaps_SpawnedPawnsInFaction) &&
        m.GetParameters()[0].ParameterType == typeof(Faction) &&
        _pfCanBypassSpawnedInFaction) {
      return nameof(PrefixPawnsFinderAllMapsSpawnedPawnsInFaction);
    }

    return null;
  }

  // ---- Write fencing (Level 1 SimulationLock -> Level 2e write) ----

  private static void EnterSimAndMapPawnsSpawnedWrite(
    MapPawns __instance,
    out bool __state) {
    EnterLevel1AndWrite(MapPawnsSpawnedLock, out __state);
    InvalidateSnapshot(MapPawnsSpawnedSnapshots, __instance);
  }

  private static void ExitSimAndMapPawnsSpawnedWrite(
    MapPawns __instance,
    bool __state) {
    try {
      InvalidateSnapshot(MapPawnsSpawnedSnapshots, __instance);
    } finally {
      ExitLevel1AndWrite(MapPawnsSpawnedLock, __state);
    }
  }

  // ---- Pure leaf Level 2e snapshot helpers (no callbacks under lock) ----

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static List<Pawn> GetBackingSnapshot(
    MapPawns mp,
    AccessTools.FieldRef<MapPawns, List<Pawn>> listRef) {
    MapPawnsSpawnedLock.EnterReadLock();
    try {
      List<Pawn> live = listRef(mp);
      return MapPawnsSpawnedSnapshots
        .GetOrCreateValue(mp)
        .GetOrCreate(live);
    } finally {
      MapPawnsSpawnedLock.ExitReadLock();
    }
  }

  private static (List<Pawn> First, List<Pawn> Second) GetDualBackingSnapshots(
    MapPawns mp,
    AccessTools.FieldRef<MapPawns, List<Pawn>> firstRef,
    AccessTools.FieldRef<MapPawns, List<Pawn>> secondRef) {
    MapPawnsSpawnedLock.EnterReadLock();
    try {
      ListSnapshotCache<Pawn> cache =
        MapPawnsSpawnedSnapshots.GetOrCreateValue(mp);
      return (
        cache.GetOrCreate(firstRef(mp)),
        cache.GetOrCreate(secondRef(mp)));
    } finally {
      MapPawnsSpawnedLock.ExitReadLock();
    }
  }

  private static List<Pawn> GetFactionSpawnedSnapshotUnlocked(
    MapPawns mp,
    Faction? faction) {
    object? dict = _mapPawnsFactionDictGetter!(mp);
    if (dict == null) {
      return EmptyPawnList;
    }

    List<Pawn>? live;
    if (faction == null) {
      live = _factionDictNullListGetter!(dict);
    } else if (!_factionDictMapGetter!(dict).TryGetValue(faction, out live)) {
      return EmptyPawnList;
    }

    if (live == null || live.Count == 0) {
      return EmptyPawnList;
    }
    return MapPawnsSpawnedSnapshots
      .GetOrCreateValue(mp)
      .GetOrCreateNonNull(live);
  }

  private static List<Pawn> GetFactionSpawnedSnapshot(
    MapPawns mp,
    Faction? faction) {
    MapPawnsSpawnedLock.EnterReadLock();
    try {
      return GetFactionSpawnedSnapshotUnlocked(mp, faction);
    } finally {
      MapPawnsSpawnedLock.ExitReadLock();
    }
  }

  private static (List<Pawn> FactionPawns, List<Pawn> Prisoners)
    GetPlayerAndPrisonersSnapshots(MapPawns mp) {
    Faction? player = Faction.OfPlayer;
    MapPawnsSpawnedLock.EnterReadLock();
    try {
      List<Pawn> playerPawns = GetFactionSpawnedSnapshotUnlocked(mp, player);
      List<Pawn> prisoners = MapPawnsSpawnedSnapshots
        .GetOrCreateValue(mp)
        .GetOrCreate(_mapPawnsPrisonersSpawnedRef!(mp));
      return (playerPawns, prisoners);
    } finally {
      MapPawnsSpawnedLock.ExitReadLock();
    }
  }

  // ---- Tier 1: Direct backing list snapshots & counts ----

  private static bool PrefixMapPawnsAllPawnsSpawned(
    MapPawns __instance,
    ref IReadOnlyList<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = GetBackingSnapshot(__instance, _mapPawnsSpawnedRef!);
    return false;
  }

  private static bool PrefixMapPawnsAllPawnsSpawnedCount(
    MapPawns __instance,
    ref int __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    MapPawnsSpawnedLock.EnterReadLock();
    try {
      __result = _mapPawnsSpawnedRef!(__instance).Count;
      return false;
    } finally {
      MapPawnsSpawnedLock.ExitReadLock();
    }
  }

  private static bool PrefixMapPawnsPrisonersSpawned(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = GetBackingSnapshot(__instance, _mapPawnsPrisonersSpawnedRef!);
    return false;
  }

  private static bool PrefixMapPawnsPrisonersSpawnedCount(
    MapPawns __instance,
    ref int __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    MapPawnsSpawnedLock.EnterReadLock();
    try {
      __result = _mapPawnsPrisonersSpawnedRef!(__instance).Count;
      return false;
    } finally {
      MapPawnsSpawnedLock.ExitReadLock();
    }
  }

  private static bool PrefixMapPawnsSlavesSpawned(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = GetBackingSnapshot(__instance, _mapPawnsSlavesSpawnedRef!);
    return false;
  }

  private static bool PrefixMapPawnsSpawnedShamblers(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = GetBackingSnapshot(__instance, _mapPawnsShamblersSpawnedRef!);
    return false;
  }

  private static bool PrefixMapPawnsSlavesAndPrisonersSpawnedCount(
    MapPawns __instance,
    ref int __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    MapPawnsSpawnedLock.EnterReadLock();
    try {
      __result = _mapPawnsPrisonersSpawnedRef!(__instance).Count +
        _mapPawnsSlavesSpawnedRef!(__instance).Count;
      return false;
    } finally {
      MapPawnsSpawnedLock.ExitReadLock();
    }
  }

  private static bool PrefixMapPawnsSpawnedPawnsInFaction(
    MapPawns __instance,
    Faction faction,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = GetFactionSpawnedSnapshot(__instance, faction);
    return false;
  }

  // ---- Tier 2: Lock-free derived spawned queries (filtered post-unlock) ----

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static bool IsFreeHumanlike(Pawn p, bool anomalyActive) =>
    p != null &&
    (!anomalyActive || !p.IsSubhuman) &&
    p.HostFaction == null &&
    p.RaceProps.Humanlike;

  private static List<Pawn> FilterFreeHumanlikes(List<Pawn> source) {
    int count = source.Count;
    if (count == 0) {
      return new List<Pawn>(0);
    }
    bool anomalyActive = ModsConfig.AnomalyActive;
    List<Pawn>? result = null;
    for (int i = 0; i < count; i++) {
      Pawn p = source[i];
      if (IsFreeHumanlike(p, anomalyActive)) {
        (result ??= new List<Pawn>()).Add(p);
      }
    }
    return result ?? new List<Pawn>(0);
  }

  private static int CountFreeHumanlikes(List<Pawn> source) {
    int count = source.Count;
    if (count == 0) {
      return 0;
    }
    bool anomalyActive = ModsConfig.AnomalyActive;
    int total = 0;
    for (int i = 0; i < count; i++) {
      if (IsFreeHumanlike(source[i], anomalyActive)) {
        total++;
      }
    }
    return total;
  }

  private static List<Pawn> BuildFreeColonistsSpawned(MapPawns mp) =>
    FilterFreeHumanlikes(GetFactionSpawnedSnapshot(mp, Faction.OfPlayer));

  private static List<Pawn> BuildFreeColonistsAndPrisonersSpawned(
    MapPawns mp) {
    (List<Pawn> playerPawns, List<Pawn> prisoners) =
      GetPlayerAndPrisonersSnapshots(mp);
    int playerCount = playerPawns.Count;
    int prisonerCount = prisoners.Count;
    if (playerCount == 0 && prisonerCount == 0) {
      return new List<Pawn>(0);
    }

    bool anomalyActive = ModsConfig.AnomalyActive;
    List<Pawn>? result = null;
    for (int i = 0; i < playerCount; i++) {
      Pawn p = playerPawns[i];
      if (IsFreeHumanlike(p, anomalyActive)) {
        (result ??= new List<Pawn>()).Add(p);
      }
    }
    if (prisonerCount > 0) {
      (result ??= new List<Pawn>(prisonerCount)).AddRange(prisoners);
    }
    return result ?? new List<Pawn>(0);
  }

  private static List<Pawn> BuildColonySubhumansSpawned(MapPawns mp) {
    List<Pawn> pawns = GetFactionSpawnedSnapshot(mp, Faction.OfPlayer);
    int count = pawns.Count;
    if (count == 0) {
      return new List<Pawn>(0);
    }
    List<Pawn>? result = null;
    for (int i = 0; i < count; i++) {
      Pawn p = pawns[i];
      if (p != null && p.IsColonySubhumanPlayerControlled) {
        (result ??= new List<Pawn>()).Add(p);
      }
    }
    return result ?? new List<Pawn>(0);
  }

  private static List<Pawn> BuildFilteredPawnList(
    List<Pawn> source,
    Func<Pawn, bool> predicate) {
    int count = source.Count;
    if (count == 0) {
      return new List<Pawn>(0);
    }
    List<Pawn>? result = null;
    for (int i = 0; i < count; i++) {
      Pawn p = source[i];
      if (p != null && predicate(p)) {
        (result ??= new List<Pawn>()).Add(p);
      }
    }
    return result ?? new List<Pawn>(0);
  }

  private static bool PrefixMapPawnsSlavesAndPrisonersSpawned(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    (List<Pawn> prisoners, List<Pawn> slaves) = GetDualBackingSnapshots(
      __instance, _mapPawnsPrisonersSpawnedRef!, _mapPawnsSlavesSpawnedRef!);
    int total = prisoners.Count + slaves.Count;
    if (total == 0) {
      __result = new List<Pawn>(0);
      return false;
    }
    var result = new List<Pawn>(total);
    result.AddRange(prisoners);
    result.AddRange(slaves);
    __result = result;
    return false;
  }

  private static bool PrefixMapPawnsAllHumanlikeSpawned(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = BuildFilteredPawnList(
      GetBackingSnapshot(__instance, _mapPawnsSpawnedRef!),
      static p => p.RaceProps.Humanlike);
    return false;
  }

  private static bool PrefixMapPawnsFreeHumanlikesSpawnedOfFaction(
    MapPawns __instance,
    Faction faction,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = FilterFreeHumanlikes(
      GetFactionSpawnedSnapshot(__instance, faction));
    return false;
  }

  private static bool PrefixMapPawnsFreeColonistsSpawned(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = BuildFreeColonistsSpawned(__instance);
    return false;
  }

  private static bool PrefixMapPawnsFreeColonistsSpawnedCount(
    MapPawns __instance,
    ref int __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = CountFreeHumanlikes(
      GetFactionSpawnedSnapshot(__instance, Faction.OfPlayer));
    return false;
  }

  private static bool PrefixMapPawnsFreeAdultColonistsSpawned(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Pawn> playerPawns =
      GetFactionSpawnedSnapshot(__instance, Faction.OfPlayer);
    int count = playerPawns.Count;
    if (count == 0) {
      __result = new List<Pawn>(0);
      return false;
    }
    bool anomalyActive = ModsConfig.AnomalyActive;
    List<Pawn>? result = null;
    for (int i = 0; i < count; i++) {
      Pawn p = playerPawns[i];
      if (IsFreeHumanlike(p, anomalyActive) && p.DevelopmentalStage.Adult()) {
        (result ??= new List<Pawn>()).Add(p);
      }
    }
    __result = result ?? new List<Pawn>(0);
    return false;
  }

  private static bool PrefixMapPawnsFreeAdultColonistsSpawnedCount(
    MapPawns __instance,
    ref int __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Pawn> playerPawns =
      GetFactionSpawnedSnapshot(__instance, Faction.OfPlayer);
    int count = playerPawns.Count;
    if (count == 0) {
      __result = 0;
      return false;
    }
    bool anomalyActive = ModsConfig.AnomalyActive;
    int total = 0;
    for (int i = 0; i < count; i++) {
      Pawn p = playerPawns[i];
      if (IsFreeHumanlike(p, anomalyActive) && p.DevelopmentalStage.Adult()) {
        total++;
      }
    }
    __result = total;
    return false;
  }

  private static bool PrefixMapPawnsFreeColonistsAndPrisonersSpawned(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = BuildFreeColonistsAndPrisonersSpawned(__instance);
    return false;
  }

  private static bool PrefixMapPawnsFreeColonistsAndPrisonersSpawnedCount(
    MapPawns __instance,
    ref int __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    (List<Pawn> playerPawns, List<Pawn> prisoners) =
      GetPlayerAndPrisonersSnapshots(__instance);
    __result = CountFreeHumanlikes(playerPawns) + prisoners.Count;
    return false;
  }

  private static bool PrefixMapPawnsColonistsSpawnedCount(
    MapPawns __instance,
    ref int __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Pawn> pawns = GetFactionSpawnedSnapshot(__instance, Faction.OfPlayer);
    int total = 0;
    for (int i = 0; i < pawns.Count; i++) {
      Pawn p = pawns[i];
      if (p != null && p.IsColonist) {
        total++;
      }
    }
    __result = total;
    return false;
  }

  private static bool PrefixMapPawnsAnyColonistSpawned(
    MapPawns __instance,
    ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Pawn> pawns = GetFactionSpawnedSnapshot(__instance, Faction.OfPlayer);
    for (int i = 0; i < pawns.Count; i++) {
      Pawn p = pawns[i];
      if (p != null && p.IsColonist) {
        __result = true;
        return false;
      }
    }
    __result = false;
    return false;
  }

  private static bool PrefixMapPawnsAnyFreeColonistSpawned(
    MapPawns __instance,
    ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Pawn> pawns = GetFactionSpawnedSnapshot(__instance, Faction.OfPlayer);
    for (int i = 0; i < pawns.Count; i++) {
      Pawn p = pawns[i];
      if (p != null && p.IsFreeColonist) {
        __result = true;
        return false;
      }
    }
    __result = false;
    return false;
  }

  private static bool PrefixMapPawnsSpawnedWithAnyHediff(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = BuildFilteredPawnList(
      GetBackingSnapshot(__instance, _mapPawnsSpawnedRef!),
      static p => p.health?.hediffSet?.hediffs is { Count: > 0 });
    return false;
  }

  private static bool PrefixMapPawnsSpawnedHumanlikesWithAnyHediff(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = BuildFilteredPawnList(
      GetBackingSnapshot(__instance, _mapPawnsSpawnedRef!),
      static p =>
        p.RaceProps.Humanlike &&
        p.health?.hediffSet?.hediffs is { Count: > 0 });
    return false;
  }

  private static bool PrefixMapPawnsSpawnedAnimalsWithAnyHediff(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = BuildFilteredPawnList(
      GetBackingSnapshot(__instance, _mapPawnsSpawnedRef!),
      static p =>
        p.IsAnimal &&
        p.health?.hediffSet?.hediffs is { Count: > 0 });
    return false;
  }

  private static bool PrefixMapPawnsSpawnedHungry(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = BuildFilteredPawnList(
      GetBackingSnapshot(__instance, _mapPawnsSpawnedRef!),
      FeedPatientUtility.IsHungry);
    return false;
  }

  private static bool PrefixMapPawnsSpawnedWithMiscNeeds(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = BuildFilteredPawnList(
      GetBackingSnapshot(__instance, _mapPawnsSpawnedRef!),
      static p => p.needs != null && !p.needs.MiscNeeds.NullOrEmpty());
    return false;
  }

  private static bool PrefixMapPawnsSpawnedColonyAnimals(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = BuildFilteredPawnList(
      GetFactionSpawnedSnapshot(__instance, Faction.OfPlayer),
      static p => p.IsAnimal);
    return false;
  }

  private static bool PrefixMapPawnsSpawnedColonyMechs(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = BuildFilteredPawnList(
      GetFactionSpawnedSnapshot(__instance, Faction.OfPlayer),
      static p => p.IsColonyMech);
    return false;
  }

  private static bool PrefixMapPawnsSpawnedColonySubhumans(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = BuildColonySubhumansSpawned(__instance);
    return false;
  }

  private static bool PrefixMapPawnsSpawnedDowned(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = BuildFilteredPawnList(
      GetBackingSnapshot(__instance, _mapPawnsSpawnedRef!),
      static p => p.Downed);
    return false;
  }

  private static bool PrefixMapPawnsSpawnedSurgeryNow(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = BuildFilteredPawnList(
      GetBackingSnapshot(__instance, _mapPawnsSpawnedRef!),
      HealthAIUtility.ShouldHaveSurgeryDoneNow);
    return false;
  }

  private static bool PrefixMapPawnsSpawnedInventoryUnload(
    MapPawns __instance,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = BuildFilteredPawnList(
      GetBackingSnapshot(__instance, _mapPawnsSpawnedRef!),
      static p => p.inventory?.UnloadEverything == true);
    return false;
  }

  private static bool PrefixMapPawnsSpawnedBabiesInFaction(
    MapPawns __instance,
    Faction faction,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    __result = BuildFilteredPawnList(
      GetFactionSpawnedSnapshot(__instance, faction),
      static p => p.DevelopmentalStage.Baby());
    return false;
  }

  // ---- PawnsFinder lock-free spawned map-only queries ----

  private static bool PrefixPawnsFinderAllMapsSpawned(
    ref IReadOnlyList<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (Current.ProgramState == ProgramState.Entry) {
      __result = Array.Empty<Pawn>();
      return false;
    }
    List<Map> maps = Find.Maps;
    int mapCount = maps.Count;
    if (mapCount == 0) {
      __result = Array.Empty<Pawn>();
      return false;
    }
    if (mapCount == 1) {
      __result = GetBackingSnapshot(maps[0].mapPawns, _mapPawnsSpawnedRef!);
      return false;
    }
    var result = new List<Pawn>();
    for (int i = 0; i < mapCount; i++) {
      result.AddRange(
        GetBackingSnapshot(maps[i].mapPawns, _mapPawnsSpawnedRef!));
    }
    __result = result;
    return false;
  }

  private static bool PrefixPawnsFinderAllMapsPrisonersSpawned(
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (Current.ProgramState == ProgramState.Entry) {
      __result = new List<Pawn>(0);
      return false;
    }
    List<Map> maps = Find.Maps;
    int mapCount = maps.Count;
    if (mapCount == 0) {
      __result = new List<Pawn>(0);
      return false;
    }
    if (mapCount == 1) {
      __result = GetBackingSnapshot(
        maps[0].mapPawns, _mapPawnsPrisonersSpawnedRef!);
      return false;
    }
    var result = new List<Pawn>();
    for (int i = 0; i < mapCount; i++) {
      result.AddRange(
        GetBackingSnapshot(maps[i].mapPawns, _mapPawnsPrisonersSpawnedRef!));
    }
    __result = result;
    return false;
  }

  private static bool PrefixPawnsFinderAllMapsFreeColonistsSpawned(
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    __result = AggregateMaps(BuildFreeColonistsSpawned, homeOnly: false);
    return false;
  }

  private static bool PrefixPawnsFinderHomeMapsFreeColonistsSpawned(
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    __result = AggregateMaps(BuildFreeColonistsSpawned, homeOnly: true);
    return false;
  }

  private static bool PrefixPawnsFinderAllMapsFreeColonistsAndPrisonersSpawned(
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    __result = AggregateMaps(
      BuildFreeColonistsAndPrisonersSpawned, homeOnly: false);
    return false;
  }

  private static bool PrefixPawnsFinderAllMapsColonySubhumansSpawned(
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    __result = AggregateMaps(BuildColonySubhumansSpawned, homeOnly: false);
    return false;
  }

  private static bool PrefixPawnsFinderAllMapsSpawnedPawnsInFaction(
    Faction faction,
    ref List<Pawn> __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (Current.ProgramState == ProgramState.Entry) {
      __result = new List<Pawn>(0);
      return false;
    }
    List<Map> maps = Find.Maps;
    int mapCount = maps.Count;
    if (mapCount == 0) {
      __result = new List<Pawn>(0);
      return false;
    }
    if (mapCount == 1) {
      __result = GetFactionSpawnedSnapshot(maps[0].mapPawns, faction);
      return false;
    }
    var result = new List<Pawn>();
    for (int i = 0; i < mapCount; i++) {
      result.AddRange(GetFactionSpawnedSnapshot(maps[i].mapPawns, faction));
    }
    __result = result;
    return false;
  }

  private static List<Pawn> AggregateMaps(
    Func<MapPawns, List<Pawn>> selector,
    bool homeOnly) {
    if (Current.ProgramState == ProgramState.Entry) {
      return new List<Pawn>(0);
    }
    List<Map> maps = Find.Maps;
    int mapCount = maps.Count;
    if (mapCount == 0) {
      return new List<Pawn>(0);
    }
    if (!homeOnly && mapCount == 1) {
      return selector(maps[0].mapPawns);
    }

    List<Pawn>? result = null;
    for (int i = 0; i < mapCount; i++) {
      Map map = maps[i];
      if (homeOnly && !map.IsPlayerHome) {
        continue;
      }
      List<Pawn> part = selector(map.mapPawns);
      if (part.Count > 0) {
        if (result == null && mapCount == 1) {
          return part;
        }
        (result ??= new List<Pawn>(part.Count)).AddRange(part);
      }
    }
    return result ?? new List<Pawn>(0);
  }

  // ---- Tier 3: SimulationLock fallback and snapshot postfixes ----

  private static bool PrefixAssertMainThread() =>
    !ParallelTickContext.IsWorkerThread;

  private static void EnterMapPawnsReadLock(out int __state) {
    if (!ParallelTickContext.IsWorkerThread) {
      __state = 0;
      return;
    }
    SimulationLock.Enter();
    int depth = ++_mapPawnsReadDepth;
    __state = depth == 1 ? 2 : 1;
  }

  private static void ExitMapPawnsReadLock(int __state) {
    if (__state == 0) {
      return;
    }
    if (_mapPawnsReadDepth > 0) {
      _mapPawnsReadDepth--;
    }
    SimulationLock.Exit();
  }

  private static void SnapshotPawnListPostfix(
    int __state,
    ref List<Pawn>? __result) {
    if (__state == 2 && __result != null) {
      __result = new List<Pawn>(__result);
    }
  }

  private static void SnapshotPawnReadOnlyListPostfix(
    int __state,
    ref IReadOnlyList<Pawn>? __result) {
    if (__state == 2 && __result != null) {
      __result = __result.Count == 0
        ? Array.Empty<Pawn>()
        : new List<Pawn>(__result);
    }
  }

  private static void SnapshotFactionListPostfix(
    int __state,
    ref List<Faction>? __result) {
    if (__state == 2 && __result != null) {
      __result = new List<Faction>(__result);
    }
  }
}
