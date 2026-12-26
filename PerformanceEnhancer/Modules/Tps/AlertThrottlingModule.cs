using HarmonyLib;
using PerformanceEnhancer.Compat;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Core.Settings;
using PerformanceEnhancer.Settings;
using RimWorld;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// OPT-TPS-11: Throttles <see cref="AlertsReadout.AlertsReadoutUpdate"/> to
/// run at the live user-configured tick interval (no restart required).
/// Packs (mapIndex, tick) into a single atomic 64-bit state to prevent
/// torn reads across threads. Cooperates with Missile Girl Proton by default
/// unless overridden.
/// </summary>
public sealed class AlertThrottlingModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-11";

  private const long UninitializedState = long.MinValue;

  // Packed as ((long)mapIndex << 32) | (uint)tick; UninitializedState uses
  // int.MinValue in the high word, which is never a valid map index.
  private static long _lastState = UninitializedState;

  /// <summary>Initializes the OPT-TPS-11 module descriptor.</summary>
  public AlertThrottlingModule()
    : base(
      ModuleId,
      nameof(OptimizationSettings.EnableAlertThrottling),
      requiresRestart: false) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableAlertThrottling;

  /// <inheritdoc />
  public override CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) =>
    compat.ResolveProton(settings.PreferPeAlertThrottlingOverMg);

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    int count = HarmonyPatchHelper.PatchRequired(
      harmony,
      typeof(AlertsReadout),
      nameof(AlertsReadout.AlertsReadoutUpdate),
      Type.EmptyTypes,
      typeof(AlertThrottlingModule),
      prefix: nameof(PrefixAlertsUpdate));

    return PatchApplyResult.Succeeded(
      this,
      ResolveCompat(MissileGirlCompat.Current, settings),
      count);
  }

  /// <inheritdoc />
  public override void OnWorldOrMapReset() {
    Volatile.Write(ref _lastState, UninitializedState);
  }

  private static bool PrefixAlertsUpdate() {
    OptimizationSettings settings = PerformanceEnhancerMod.Settings;
    if (!settings.EnableAlertThrottling) {
      return true;
    }
    int interval = SettingsDefaults.ClampAlertInterval(
      settings.AlertUpdateIntervalTicks);
    if (interval <= 1) {
      return true;
    }

    int tick = Find.TickManager?.TicksGame ?? 0;
    int mapIndex = Find.CurrentMap?.Index ?? -1;
    long nextState = ((long)mapIndex << 32) | (uint)tick;

    while (true) {
      long prevState = Volatile.Read(ref _lastState);
      if (prevState != UninitializedState) {
        int prevMap = (int)(prevState >> 32);
        int prevTick = (int)(uint)prevState;
        if (prevMap == mapIndex &&
            (uint)(tick - prevTick) < (uint)interval) {
          ModuleDiagnostics.RecordHit(ModuleId);
          return false;
        }
      }

      if (Interlocked.CompareExchange(
          ref _lastState, nextState, prevState) == prevState) {
        ModuleDiagnostics.RecordMiss(ModuleId);
        return true;
      }
    }
  }
}
