using HarmonyLib;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Settings;

namespace PerformanceEnhancer.Modules;

/// <summary>
/// Base implementation of <see cref="IPatchModule"/> supplying default
/// metadata, compatibility policy, and lifecycle reset behavior so concrete
/// modules focus solely on their optimization logic.
/// </summary>
public abstract class PatchModuleBase : IPatchModule {
  /// <summary>
  /// Initializes module identity metadata.
  /// </summary>
  /// <param name="id">Canonical module ID (e.g., OPT-TPS-01).</param>
  /// <param name="settingKey">Matching key on OptimizationSettings.</param>
  /// <param name="requiresRestart">
  /// Whether toggling this module requires restarting RimWorld.
  /// </param>
  protected PatchModuleBase(
    string id,
    string settingKey,
    bool requiresRestart = true) {
    Id = id;
    SettingKey = settingKey;
    RequiresRestart = requiresRestart;
  }

  /// <inheritdoc />
  public string Id { get; }

  /// <inheritdoc />
  public string SettingKey { get; }

  /// <inheritdoc />
  public bool RequiresRestart { get; }

  /// <inheritdoc />
  public abstract bool IsEnabled(OptimizationSettings settings);

  /// <inheritdoc />
  public virtual CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public abstract PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings);

  /// <inheritdoc />
  public virtual void OnWorldOrMapReset() {
  }
}
