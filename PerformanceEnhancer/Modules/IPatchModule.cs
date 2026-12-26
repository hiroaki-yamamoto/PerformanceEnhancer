using HarmonyLib;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Settings;

namespace PerformanceEnhancer.Modules;

/// <summary>
/// Contract implemented by every independent optimization module registered
/// with <see cref="PatchModuleRegistry"/>.
/// </summary>
public interface IPatchModule {
  /// <summary>Canonical module ID (e.g., OPT-TPS-01).</summary>
  string Id { get; }

  /// <summary>Corresponding setting key in OptimizationSettings.</summary>
  string SettingKey { get; }

  /// <summary>True when toggling this module requires a restart.</summary>
  bool RequiresRestart { get; }

  /// <summary>Returns whether the user enabled this module.</summary>
  bool IsEnabled(OptimizationSettings settings);

  /// <summary>Evaluates Missile Girl interoperability policy.</summary>
  CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings);

  /// <summary>Applies Harmony patches for this module.</summary>
  PatchApplyResult Apply(Harmony harmony, OptimizationSettings settings);

  /// <summary>Clears all map-scoped and world-scoped module caches.</summary>
  void OnWorldOrMapReset();
}
