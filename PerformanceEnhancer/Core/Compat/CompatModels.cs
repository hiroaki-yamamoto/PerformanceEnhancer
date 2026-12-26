namespace PerformanceEnhancer.Core.Compat;

/// <summary>
/// Runtime resolution outcome describing how a PerformanceEnhancer module
/// interacts with an active Missile Girl installation.
/// </summary>
public enum CompatStatus {
  /// <summary>Module runs independently with no overlap.</summary>
  Active,

  /// <summary>
  /// Module supersedes Missile Girl's implementation; user is advised to
  /// disable the overlapping Missile Girl toggle to avoid duplicate work.
  /// </summary>
  SupersededAdviseDisableMg,

  /// <summary>
  /// Module defers to Missile Girl's active submodule to avoid double
  /// patching or conflicting behavior.
  /// </summary>
  YieldedToMissileGirl,

  /// <summary>Module is disabled in PerformanceEnhancer settings.</summary>
  DisabledByUser,

  /// <summary>Module failed to apply and fell back to vanilla code.</summary>
  Failed
}

/// <summary>
/// Immutable compatibility decision returned by a module for UI display and
/// startup patch gating.
/// </summary>
/// <param name="Status">Resolved execution status.</param>
/// <param name="Reason">Short human-readable explanation.</param>
public readonly record struct CompatDecision(
  CompatStatus Status,
  string Reason) {
  /// <summary>
  /// Gets whether the module should apply its Harmony patches at startup.
  /// </summary>
  public bool ShouldApply =>
    Status == CompatStatus.Active ||
    Status == CompatStatus.SupersededAdviseDisableMg;

  /// <summary>Standard active decision.</summary>
  public static CompatDecision Active { get; } =
    new(CompatStatus.Active, string.Empty);
}

/// <summary>
/// Immutable snapshot of detected Missile Girl (<c>vr.missilegirl</c>)
/// installation and submodule flags.
/// </summary>
/// <param name="IsInstalled">True when Missile Girl is active.</param>
/// <param name="BeautyPatchActive">True if MG beauty patch is on.</param>
/// <param name="SoyuzActive">True if MG Soyuz module is active.</param>
/// <param name="StatPatchActive">True if MG stat patch is active.</param>
/// <param name="TempPatchActive">True if MG temp cache is active.</param>
/// <param name="RepairPatchActive">True if MG repair patch is active.</param>
/// <param name="DeepDrillPatchActive">True if MG drill patch is on.</param>
/// <param name="ProtonActive">True if MG Proton alert module is on.</param>
/// <param name="GagarinActive">True if MG Gagarin XML cache is on.</param>
public sealed record MissileGirlState(
  bool IsInstalled,
  bool BeautyPatchActive = false,
  bool SoyuzActive = false,
  bool StatPatchActive = false,
  bool TempPatchActive = false,
  bool RepairPatchActive = false,
  bool DeepDrillPatchActive = false,
  bool ProtonActive = false,
  bool GagarinActive = false) {
  /// <summary>Singleton state representing no Missile Girl install.</summary>
  public static MissileGirlState NotInstalled { get; } = new(false);

  /// <summary>
  /// Resolves a supersession area where PerformanceEnhancer prefers its
  /// own exact thread-safe algorithm without stacking duplicate patches.
  /// </summary>
  /// <param name="mgModuleActive">True if MG overlapping patch is on.</param>
  /// <param name="areaLabel">Short area description for notices.</param>
  /// <returns>Decision to apply or advise disabling MG first.</returns>
  public CompatDecision ResolveSupersede(
    bool mgModuleActive,
    string areaLabel) {
    if (!IsInstalled || !mgModuleActive) {
      return CompatDecision.Active;
    }
    return new CompatDecision(
      CompatStatus.YieldedToMissileGirl,
      $"Disable Missile Girl {areaLabel} to enable PE's exact cache.");
  }

  /// <summary>
  /// Resolves cooperative alert throttling with Missile Girl Proton.
  /// </summary>
  /// <param name="preferPe">User opt-in to prefer PE over Proton.</param>
  /// <returns>Compatibility decision.</returns>
  public CompatDecision ResolveProton(bool preferPe) {
    if (!IsInstalled || !ProtonActive) {
      return CompatDecision.Active;
    }
    if (preferPe) {
      return new CompatDecision(
        CompatStatus.SupersededAdviseDisableMg,
        "Disable Missile Girl Proton to avoid duplicate throttling.");
    }
    return new CompatDecision(
      CompatStatus.YieldedToMissileGirl,
      "Yielded to Missile Girl Proton.");
  }

  /// <summary>
  /// Resolves cooperative XML caching with Missile Girl Gagarin.
  /// </summary>
  /// <returns>Compatibility decision.</returns>
  public CompatDecision ResolveGagarin() {
    if (!IsInstalled || !GagarinActive) {
      return CompatDecision.Active;
    }
    return new CompatDecision(
      CompatStatus.YieldedToMissileGirl,
      "Yielded to Missile Girl Gagarin XML cache.");
  }
}
