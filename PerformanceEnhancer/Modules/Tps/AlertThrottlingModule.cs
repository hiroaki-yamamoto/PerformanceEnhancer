using HarmonyLib;
using PerformanceEnhancer.Compat;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Core.Settings;
using PerformanceEnhancer.Settings;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// OPT-TPS-11: Throttles <see cref="AlertsReadout.AlertsReadoutUpdate"/>
/// alert recalculation to run at the live user-configured tick interval (no
/// restart required) while keeping per-frame
/// <see cref="Alert.AlertActiveUpdate"/> and mouseover highlight maintenance
/// running for already-active alerts. Packs (mapIndex, tick) into a single
/// atomic 64-bit state to prevent torn reads across threads. Cooperates with
/// Missile Girl Proton by default unless overridden.
/// </summary>
public sealed class AlertThrottlingModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-11";

  private const long UninitializedState = long.MinValue;
  // Mirrors RimWorld.AlertsReadout.StartTickDelay and Log.ErrorOnce key.
  private const int StartTickDelay = 600;
  private const int AlertUpdateErrorKey = 743575;

  // Packed as ((long)mapIndex << 32) | (uint)tick; UninitializedState uses
  // int.MinValue in the high word, which is never a valid map index.
  private static long _lastState = UninitializedState;
  private static AccessTools.FieldRef<AlertsReadout, List<Alert>>?
    _activeAlertsRef;
  private static AccessTools.FieldRef<AlertsReadout, int>?
    _mouseoverAlertIndexRef;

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
    AccessTools.FieldRef<AlertsReadout, List<Alert>> activeAlertsRef =
      AccessTools.FieldRefAccess<AlertsReadout, List<Alert>>("activeAlerts");
    AccessTools.FieldRef<AlertsReadout, int> mouseoverRef =
      AccessTools.FieldRefAccess<AlertsReadout, int>("mouseoverAlertIndex");
    Volatile.Write(ref _activeAlertsRef, activeAlertsRef);
    Volatile.Write(ref _mouseoverAlertIndexRef, mouseoverRef);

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

  private static bool PrefixAlertsUpdate(AlertsReadout __instance) {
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
          RunSkippedFrameMaintenance(__instance, tick);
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

  /// <summary>
  /// Runs the lightweight per-frame tail of
  /// <see cref="AlertsReadout.AlertsReadoutUpdate"/> on skipped frames.
  /// <see cref="Alert_Critical.AlertActiveUpdate"/> checks
  /// <c>lastActiveFrame &lt; Time.frameCount - 1</c> and re-emits
  /// <c>MessageCriticalAlert</c> whenever a frame is missed, so active alerts
  /// must still update every frame.
  /// </summary>
  private static void RunSkippedFrameMaintenance(
    AlertsReadout readout,
    int tick) {
    int endTick = Find.TutorialState?.endTick ?? 0;
    if (Mathf.Max(tick, endTick) < StartTickDelay) {
      return;
    }

    AccessTools.FieldRef<AlertsReadout, List<Alert>>? activeAlertsRef =
      Volatile.Read(ref _activeAlertsRef);
    if (activeAlertsRef == null) {
      return;
    }
    List<Alert>? activeAlerts = activeAlertsRef(readout);
    if (activeAlerts == null) {
      return;
    }

    if (Find.Storyteller?.def?.disableAlerts == true) {
      activeAlerts.Clear();
      return;
    }

    for (int i = activeAlerts.Count - 1; i >= 0; i--) {
      Alert alert = activeAlerts[i];
      try {
        alert.AlertActiveUpdate();
      } catch (Exception ex) {
        Log.ErrorOnce(
          "Exception updating alert " + alert?.ToString() + ": " + ex,
          AlertUpdateErrorKey);
        activeAlerts.RemoveAt(i);
      }
    }

    AccessTools.FieldRef<AlertsReadout, int>? mouseoverRef =
      Volatile.Read(ref _mouseoverAlertIndexRef);
    if (mouseoverRef == null) {
      return;
    }
    ref int mouseoverAlertIndex = ref mouseoverRef(readout);
    if (mouseoverAlertIndex >= 0 &&
        mouseoverAlertIndex < activeAlerts.Count) {
      IEnumerable<GlobalTargetInfo>? allCulprits =
        activeAlerts[mouseoverAlertIndex].GetReport().AllCulprits;
      if (allCulprits != null) {
        foreach (GlobalTargetInfo target in allCulprits) {
          TargetHighlighter.Highlight(target);
        }
      }
    }
    mouseoverAlertIndex = -1;
  }
}
