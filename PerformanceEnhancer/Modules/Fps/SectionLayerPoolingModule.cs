using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Core.Pools;
using PerformanceEnhancer.Settings;
using Verse;

namespace PerformanceEnhancer.Modules.Fps;

/// <summary>
/// OPT-FPS-02: Reuses thread-local cleared <c>bool[]</c> scratch buffers in
/// <see cref="SectionLayer_EdgeShadows.Regenerate"/> to avoid allocating
/// three transient arrays on every section rebuild.
/// </summary>
public sealed class SectionLayerPoolingModule : IPatchModule {
  public const string ModuleId = "OPT-FPS-02";

  private static bool _active;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableSectionLayerPooling);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableSectionLayerPooling;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    MethodInfo edgeShadows = AccessTools.Method(
      typeof(SectionLayer_EdgeShadows),
      nameof(SectionLayer_EdgeShadows.Regenerate),
      Type.EmptyTypes)
      ?? throw new MissingMethodException(
        nameof(SectionLayer_EdgeShadows),
        nameof(SectionLayer_EdgeShadows.Regenerate));

    harmony.Patch(
      edgeShadows,
      transpiler: new HarmonyMethod(
        typeof(SectionLayerPoolingModule), nameof(TranspileBoolArrays)));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, 1);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    ThreadStaticArraySlots.ResetCurrentThread();
  }

  private static bool[] RentClearedBoolArray(int length) {
    if (!_active) {
      return new bool[length];
    }
    ModuleDiagnostics.RecordHit(ModuleId);
    return ThreadStaticArraySlots.RentClearedBoolArray(length);
  }

  private static IEnumerable<CodeInstruction> TranspileBoolArrays(
    IEnumerable<CodeInstruction> instructions) {
    MethodInfo rentMethod = AccessTools.Method(
      typeof(SectionLayerPoolingModule), nameof(RentClearedBoolArray));
    foreach (CodeInstruction instr in instructions) {
      if (instr.opcode == OpCodes.Newarr &&
          instr.operand is Type t &&
          t == typeof(bool)) {
        yield return new CodeInstruction(OpCodes.Call, rentMethod) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
  }
}

/// <summary>
/// OPT-FPS-03: Audited per-frame diagnostic string handlers in
/// <see cref="DynamicDrawManager.DrawDynamicThings"/> and
/// <see cref="PawnRenderTree"/>. In RimWorld 1.7.5041 those handlers are
/// already guarded inside error/catch branches, so no high-frequency Prefix
/// overhead is injected.
/// </summary>
public sealed class DrawStringGuardModule : IPatchModule {
  public const string ModuleId = "OPT-FPS-03";

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableDrawStringGuards);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableDrawStringGuards;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _ = harmony;
    return PatchApplyResult.Succeeded(
      this,
      new CompatDecision(
        CompatStatus.Active,
        "Audited: 1.7.5041 handlers are already error-branch guarded."),
      0);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
  }
}
