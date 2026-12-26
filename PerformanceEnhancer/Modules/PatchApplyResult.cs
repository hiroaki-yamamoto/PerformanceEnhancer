using PerformanceEnhancer.Core.Compat;

namespace PerformanceEnhancer.Modules;

/// <summary>
/// Captures the outcome of attempting to initialize a single patch module.
/// </summary>
/// <param name="ModuleId">Canonical module ID.</param>
/// <param name="SettingKey">Associated settings key.</param>
/// <param name="Decision">Compatibility/runtime status.</param>
/// <param name="PatchedCount">Number of Harmony patches applied.</param>
/// <param name="ErrorMessage">Exception message when failed.</param>
public sealed record PatchApplyResult(
  string ModuleId,
  string SettingKey,
  CompatDecision Decision,
  int PatchedCount,
  string? ErrorMessage = null) {
  /// <summary>Creates a success result.</summary>
  public static PatchApplyResult Succeeded(
    IPatchModule module,
    CompatDecision decision,
    int patchedCount) =>
    new(module.Id, module.SettingKey, decision, patchedCount);

  /// <summary>Creates a skipped result (disabled or yielded).</summary>
  public static PatchApplyResult Skipped(
    IPatchModule module,
    CompatDecision decision) =>
    new(module.Id, module.SettingKey, decision, 0);

  /// <summary>Creates a failure result.</summary>
  public static PatchApplyResult Failed(
    IPatchModule module,
    string errorMessage) =>
    new(
      module.Id,
      module.SettingKey,
      new CompatDecision(CompatStatus.Failed, errorMessage),
      0,
      errorMessage);
}
