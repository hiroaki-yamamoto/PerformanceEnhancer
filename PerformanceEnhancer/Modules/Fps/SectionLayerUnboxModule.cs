using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Utils;
using PerformanceEnhancer.Settings;
using RimWorld;
using Verse;

namespace PerformanceEnhancer.Modules.Fps;

/// <summary>
/// OPT-FPS-01: Eliminates all 70 boxed <c>Enum.HasFlag</c> calls across
/// <see cref="SectionLayer_TerrainEdges"/> and
/// <see cref="SectionLayer_SubstructureProps"/> by transpiling them to
/// unboxed integer bitwise flag checks.
/// </summary>
public sealed class SectionLayerUnboxModule : IPatchModule {
  public const string ModuleId = "OPT-FPS-01";

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableSectionLayerUnbox);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableSectionLayerUnbox;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    var transpiler = new HarmonyMethod(
      typeof(SectionLayerUnboxModule), nameof(TranspileHasFlag));

    int count = 0;
    count += Patch(
      harmony, typeof(SectionLayer_TerrainEdges), "DrawCorners", transpiler);
    count += Patch(
      harmony, typeof(SectionLayer_TerrainEdges), "DrawLoop", transpiler);
    count += Patch(
      harmony, typeof(SectionLayer_TerrainEdges), "ShouldDrawLoop",
      transpiler);
    count += Patch(
      harmony, typeof(SectionLayer_SubstructureProps), "DrawCorners",
      transpiler);
    count += Patch(
      harmony, typeof(SectionLayer_SubstructureProps), "Regenerate",
      transpiler);

    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    // Stateless IL transpiler.
  }

  private static int Patch(
    Harmony harmony,
    Type type,
    string methodName,
    HarmonyMethod transpiler) {
    MethodInfo? method = AccessTools.Method(type, methodName);
    if (method == null) {
      throw new MissingMethodException(type.FullName, methodName);
    }
    harmony.Patch(method, transpiler: transpiler);
    return 1;
  }

  private static IEnumerable<CodeInstruction> TranspileHasFlag(
    IEnumerable<CodeInstruction> instructions) {
    var list = new List<CodeInstruction>(instructions);
    MethodInfo enumHasFlag = AccessTools.Method(
      typeof(Enum), nameof(Enum.HasFlag), new[] { typeof(Enum) });
    MethodInfo fastHasFlag = AccessTools.Method(
      typeof(EnumFlagHelper),
      nameof(EnumFlagHelper.HasFlag),
      new[] { typeof(int), typeof(int) });

    for (int i = 0; i + 3 < list.Count; i++) {
      // Pattern:
      //   box <EnumType>
      //   ldc.i4* (constant flag)
      //   box <EnumType>
      //   call Enum::HasFlag
      if (list[i].opcode == OpCodes.Box &&
          IsLdcI4(list[i + 1].opcode) &&
          list[i + 2].opcode == OpCodes.Box &&
          list[i + 3].Calls(enumHasFlag)) {
        list[i].opcode = OpCodes.Nop;
        list[i].operand = null;
        list[i + 2].opcode = OpCodes.Nop;
        list[i + 2].operand = null;
        list[i + 3].opcode = OpCodes.Call;
        list[i + 3].operand = fastHasFlag;
        i += 3;
      }
    }

    return list;
  }

  private static bool IsLdcI4(OpCode op) {
    return op == OpCodes.Ldc_I4 ||
      op == OpCodes.Ldc_I4_S ||
      op == OpCodes.Ldc_I4_0 ||
      op == OpCodes.Ldc_I4_1 ||
      op == OpCodes.Ldc_I4_2 ||
      op == OpCodes.Ldc_I4_3 ||
      op == OpCodes.Ldc_I4_4 ||
      op == OpCodes.Ldc_I4_5 ||
      op == OpCodes.Ldc_I4_6 ||
      op == OpCodes.Ldc_I4_7 ||
      op == OpCodes.Ldc_I4_8 ||
      op == OpCodes.Ldc_I4_M1;
  }
}
