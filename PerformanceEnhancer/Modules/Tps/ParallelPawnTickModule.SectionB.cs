using System.Buffers;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using PerformanceEnhancer.Core.Pools;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Section B extensions for OPT-TPS-12:
/// <list type="bullet">
///   <item>
///     <description>
///       <c>TickerType.Rare</c>/<c>Long</c> and non-pawn <c>Normal</c>
///       eligibility (<see cref="Projectile"/>,
///       <see cref="Building_TurretGun"/>, <see cref="Corpse"/>,
///       <see cref="Plant"/>).
///     </description>
///   </item>
///   <item>
///     <description>
///       Multi-map parallel execution of per-map
///       <see cref="MapTemperature.MapTemperatureTick"/> and
///       <see cref="GasGrid.Tick"/> inside
///       <see cref="TickManager.DoSingleTick"/>.
///     </description>
///   </item>
///   <item>
///     <description>
///       Map-reduce parallelization of <c>WorldPawns.ShouldMothball</c>
///       during <see cref="WorldPawns.DoMothballProcessing"/> with a
///       deterministic main-thread reduce pass.
///     </description>
///   </item>
/// </list>
/// </summary>
public sealed partial class ParallelPawnTickModule {
  private const int MothballIntervalTicks = 15000;

  // Startup-bound FieldRefs and delegates (zero hot-path reflection).
  private static AccessTools.FieldRef<WorldPawns, HashSet<Pawn>>?
    _worldPawnsAliveRef;
  private static AccessTools.FieldRef<WorldPawns, HashSet<Pawn>>?
    _worldPawnsMothballedRef;
  private static Func<WorldPawns, Pawn, bool>? _shouldMothball;

  // Main-thread-only per-tick tracking lists for multi-map passes (cleared
  // in TickManager.DoSingleTick finalizer; reused to avoid allocations).
  private static readonly HashSet<MapTemperature> TickedMapTemps =
    new(ReferenceEqualityComparer.Instance);
  private static readonly HashSet<GasGrid> TickedGasGrids =
    new(ReferenceEqualityComparer.Instance);
  private static int _mapTempBatchAttempted;
  private static int _gasGridBatchAttempted;

  private static readonly Func<Map, int> MapIdSelector =
    static m => m.uniqueID;

  private static readonly Action<Map> TickMapTempAction =
    static map => {
      try {
        map.mapTemperature?.MapTemperatureTick();
      } catch (Exception ex) {
        ParallelTickContext.RecordError();
        string label = map.ToStringSafe();
        CommitQueue.Enqueue(() => Log.Error(
          $"[PerformanceEnhancer] MapTemperatureTick error on {label}: {ex}"));
      } finally {
        ParallelHazardGuards.ClearWorkerBuffers();
      }
    };

  private static readonly Action<Map> TickGasGridAction =
    static map => {
      try {
        map.gasGrid?.Tick();
      } catch (Exception ex) {
        ParallelTickContext.RecordError();
        string label = map.ToStringSafe();
        CommitQueue.Enqueue(() => Log.Error(
          $"[PerformanceEnhancer] GasGrid.Tick error on {label}: {ex}"));
      } finally {
        ParallelHazardGuards.ClearWorkerBuffers();
      }
    };

  private static int ApplySectionBPatches(Harmony harmony) {
    Type patch = typeof(ParallelPawnTickModule);
    int count = 0;

    // Multi-map parallel temperature & gas tick passes.
    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(TickManager),
      nameof(TickManager.DoSingleTick),
      Type.EmptyTypes,
      patch,
      finalizer: nameof(FinalizerDoSingleTick));
    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(MapTemperature),
      nameof(MapTemperature.MapTemperatureTick),
      Type.EmptyTypes,
      patch,
      prefix: nameof(PrefixMapTemperatureTick));
    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(GasGrid),
      nameof(GasGrid.Tick),
      Type.EmptyTypes,
      patch,
      prefix: nameof(PrefixGasGridTick));

    // WorldPawns.DoMothballProcessing map-reduce classification.
    Type wp = typeof(WorldPawns);
    MethodInfo? shouldMothball = AccessTools.Method(
      wp, "ShouldMothball", new[] { typeof(Pawn) });
    if (shouldMothball != null &&
        AccessTools.Field(wp, "pawnsAlive") != null &&
        AccessTools.Field(wp, "pawnsMothballed") != null) {
      _worldPawnsAliveRef =
        AccessTools.FieldRefAccess<WorldPawns, HashSet<Pawn>>("pawnsAlive");
      _worldPawnsMothballedRef =
        AccessTools.FieldRefAccess<WorldPawns, HashSet<Pawn>>(
          "pawnsMothballed");
      _shouldMothball =
        shouldMothball.CreateDelegate<Func<WorldPawns, Pawn, bool>>();
      count += HarmonyPatchHelper.PatchOptional(
        harmony,
        wp,
        "DoMothballProcessing",
        Type.EmptyTypes,
        patch,
        prefix: nameof(PrefixDoMothballProcessing));
    }

    return count;
  }

  private static void ResetSectionBState() {
    TickedMapTemps.Clear();
    TickedGasGrids.Clear();
    Volatile.Write(ref _mapTempBatchAttempted, 0);
    Volatile.Write(ref _gasGridBatchAttempted, 0);
  }

  /// <summary>
  /// Returns whether <paramref name="thing"/> belongs to the audited
  /// parallel-eligible subset for <paramref name="tickType"/>.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static bool IsParallelEligible(TickerType tickType, Thing thing) {
    return tickType switch {
      TickerType.Normal =>
        thing is Pawn or Projectile or Building_TurretGun,
      TickerType.Rare =>
        thing is Pawn or Corpse,
      TickerType.Long =>
        thing is Pawn or Plant,
      _ => false
    };
  }

  /// <summary>
  /// Preserves vanilla <c>DebugSettings.fastEcology</c> plant ticking across
  /// every bucket before the active bucket runs.
  /// </summary>
  private static void RunFastEcologyPlants(List<List<Thing>> lists) {
    int bucketCount = lists.Count;
    for (int i = 0; i < bucketCount; i++) {
      List<Thing> list = lists[i];
      int listCount = list.Count;
      for (int j = 0; j < listCount; j++) {
        Thing t = list[j];
        if (t.def.category == ThingCategory.Plant) {
          t.TickLong();
        }
      }
    }
  }

  // ---- Multi-map parallel MapTemperatureTick & GasGrid.Tick ----

  private static void FinalizerDoSingleTick() {
    if (Volatile.Read(ref _mapTempBatchAttempted) != 0) {
      TickedMapTemps.Clear();
      Volatile.Write(ref _mapTempBatchAttempted, 0);
    }
    if (Volatile.Read(ref _gasGridBatchAttempted) != 0) {
      TickedGasGrids.Clear();
      Volatile.Write(ref _gasGridBatchAttempted, 0);
    }
  }

  private static bool PrefixMapTemperatureTick(MapTemperature __instance) {
    if (!_active || ParallelTickContext.IsWorkerThread) {
      return true;
    }
    int maxCores = MaxDegreeOfParallelism;
    if (maxCores <= 1) {
      return true;
    }
    if (Volatile.Read(ref _mapTempBatchAttempted) != 0) {
      return !TickedMapTemps.Contains(__instance);
    }
    List<Map>? maps = Find.Maps;
    if (maps == null ||
        maps.Count < 2 ||
        ParallelTickContext.InParallelPhase) {
      return true;
    }

    Volatile.Write(ref _mapTempBatchAttempted, 1);
    List<Map> snapshot = ThreadStaticLists<Map>.Rent();
    try {
      int mapCount = maps.Count;
      for (int i = 0; i < mapCount; i++) {
        Map? map = maps[i];
        if (map?.mapTemperature != null) {
          snapshot.Add(map);
          TickedMapTemps.Add(map.mapTemperature);
        }
      }
      if (snapshot.Count < 2) {
        TickedMapTemps.Clear();
        return true;
      }
      int tick = Find.TickManager?.TicksGame ?? 0;
      ParallelPawnDispatcher.Dispatch(
        snapshot,
        tick,
        maxCores,
        MapIdSelector,
        TickMapTempAction,
        CommitQueue,
        LogDeferredError,
        minItemsForParallel: 2);
      return !TickedMapTemps.Contains(__instance);
    } finally {
      ThreadStaticLists<Map>.Return(snapshot);
    }
  }

  private static bool PrefixGasGridTick(GasGrid __instance) {
    if (!_active || ParallelTickContext.IsWorkerThread) {
      return true;
    }
    int maxCores = MaxDegreeOfParallelism;
    if (maxCores <= 1) {
      return true;
    }
    if (Volatile.Read(ref _gasGridBatchAttempted) != 0) {
      return !TickedGasGrids.Contains(__instance);
    }
    List<Map>? maps = Find.Maps;
    if (maps == null ||
        maps.Count < 2 ||
        ParallelTickContext.InParallelPhase) {
      return true;
    }

    Volatile.Write(ref _gasGridBatchAttempted, 1);
    List<Map> snapshot = ThreadStaticLists<Map>.Rent();
    try {
      int mapCount = maps.Count;
      for (int i = 0; i < mapCount; i++) {
        Map? map = maps[i];
        if (map?.gasGrid != null) {
          snapshot.Add(map);
          TickedGasGrids.Add(map.gasGrid);
        }
      }
      if (snapshot.Count < 2) {
        TickedGasGrids.Clear();
        return true;
      }
      int tick = Find.TickManager?.TicksGame ?? 0;
      ParallelPawnDispatcher.Dispatch(
        snapshot,
        tick,
        maxCores,
        MapIdSelector,
        TickGasGridAction,
        CommitQueue,
        LogDeferredError,
        minItemsForParallel: 2);
      return !TickedGasGrids.Contains(__instance);
    } finally {
      ThreadStaticLists<Map>.Return(snapshot);
    }
  }

  // ---- WorldPawns.DoMothballProcessing Map-Reduce ----

  private static bool PrefixDoMothballProcessing(WorldPawns __instance) {
    if (!_active || ParallelTickContext.InParallelPhase) {
      return true;
    }
    int maxCores = MaxDegreeOfParallelism;
    if (maxCores <= 1) {
      return true;
    }
    if (_worldPawnsAliveRef == null ||
        _worldPawnsMothballedRef == null ||
        _shouldMothball == null) {
      return true;
    }

    HashSet<Pawn> pawnsAlive = _worldPawnsAliveRef(__instance);
    if (pawnsAlive.Count < ParallelPawnDispatcher.MinItemsForParallel) {
      return true;
    }
    HashSet<Pawn> pawnsMothballed = _worldPawnsMothballedRef(__instance);

    // Step 1: Tick mothballed pawns sequentially on main thread (vanilla).
    List<Pawn> snapshot = ThreadStaticLists<Pawn>.Rent();
    bool[]? decisions = null;
    try {
      foreach (Pawn mp in pawnsMothballed) {
        snapshot.Add(mp);
      }
      int mothCount = snapshot.Count;
      for (int i = 0; i < mothCount; i++) {
        Pawn mp = snapshot[i];
        try {
          mp.TickMothballed(MothballIntervalTicks);
        } catch (Exception ex) {
          Log.ErrorOnce(
            "Exception ticking mothballed world pawn. " +
            $"Suppressing further errors. {ex}",
            mp.thingIDNumber ^ 0x5B863075);
        }
      }

      // Step 2 (Map): Snapshot alive pawns and evaluate ShouldMothball in
      // parallel into disjoint bool array slots (wait-free).
      snapshot.Clear();
      foreach (Pawn ap in pawnsAlive) {
        snapshot.Add(ap);
      }
      int aliveCount = snapshot.Count;
      if (aliveCount == 0) {
        return false;
      }

      decisions = ArrayPool<bool>.Shared.Rent(aliveCount);
      Array.Clear(decisions, 0, aliveCount);

      int tick = Find.TickManager?.TicksGame ?? 0;
      Func<WorldPawns, Pawn, bool> predicate = _shouldMothball;
      bool[] localDecisions = decisions;
      ParallelPawnDispatcher.DispatchIndexed(
        aliveCount,
        tick,
        maxCores,
        i => {
          try {
            localDecisions[i] = predicate(__instance, snapshot[i]);
          } catch (Exception ex) {
            ParallelTickContext.RecordError();
            CommitQueue.Enqueue(() => Log.Error(
              $"[PerformanceEnhancer] ShouldMothball error: {ex}"));
          } finally {
            ParallelHazardGuards.ClearWorkerBuffers();
          }
        },
        CommitQueue,
        LogDeferredError);

      // Step 3 (Reduce): Apply mothball transitions deterministically on the
      // main thread in snapshot order.
      for (int i = 0; i < aliveCount; i++) {
        if (decisions[i]) {
          Pawn ap = snapshot[i];
          pawnsAlive.Remove(ap);
          pawnsMothballed.Add(ap);
        }
      }
      return false;
    } finally {
      if (decisions != null) {
        ArrayPool<bool>.Shared.Return(decisions);
      }
      ThreadStaticLists<Pawn>.Return(snapshot);
    }
  }
}
