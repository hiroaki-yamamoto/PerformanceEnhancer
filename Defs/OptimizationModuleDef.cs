using Verse;

namespace PerformanceEnhancer.Defs;

/// <summary>
/// Metadata descriptor Def documenting an optimization module exposed by
/// Performance Enhancer. Contains no gameplay entities or save state.
/// </summary>
public sealed class OptimizationModuleDef : Def {
  /// <summary>Canonical module identifier (e.g., OPT-TPS-01).</summary>
  public string moduleId = string.Empty;

  /// <summary>Matching property name on OptimizationSettings.</summary>
  public string settingKey = string.Empty;

  /// <summary>UI tab group name (TPS, FPS, GC, Load, Exp).</summary>
  public string group = "TPS";

  /// <summary>Whether toggling this module requires a game restart.</summary>
  public bool requiresRestart = true;
}
