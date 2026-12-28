using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Thread-safety guards required for OPT-TPS-12 Section B targets:
/// non-pawn <c>Normal</c> ticks (<see cref="Projectile"/>,
/// <see cref="RimWorld.Building_TurretGun"/>), <c>Rare</c>/<c>Long</c> ticks
/// (<see cref="RimWorld.Plant"/>, <see cref="Corpse"/>), and concurrent
/// multi-map <see cref="MapTemperature.MapTemperatureTick"/>.
/// </summary>
internal static partial class ParallelHazardGuards {
  private static int PatchSectionBSafety(Harmony harmony) {
    int count = 0;

    // Plant.TickLong calls MessagesRepeatAvoider.MessageShowAllowed, which
    // mutates a shared static Dictionary<string, float>.
    count += PatchWrappedGuardByName(
      harmony,
      typeof(MessagesRepeatAvoider),
      nameof(MessagesRepeatAvoider.MessageShowAllowed),
      new[] { typeof(string), typeof(float) },
      nameof(EnterMessagesRepeatAvoiderLock),
      nameof(ExitMessagesRepeatAvoiderLock));

    // Concurrent multi-map MapTemperatureTick reads OutdoorTemp via
    // TileTemperaturesComp.RetrieveCachedData (shared dictionary keyed by
    // PlanetTile).
    count += PatchWrappedGuardByName(
      harmony,
      typeof(TileTemperaturesComp),
      "RetrieveCachedData",
      new[] { typeof(PlanetTile) },
      nameof(EnterTileTempCacheLock),
      nameof(ExitTileTempCacheLock));

    // Thing.TakeDamage (called by Plant.TickLong and Projectile impacts) and
    // RoofCollapserImmediate.DropRoofInCells touch map watchers, quest
    // signals, fire, and filth lists. Guard under SimulationLock on worker
    // threads only; main-thread callers exit on a single branch.
    count += PatchWrappedSimulationLock(
      harmony,
      typeof(Thing),
      nameof(Thing.TakeDamage),
      new[] { typeof(DamageInfo) });
    count += PatchAllWrappedSimulationLock(
      harmony,
      typeof(RoofCollapserImmediate),
      nameof(RoofCollapserImmediate.DropRoofInCells));

    return count;
  }

  private static void EnterMessagesRepeatAvoiderLock(out bool __state) =>
    EnterLock(MessagesRepeatAvoiderLock, out __state);

  private static void ExitMessagesRepeatAvoiderLock(bool __state) =>
    ExitLock(MessagesRepeatAvoiderLock, __state);

  private static void EnterTileTempCacheLock(out bool __state) =>
    EnterLock(TileTempCacheLock, out __state);

  private static void ExitTileTempCacheLock(bool __state) =>
    ExitLock(TileTempCacheLock, __state);
}
