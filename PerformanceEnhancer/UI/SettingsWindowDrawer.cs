using System.Globalization;
using System.Text;
using PerformanceEnhancer.Compat;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Core.Parallel;
using PerformanceEnhancer.Core.Settings;
using PerformanceEnhancer.Modules;
using PerformanceEnhancer.Modules.Tps;
using PerformanceEnhancer.Settings;
using RimWorld;
using UnityEngine;
using Verse;

namespace PerformanceEnhancer.UI;

/// <summary>
/// Renders Performance Enhancer's Mod Settings screen using strictly native
/// RimWorld UI widgets, tabs, and typography.
/// </summary>
public sealed class SettingsWindowDrawer {
  private enum SettingsTab {
    Tps = 0,
    FpsGc = 1,
    Compat = 2,
    Experimental = 3
  }

  private static readonly Color BannerColor = new(1f, 0.85f, 0.35f);
  private static readonly Color WarningColor = new(1f, 0.7f, 0.35f);

  private readonly float[] _contentHeights = { 760f, 360f, 760f, 240f };
  private List<TabRecord>? _tabs;
  private SettingsTab _activeTab = SettingsTab.Tps;
  private Vector2 _scrollPosition;

  /// <summary>
  /// Draws the full settings window inside <paramref name="inRect"/>.
  /// </summary>
  /// <param name="inRect">Available settings pane rectangle.</param>
  /// <param name="settings">Active optimization settings instance.</param>
  /// <param name="registry">Startup module status registry.</param>
  public void Draw(
    Rect inRect,
    OptimizationSettings settings,
    PatchModuleRegistry registry) {
    List<TabRecord> tabs = EnsureTabs();

    Rect tabArea = new(
      inRect.x, inRect.y + 40f, inRect.width, inRect.height - 84f);
    Widgets.DrawMenuSection(tabArea);
    TabDrawer.DrawTabs(tabArea, tabs);

    float bannerHeight = settings.HasPendingRestart() ? 26f : 0f;
    Rect inner = tabArea.ContractedBy(12f);
    if (bannerHeight > 0f) {
      Rect bannerRect = new(inner.x, inner.y, inner.width, bannerHeight);
      Color prev = GUI.color;
      GUI.color = BannerColor;
      Text.Font = GameFont.Tiny;
      Widgets.Label(bannerRect, "PE_RestartBanner".Translate());
      Text.Font = GameFont.Small;
      GUI.color = prev;
      inner.y += bannerHeight + 4f;
      inner.height -= bannerHeight + 4f;
    }

    int tabIdx = (int)_activeTab;
    float viewHeight = Mathf.Max(inner.height, _contentHeights[tabIdx]);
    Rect viewRect = new(0f, 0f, inner.width - 16f, viewHeight);
    Widgets.BeginScrollView(inner, ref _scrollPosition, viewRect);
    var listing = new Listing_Standard();
    listing.Begin(viewRect);

    switch (_activeTab) {
      case SettingsTab.Tps:
        DrawTpsTab(listing, settings, registry);
        break;
      case SettingsTab.FpsGc:
        DrawFpsGcTab(listing, settings, registry);
        break;
      case SettingsTab.Compat:
        DrawCompatTab(listing, settings, registry);
        break;
      case SettingsTab.Experimental:
        DrawExperimentalTab(listing, settings, registry);
        break;
    }

    _contentHeights[tabIdx] = listing.CurHeight + 24f;
    listing.End();
    Widgets.EndScrollView();

    Rect footer = new(inRect.x, inRect.yMax - 34f, inRect.width, 30f);
    float btnWidth = 220f;
    if (Widgets.ButtonText(
        new Rect(footer.x, footer.y, btnWidth, footer.height),
        "PE_ResetDefaults".Translate())) {
      settings.ResetDefaults();
      ModuleDiagnostics.Enabled = settings.EnableDebugDiagnostics;
      ParallelPawnTickModule.SetMaxDegreeOfParallelism(
        settings.ParallelPawnTickCores);
    }
    if (Widgets.ButtonText(
        new Rect(footer.x + btnWidth + 12f, footer.y, btnWidth, footer.height),
        "PE_CopySummary".Translate())) {
      GUIUtility.systemCopyBuffer = BuildSummary(settings, registry);
      Messages.Message(
        "PE_SummaryCopied".Translate(),
        MessageTypeDefOf.TaskCompletion,
        false);
    }
  }

  private List<TabRecord> EnsureTabs() {
    if (_tabs != null) {
      return _tabs;
    }
    _tabs = new List<TabRecord>(4) {
      new(
        "PE_Tab_Tps".Translate(),
        () => SelectTab(SettingsTab.Tps),
        () => _activeTab == SettingsTab.Tps),
      new(
        "PE_Tab_FpsGc".Translate(),
        () => SelectTab(SettingsTab.FpsGc),
        () => _activeTab == SettingsTab.FpsGc),
      new(
        "PE_Tab_Compat".Translate(),
        () => SelectTab(SettingsTab.Compat),
        () => _activeTab == SettingsTab.Compat),
      new(
        "PE_Tab_Experimental".Translate(),
        () => SelectTab(SettingsTab.Experimental),
        () => _activeTab == SettingsTab.Experimental)
    };
    return _tabs;
  }

  private void SelectTab(SettingsTab tab) {
    if (_activeTab != tab) {
      _activeTab = tab;
      _scrollPosition = Vector2.zero;
    }
  }

  private static void DrawTpsTab(
    Listing_Standard listing,
    OptimizationSettings s,
    PatchModuleRegistry registry) {
    CheckboxWithStatus(
      listing, "OPT-TPS-01", "PE_EnableReservationIndex",
      ref s.EnableReservationIndex, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-02", "PE_EnableBeautyCellCache",
      ref s.EnableBeautyCellCache, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-03a", "PE_EnableThoughtCache",
      ref s.EnableThoughtCache, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-03b", "PE_EnableColonyAggregateCache",
      ref s.EnableColonyAggregateCache, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-03c", "PE_EnableStyleDominanceCache",
      ref s.EnableStyleDominanceCache, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-04", "PE_EnableWorldPawnIndex",
      ref s.EnableWorldPawnIndex, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-05", "PE_EnableWorkSearchReorder",
      ref s.EnableWorkSearchReorder, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-06", "PE_EnableHaulStorageCache",
      ref s.EnableHaulStorageCache, registry);

    listing.GapLine();
    CheckboxWithStatus(
      listing, "OPT-TPS-07", "PE_EnableStatCache",
      ref s.EnableStatCache, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-08", "PE_EnableComfortTempCache",
      ref s.EnableComfortTempCache, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-09a", "PE_EnableRegionUpdateSkip",
      ref s.EnableRegionUpdateSkip, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-09b", "PE_EnablePathFinderPooling",
      ref s.EnablePathFinderPooling, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-10a", "PE_EnableRepairableEarlyExit",
      ref s.EnableRepairableEarlyExit, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-10b", "PE_EnableDeepDrillFastPath",
      ref s.EnableDeepDrillFastPath, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-10c", "PE_EnableHungryPawnTickCache",
      ref s.EnableHungryPawnTickCache, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-10d", "PE_EnableContainerPawnCache",
      ref s.EnableContainerPawnCache, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-10e", "PE_EnableFactionPawnTypeCache",
      ref s.EnableFactionPawnTypeCache, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-10f", "PE_EnableHotPathDiagnosticGuards",
      ref s.EnableHotPathDiagnosticGuards, registry);
    CheckboxWithStatus(
      listing, "OPT-TPS-11", "PE_EnableAlertThrottling",
      ref s.EnableAlertThrottling, registry);

    string intervalLabel = "PE_AlertUpdateIntervalTicks".Translate(
      s.AlertUpdateIntervalTicks);
    float raw = listing.SliderLabeled(
      intervalLabel,
      s.AlertUpdateIntervalTicks,
      SettingsDefaults.MinAlertUpdateIntervalTicks,
      SettingsDefaults.MaxAlertUpdateIntervalTicks);
    s.AlertUpdateIntervalTicks = SettingsDefaults.ClampAlertInterval(
      Mathf.RoundToInt(raw));
  }

  private static void DrawFpsGcTab(
    Listing_Standard listing,
    OptimizationSettings s,
    PatchModuleRegistry registry) {
    CheckboxWithStatus(
      listing, "OPT-FPS-01", "PE_EnableSectionLayerUnbox",
      ref s.EnableSectionLayerUnbox, registry);
    CheckboxWithStatus(
      listing, "OPT-FPS-02", "PE_EnableSectionLayerPooling",
      ref s.EnableSectionLayerPooling, registry);
    CheckboxWithStatus(
      listing, "OPT-FPS-03", "PE_EnableDrawStringGuards",
      ref s.EnableDrawStringGuards, registry);

    listing.GapLine();
    CheckboxWithStatus(
      listing, "OPT-GC-01", "PE_EnableZeroAllocCollectionHelpers",
      ref s.EnableZeroAllocCollectionHelpers, registry);
    CheckboxWithStatus(
      listing, "OPT-GC-02", "PE_EnableZeroAllocRadial",
      ref s.EnableZeroAllocRadial, registry);
    CheckboxWithStatus(
      listing, "OPT-GC-03", "PE_EnableTextAndGrammarCache",
      ref s.EnableTextAndGrammarCache, registry);
    CheckboxWithStatus(
      listing, "OPT-GC-04", "PE_EnableXmlLoadCache",
      ref s.EnableXmlLoadCache, registry);
  }

  private static void DrawCompatTab(
    Listing_Standard listing,
    OptimizationSettings s,
    PatchModuleRegistry registry) {
    MissileGirlState mg = MissileGirlCompat.Current;
    listing.Label(
      mg.IsInstalled
        ? "PE_MgDetected".Translate()
        : "PE_MgNotDetected".Translate());
    listing.CheckboxLabeled(
      "PE_PreferPeAlertThrottlingOverMg".Translate(),
      ref s.PreferPeAlertThrottlingOverMg,
      "PE_PreferPeAlertThrottlingOverMg_Tip".Translate());

    bool prevDiag = s.EnableDebugDiagnostics;
    listing.CheckboxLabeled(
      "PE_EnableDebugDiagnostics".Translate(),
      ref s.EnableDebugDiagnostics,
      "PE_EnableDebugDiagnostics_Tip".Translate());
    if (prevDiag != s.EnableDebugDiagnostics) {
      ModuleDiagnostics.Enabled = s.EnableDebugDiagnostics;
    }

    listing.GapLine();
    listing.Label("PE_DiagnosticsHeader".Translate());
    Text.Font = GameFont.Tiny;
    PatchApplyResult[] results = registry.SnapshotResults();
    for (int i = 0; i < results.Length; i++) {
      PatchApplyResult r = results[i];
      string statusText = FormatStatus(r.Decision.Status);
      string detail = string.IsNullOrEmpty(r.Decision.Reason)
        ? string.Empty
        : $" - {r.Decision.Reason}";
      listing.Label(
        $"{r.ModuleId}: {statusText} ({r.PatchedCount} patches){detail}");
    }
    Text.Font = GameFont.Small;
  }

  private static void DrawExperimentalTab(
    Listing_Standard listing,
    OptimizationSettings s,
    PatchModuleRegistry registry) {
    Color prev = GUI.color;
    GUI.color = WarningColor;
    listing.Label("PE_ExperimentalWarning".Translate());
    GUI.color = prev;
    listing.Gap();
    CheckboxWithStatus(
      listing, "OPT-TPS-12", "PE_EnableParallelPawnTicks",
      ref s.EnableParallelPawnTicks, registry);
    if (s.EnableParallelPawnTicks) {
      int maxCores = SettingsDefaults.MaxParallelPawnTickCores;
      int prevCores = s.ParallelPawnTickCores;
      s.ParallelPawnTickCores = SettingsDefaults.ClampParallelPawnTickCores(
        s.ParallelPawnTickCores, maxCores);
      string coresLabel = "PE_ParallelPawnTickCores".Translate(
        s.ParallelPawnTickCores, maxCores);
      if (maxCores > SettingsDefaults.MinParallelPawnTickCores) {
        float raw = listing.SliderLabeled(
          coresLabel,
          s.ParallelPawnTickCores,
          SettingsDefaults.MinParallelPawnTickCores,
          maxCores);
        s.ParallelPawnTickCores = SettingsDefaults.ClampParallelPawnTickCores(
          Mathf.RoundToInt(raw), maxCores);
      } else {
        listing.Label(coresLabel);
      }
      if (s.ParallelPawnTickCores != prevCores) {
        ParallelPawnTickModule.SetMaxDegreeOfParallelism(
          s.ParallelPawnTickCores);
      }
      Text.Font = GameFont.Tiny;
      listing.Label("PE_ParallelPawnTickCores_Tip".Translate());
      listing.Gap(6f);
      listing.Label(
        "PE_ParallelPawnTickStats".Translate(
          ParallelTickContext.LastWorkerCount,
          ParallelTickContext.LastBatchPawnCount,
          ParallelTickContext.TotalBatches,
          ParallelTickContext.TotalPawnsProcessed,
          ParallelTickContext.TotalDeferredActions,
          ParallelTickContext.TotalErrors));
      Text.Font = GameFont.Small;
    }
  }

  private static void CheckboxWithStatus(
    Listing_Standard listing,
    string moduleId,
    string key,
    ref bool value,
    PatchModuleRegistry registry) {
    string suffix = string.Empty;
    if (registry.TryGetResult(moduleId, out PatchApplyResult? res) &&
        res != null) {
      suffix = $" [{FormatStatus(res.Decision.Status)}]";
    }
    listing.CheckboxLabeled(
      key.Translate() + suffix,
      ref value,
      (key + "_Tip").Translate());
  }

  private static string FormatStatus(CompatStatus status) {
    return status switch {
      CompatStatus.Active => "PE_Status_Active".Translate(),
      CompatStatus.SupersededAdviseDisableMg =>
        "PE_Status_Superseded".Translate(),
      CompatStatus.YieldedToMissileGirl => "PE_Status_Yielded".Translate(),
      CompatStatus.DisabledByUser => "PE_Status_Disabled".Translate(),
      CompatStatus.Failed => "PE_Status_Failed".Translate(),
      _ => status.ToString()
    };
  }

  private static string BuildSummary(
    OptimizationSettings settings,
    PatchModuleRegistry registry) {
    CultureInfo inv = CultureInfo.InvariantCulture;
    var sb = new StringBuilder(512);
    sb.AppendLine("PerformanceEnhancer Compatibility Summary");
    sb.AppendLine(
      inv, $"MissileGirl Active: {MissileGirlCompat.Current.IsInstalled}");
    sb.AppendLine(inv, $"Pending Restart: {settings.HasPendingRestart()}");
    sb.AppendLine(
      inv,
      $"Parallel Pawn Tick Cores: {settings.ParallelPawnTickCores} / " +
      $"{SettingsDefaults.MaxParallelPawnTickCores}");
    sb.AppendLine(
      inv,
      $"Parallel Stats: lastWorkers={ParallelTickContext.LastWorkerCount}," +
      $" lastPawns={ParallelTickContext.LastBatchPawnCount}, " +
      $"batches={ParallelTickContext.TotalBatches}, " +
      $"pawns={ParallelTickContext.TotalPawnsProcessed}, " +
      $"deferred={ParallelTickContext.TotalDeferredActions}, " +
      $"errors={ParallelTickContext.TotalErrors}");
    foreach (PatchApplyResult r in registry.SnapshotResults()) {
      sb.AppendLine(
        inv,
        $"- {r.ModuleId} ({r.SettingKey}): {r.Decision.Status} " +
        $"[{r.PatchedCount}] {r.ErrorMessage ?? r.Decision.Reason}");
    }
    return sb.ToString();
  }
}
