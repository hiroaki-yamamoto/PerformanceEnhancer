using System;
using System.Reflection;
using System.Threading;
using HarmonyLib;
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
/// Cooperates with Missile Girl Proton by default unless overridden.
/// </summary>
public sealed class AlertThrottlingModule : IPatchModule {
  public const string ModuleId = "OPT-TPS-11";

  private static int _lastUpdateTick = -1;
  private static int _lastMapIndex = -999;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableAlertThrottling);

  /// <inheritdoc />
  public bool RequiresRestart => false;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableAlertThrottling;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) =>
    compat.ResolveProton(settings.PreferPeAlertThrottlingOverMg);

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    MethodInfo update = AccessTools.Method(
      typeof(AlertsReadout),
      nameof(AlertsReadout.AlertsReadoutUpdate),
      Type.EmptyTypes)
      ?? throw new MissingMethodException(
        nameof(AlertsReadout), nameof(AlertsReadout.AlertsReadoutUpdate));

    harmony.Patch(
      update,
      prefix: new HarmonyMethod(
        typeof(AlertThrottlingModule), nameof(PrefixAlertsUpdate)));

    return PatchApplyResult.Succeeded(
      this,
      ResolveCompat(Compat.MissileGirlCompat.Current, settings),
      1);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    Volatile.Write(ref _lastUpdateTick, -1);
    Volatile.Write(ref _lastMapIndex, -999);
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
    int prevTick = Volatile.Read(ref _lastUpdateTick);
    int prevMap = Volatile.Read(ref _lastMapIndex);

    if (prevTick >= 0 &&
        prevMap == mapIndex &&
        (uint)(tick - prevTick) < (uint)interval) {
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }

    Volatile.Write(ref _lastUpdateTick, tick);
    Volatile.Write(ref _lastMapIndex, mapIndex);
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }
}
