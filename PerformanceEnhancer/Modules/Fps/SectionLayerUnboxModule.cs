using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Utils;
using PerformanceEnhancer.Settings;
using RimWorld;

namespace PerformanceEnhancer.Modules.Fps;

/// <summary>
/// OPT-FPS-01: Eliminates all 70 boxed <c>Enum.HasFlag</c> calls across
/// <see cref="SectionLayer_TerrainEdges"/> and
/// <see cref="SectionLayer_SubstructureProps"/> by transpiling them to
/// unboxed integer bitwise flag checks.
/// </summary>
public sealed class SectionLayerUnboxModule : PatchModuleBase {
  public const string ModuleId = "OPT-FPS-01";

  /// <summary>Initializes the OPT-FPS-01 module descriptor.</summary>
  public SectionLayerUnboxModule()
    : base(ModuleId, nameof(OptimizationSettings.EnableSectionLayerUnbox)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableSectionLayerUnbox;

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    Type patchType = typeof(SectionLayerUnboxModule);
    int count = 0;
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(SectionLayer_TerrainEdges), "DrawCorners", null,
      patchType, transpiler: nameof(TranspileHasFlag));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(SectionLayer_TerrainEdges), "DrawLoop", null,
      patchType, transpiler: nameof(TranspileHasFlag));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(SectionLayer_TerrainEdges), "ShouldDrawLoop", null,
      patchType, transpiler: nameof(TranspileHasFlag));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, typeof(SectionLayer_SubstructureProps), "DrawCorners", null,
      patchType, transpiler: nameof(TranspileHasFlag));
    count += HarmonyPatchHelper.PatchRequired(
      harmony,
      typeof(SectionLayer_SubstructureProps),
      nameof(SectionLayer_SubstructureProps.Regenerate),
      null,
      patchType,
      transpiler: nameof(TranspileHasFlag));

    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  private static IEnumerable<CodeInstruction> TranspileHasFlag(
    IEnumerable<CodeInstruction> instructions) {
    var list = new List<CodeInstruction>(instructions);
    MethodInfo enumHasFlag = HarmonyPatchHelper.RequireMethod(
      typeof(Enum), nameof(Enum.HasFlag), new[] { typeof(Enum) });
    MethodInfo fastHasFlag = HarmonyPatchHelper.RequireMethod(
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
          IsInt32CompatibleEnum(list[i].operand) &&
          IsLdcI4(list[i + 1].opcode) &&
          list[i + 2].opcode == OpCodes.Box &&
          Equals(list[i].operand, list[i + 2].operand) &&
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

  private static bool IsInt32CompatibleEnum(object? operand) {
    if (operand is not Type t || !t.IsEnum) {
      return false;
    }
    Type underlying = Enum.GetUnderlyingType(t);
    return underlying != typeof(long) && underlying != typeof(ulong);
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
