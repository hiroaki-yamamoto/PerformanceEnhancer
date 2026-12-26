using System.Reflection;
using HarmonyLib;

namespace PerformanceEnhancer.Modules;

/// <summary>
/// Shared startup-only Harmony target resolution and patching helpers used
/// across optimization modules to eliminate duplicated boilerplate while
/// keeping all reflection strictly outside hot paths.
/// </summary>
internal static class HarmonyPatchHelper {
  /// <summary>
  /// Resolves a required method on <paramref name="targetType"/> or throws
  /// <see cref="MissingMethodException"/> so module failure isolation logs a
  /// clear diagnostic and leaves remaining modules active.
  /// </summary>
  /// <param name="targetType">Declaring type of the target method.</param>
  /// <param name="methodName">Exact method name.</param>
  /// <param name="parameters">
  /// Optional parameter signature; <c>null</c> resolves by name only.
  /// </param>
  /// <returns>Resolved <see cref="MethodInfo"/>.</returns>
  public static MethodInfo RequireMethod(
    Type targetType,
    string methodName,
    Type[]? parameters = null) {
    MethodInfo? method = ResolveMethod(targetType, methodName, parameters);
    if (method == null) {
      throw new MissingMethodException(targetType.FullName, methodName);
    }
    return method;
  }

  /// <summary>
  /// Applies a prefix, postfix, transpiler, and/or finalizer patch to a
  /// required method and returns <c>1</c> for patch counting.
  /// </summary>
  /// <param name="harmony">Harmony host instance.</param>
  /// <param name="targetType">Declaring type of the target method.</param>
  /// <param name="methodName">Exact method name.</param>
  /// <param name="parameters">Optional parameter types.</param>
  /// <param name="patchType">Type declaring the patch handler methods.</param>
  /// <param name="prefix">Optional prefix method name.</param>
  /// <param name="postfix">Optional postfix method name.</param>
  /// <param name="transpiler">Optional transpiler method name.</param>
  /// <param name="finalizer">Optional finalizer method name.</param>
  /// <returns><c>1</c> indicating one target method was patched.</returns>
  public static int PatchRequired(
    Harmony harmony,
    Type targetType,
    string methodName,
    Type[]? parameters,
    Type patchType,
    string? prefix = null,
    string? postfix = null,
    string? transpiler = null,
    string? finalizer = null) {
    MethodInfo method = RequireMethod(targetType, methodName, parameters);
    ApplyPatch(
      harmony, method, patchType, prefix, postfix, transpiler, finalizer);
    return 1;
  }

  /// <summary>
  /// Applies a patch when the target method exists and returns <c>1</c>, or
  /// returns <c>0</c> without throwing when absent.
  /// </summary>
  /// <param name="harmony">Harmony host instance.</param>
  /// <param name="targetType">Declaring type of the target method.</param>
  /// <param name="methodName">Exact method name.</param>
  /// <param name="parameters">Optional parameter types.</param>
  /// <param name="patchType">Type declaring the patch handler methods.</param>
  /// <param name="prefix">Optional prefix method name.</param>
  /// <param name="postfix">Optional postfix method name.</param>
  /// <param name="transpiler">Optional transpiler method name.</param>
  /// <param name="finalizer">Optional finalizer method name.</param>
  /// <returns><c>1</c> if patched, otherwise <c>0</c>.</returns>
  public static int PatchOptional(
    Harmony harmony,
    Type targetType,
    string methodName,
    Type[]? parameters,
    Type patchType,
    string? prefix = null,
    string? postfix = null,
    string? transpiler = null,
    string? finalizer = null) {
    MethodInfo? method = ResolveMethod(targetType, methodName, parameters);
    if (method == null) {
      return 0;
    }
    ApplyPatch(
      harmony, method, patchType, prefix, postfix, transpiler, finalizer);
    return 1;
  }

  private static MethodInfo? ResolveMethod(
    Type targetType,
    string methodName,
    Type[]? parameters) {
    return parameters == null
      ? AccessTools.Method(targetType, methodName)
      : AccessTools.Method(targetType, methodName, parameters);
  }

  private static void ApplyPatch(
    Harmony harmony,
    MethodInfo method,
    Type patchType,
    string? prefix,
    string? postfix,
    string? transpiler,
    string? finalizer) {
    harmony.Patch(
      method,
      prefix: prefix != null ? new HarmonyMethod(patchType, prefix) : null,
      postfix: postfix != null
        ? new HarmonyMethod(patchType, postfix)
        : null,
      transpiler: transpiler != null
        ? new HarmonyMethod(patchType, transpiler)
        : null,
      finalizer: finalizer != null
        ? new HarmonyMethod(patchType, finalizer)
        : null);
  }
}
