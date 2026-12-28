using PerformanceEnhancer.Core.Settings;
using Verse;

namespace PerformanceEnhancer.Settings;

/// <summary>
/// Persistent Mod Settings for Performance Enhancer exposing an independent
/// toggle for every optimization specified in the technical spec.
/// </summary>
public sealed class OptimizationSettings : ModSettings {
  // P0: Core TPS
  public bool EnableReservationIndex = true;
  public bool EnableBeautyCellCache = true;
  public bool EnableThoughtCache = true;
  public bool EnableColonyAggregateCache = true;
  public bool EnableStyleDominanceCache = true;
  public bool EnableWorldPawnIndex = true;
  public bool EnableWorkSearchReorder = true;
  public bool EnableHaulStorageCache = true;

  // P1: High TPS & FPS
  public bool EnableStatCache = true;
  public bool EnableComfortTempCache = true;
  public bool EnableRegionUpdateSkip = true;
  public bool EnablePathFinderPooling = true;
  public bool EnableSectionLayerUnbox = true;
  public bool EnableSectionLayerPooling = true;
  public bool EnableDrawStringGuards = true;

  // P2: Steady Wins
  public bool EnableRepairableEarlyExit = true;
  public bool EnableDeepDrillFastPath = true;
  public bool EnableHungryPawnTickCache = true;
  public bool EnableContainerPawnCache = true;
  public bool EnableFactionPawnTypeCache = true;
  public bool EnableHotPathDiagnosticGuards = true;
  public bool EnableAlertThrottling = true;
  public int AlertUpdateIntervalTicks =
    SettingsDefaults.DefaultAlertUpdateIntervalTicks;
  public bool EnableZeroAllocCollectionHelpers = true;
  public bool EnableZeroAllocRadial = true;
  public bool EnableTextAndGrammarCache = true;

  // P3: Startup
  public bool EnableXmlLoadCache = true;

  // P4: Experimental
  public bool EnableParallelPawnTicks;
  public int ParallelPawnTickCores =
    SettingsDefaults.DefaultParallelPawnTickCores;

  // Compatibility & Diagnostics
  public bool PreferPeAlertThrottlingOverMg;
  public bool EnableDebugDiagnostics;

  private OptimizationSettings? _bootSnapshot;

  /// <summary>
  /// Captures the settings state active when Harmony patches were applied so
  /// the UI can display a restart notice whenever restart-required flags
  /// diverge from boot state.
  /// </summary>
  public void CaptureBootSnapshot() {
    Volatile.Write(ref _bootSnapshot, CloneValues());
  }

  /// <summary>
  /// Returns true when any restart-required setting differs from the boot
  /// snapshot captured at startup.
  /// </summary>
  public bool HasPendingRestart() {
    OptimizationSettings? boot = Volatile.Read(ref _bootSnapshot);
    if (boot == null) {
      return false;
    }
    return
      EnableReservationIndex != boot.EnableReservationIndex ||
      EnableBeautyCellCache != boot.EnableBeautyCellCache ||
      EnableThoughtCache != boot.EnableThoughtCache ||
      EnableColonyAggregateCache != boot.EnableColonyAggregateCache ||
      EnableStyleDominanceCache != boot.EnableStyleDominanceCache ||
      EnableWorldPawnIndex != boot.EnableWorldPawnIndex ||
      EnableWorkSearchReorder != boot.EnableWorkSearchReorder ||
      EnableHaulStorageCache != boot.EnableHaulStorageCache ||
      EnableStatCache != boot.EnableStatCache ||
      EnableComfortTempCache != boot.EnableComfortTempCache ||
      EnableRegionUpdateSkip != boot.EnableRegionUpdateSkip ||
      EnablePathFinderPooling != boot.EnablePathFinderPooling ||
      EnableSectionLayerUnbox != boot.EnableSectionLayerUnbox ||
      EnableSectionLayerPooling != boot.EnableSectionLayerPooling ||
      EnableDrawStringGuards != boot.EnableDrawStringGuards ||
      EnableRepairableEarlyExit != boot.EnableRepairableEarlyExit ||
      EnableDeepDrillFastPath != boot.EnableDeepDrillFastPath ||
      EnableHungryPawnTickCache != boot.EnableHungryPawnTickCache ||
      EnableContainerPawnCache != boot.EnableContainerPawnCache ||
      EnableFactionPawnTypeCache != boot.EnableFactionPawnTypeCache ||
      EnableHotPathDiagnosticGuards != boot.EnableHotPathDiagnosticGuards ||
      EnableZeroAllocCollectionHelpers !=
        boot.EnableZeroAllocCollectionHelpers ||
      EnableZeroAllocRadial != boot.EnableZeroAllocRadial ||
      EnableTextAndGrammarCache != boot.EnableTextAndGrammarCache ||
      EnableXmlLoadCache != boot.EnableXmlLoadCache ||
      EnableParallelPawnTicks != boot.EnableParallelPawnTicks ||
      PreferPeAlertThrottlingOverMg != boot.PreferPeAlertThrottlingOverMg ||
      (!boot.EnableAlertThrottling && EnableAlertThrottling);
  }

  /// <summary>
  /// Restores every setting to its specification default value.
  /// </summary>
  public void ResetDefaults() {
    EnableReservationIndex = true;
    EnableBeautyCellCache = true;
    EnableThoughtCache = true;
    EnableColonyAggregateCache = true;
    EnableStyleDominanceCache = true;
    EnableWorldPawnIndex = true;
    EnableWorkSearchReorder = true;
    EnableHaulStorageCache = true;

    EnableStatCache = true;
    EnableComfortTempCache = true;
    EnableRegionUpdateSkip = true;
    EnablePathFinderPooling = true;
    EnableSectionLayerUnbox = true;
    EnableSectionLayerPooling = true;
    EnableDrawStringGuards = true;

    EnableRepairableEarlyExit = true;
    EnableDeepDrillFastPath = true;
    EnableHungryPawnTickCache = true;
    EnableContainerPawnCache = true;
    EnableFactionPawnTypeCache = true;
    EnableHotPathDiagnosticGuards = true;
    EnableAlertThrottling = true;
    AlertUpdateIntervalTicks =
      SettingsDefaults.DefaultAlertUpdateIntervalTicks;
    EnableZeroAllocCollectionHelpers = true;
    EnableZeroAllocRadial = true;
    EnableTextAndGrammarCache = true;

    EnableXmlLoadCache = true;
    EnableParallelPawnTicks = false;
    ParallelPawnTickCores = SettingsDefaults.DefaultParallelPawnTickCores;
    PreferPeAlertThrottlingOverMg = false;
    EnableDebugDiagnostics = false;
  }

  /// <inheritdoc />
  public override void ExposeData() {
    Scribe_Values.Look(
      ref EnableReservationIndex, nameof(EnableReservationIndex), true);
    Scribe_Values.Look(
      ref EnableBeautyCellCache, nameof(EnableBeautyCellCache), true);
    Scribe_Values.Look(
      ref EnableThoughtCache, nameof(EnableThoughtCache), true);
    Scribe_Values.Look(
      ref EnableColonyAggregateCache,
      nameof(EnableColonyAggregateCache),
      true);
    Scribe_Values.Look(
      ref EnableStyleDominanceCache, nameof(EnableStyleDominanceCache), true);
    Scribe_Values.Look(
      ref EnableWorldPawnIndex, nameof(EnableWorldPawnIndex), true);
    Scribe_Values.Look(
      ref EnableWorkSearchReorder, nameof(EnableWorkSearchReorder), true);
    Scribe_Values.Look(
      ref EnableHaulStorageCache, nameof(EnableHaulStorageCache), true);

    Scribe_Values.Look(ref EnableStatCache, nameof(EnableStatCache), true);
    Scribe_Values.Look(
      ref EnableComfortTempCache, nameof(EnableComfortTempCache), true);
    Scribe_Values.Look(
      ref EnableRegionUpdateSkip, nameof(EnableRegionUpdateSkip), true);
    Scribe_Values.Look(
      ref EnablePathFinderPooling, nameof(EnablePathFinderPooling), true);
    Scribe_Values.Look(
      ref EnableSectionLayerUnbox, nameof(EnableSectionLayerUnbox), true);
    Scribe_Values.Look(
      ref EnableSectionLayerPooling, nameof(EnableSectionLayerPooling), true);
    Scribe_Values.Look(
      ref EnableDrawStringGuards, nameof(EnableDrawStringGuards), true);

    Scribe_Values.Look(
      ref EnableRepairableEarlyExit, nameof(EnableRepairableEarlyExit), true);
    Scribe_Values.Look(
      ref EnableDeepDrillFastPath, nameof(EnableDeepDrillFastPath), true);
    Scribe_Values.Look(
      ref EnableHungryPawnTickCache, nameof(EnableHungryPawnTickCache), true);
    Scribe_Values.Look(
      ref EnableContainerPawnCache, nameof(EnableContainerPawnCache), true);
    Scribe_Values.Look(
      ref EnableFactionPawnTypeCache,
      nameof(EnableFactionPawnTypeCache),
      true);
    Scribe_Values.Look(
      ref EnableHotPathDiagnosticGuards,
      nameof(EnableHotPathDiagnosticGuards),
      true);
    Scribe_Values.Look(
      ref EnableAlertThrottling, nameof(EnableAlertThrottling), true);
    Scribe_Values.Look(
      ref AlertUpdateIntervalTicks,
      nameof(AlertUpdateIntervalTicks),
      SettingsDefaults.DefaultAlertUpdateIntervalTicks);
    Scribe_Values.Look(
      ref EnableZeroAllocCollectionHelpers,
      nameof(EnableZeroAllocCollectionHelpers),
      true);
    Scribe_Values.Look(
      ref EnableZeroAllocRadial, nameof(EnableZeroAllocRadial), true);
    Scribe_Values.Look(
      ref EnableTextAndGrammarCache, nameof(EnableTextAndGrammarCache), true);

    Scribe_Values.Look(
      ref EnableXmlLoadCache, nameof(EnableXmlLoadCache), true);
    Scribe_Values.Look(
      ref EnableParallelPawnTicks, nameof(EnableParallelPawnTicks), false);
    Scribe_Values.Look(
      ref ParallelPawnTickCores,
      nameof(ParallelPawnTickCores),
      SettingsDefaults.DefaultParallelPawnTickCores);

    Scribe_Values.Look(
      ref PreferPeAlertThrottlingOverMg,
      nameof(PreferPeAlertThrottlingOverMg),
      false);
    Scribe_Values.Look(
      ref EnableDebugDiagnostics, nameof(EnableDebugDiagnostics), false);

    AlertUpdateIntervalTicks =
      SettingsDefaults.ClampAlertInterval(AlertUpdateIntervalTicks);
    ParallelPawnTickCores =
      SettingsDefaults.ClampParallelPawnTickCores(ParallelPawnTickCores);
    base.ExposeData();
  }

  private OptimizationSettings CloneValues() {
    var clone = (OptimizationSettings)MemberwiseClone();
    clone._bootSnapshot = null;
    return clone;
  }
}
