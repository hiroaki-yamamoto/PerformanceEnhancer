using PerformanceEnhancer.Bootstrap;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Settings;
using PerformanceEnhancer.UI;
using UnityEngine;
using Verse;

namespace PerformanceEnhancer;

/// <summary>
/// Main RimWorld Mod entry point owning settings persistence and the native
/// Mod Settings window.
/// </summary>
public sealed class PerformanceEnhancerMod : Mod {
  private readonly SettingsWindowDrawer _drawer = new();

  /// <summary>Active settings instance loaded by RimWorld.</summary>
  public static OptimizationSettings Settings { get; private set; } = new();

  /// <summary>Initializes settings and prepares the mod entry point.</summary>
  public PerformanceEnhancerMod(ModContentPack content) : base(content) {
    Settings = GetSettings<OptimizationSettings>();
    ModuleDiagnostics.Enabled = Settings.EnableDebugDiagnostics;
  }

  /// <inheritdoc />
  public override string SettingsCategory() => "PE_ModName".Translate();

  /// <inheritdoc />
  public override void DoSettingsWindowContents(Rect inRect) {
    _drawer.Draw(inRect, Settings, PatchBootstrap.Registry);
    base.DoSettingsWindowContents(inRect);
  }
}
