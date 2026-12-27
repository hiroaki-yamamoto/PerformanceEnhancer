using System.Collections.ObjectModel;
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
  /// Resolves a declared method on <paramref name="targetType"/> matching
  /// <paramref name="methodName"/> and exact parameter count
  /// <paramref name="parameterCount"/>, or throws
  /// <see cref="MissingMethodException"/>.
  /// </summary>
  /// <param name="targetType">Declaring type of the target method.</param>
  /// <param name="methodName">Exact method name.</param>
  /// <param name="parameterCount">Expected parameter count.</param>
  /// <returns>Resolved <see cref="MethodInfo"/>.</returns>
  public static MethodInfo RequireMethodByArity(
    Type targetType,
    string methodName,
    int parameterCount) {
    foreach (MethodInfo method in AccessTools.GetDeclaredMethods(targetType)) {
      if (method.Name == methodName &&
          method.GetParameters().Length == parameterCount) {
        return method;
      }
    }
    throw new MissingMethodException(targetType.FullName, methodName);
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
      harmony, method, patchType, prefix, postfix, transpiler, finalizer,
      prefixPriority: null, finalizerPriority: null);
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
  /// <param name="prefixPriority">Optional Harmony prefix priority.</param>
  /// <param name="finalizerPriority">
  /// Optional Harmony finalizer priority.
  /// </param>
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
    string? finalizer = null,
    int? prefixPriority = null,
    int? finalizerPriority = null) {
    MethodInfo? method = ResolveMethod(targetType, methodName, parameters);
    if (method == null) {
      return 0;
    }
    ApplyPatch(
      harmony, method, patchType, prefix, postfix, transpiler, finalizer,
      prefixPriority, finalizerPriority);
    return 1;
  }

  /// <summary>
  /// Applies the specified Harmony patch handlers to every concrete,
  /// non-generic-definition overload of <paramref name="methodName"/>
  /// declared on <paramref name="targetType"/>.
  /// </summary>
  /// <param name="harmony">Harmony host instance.</param>
  /// <param name="targetType">Declaring type of target overloads.</param>
  /// <param name="methodName">Exact method name to match.</param>
  /// <param name="patchType">Type declaring patch handler methods.</param>
  /// <param name="prefix">Optional prefix method name.</param>
  /// <param name="postfix">Optional postfix method name.</param>
  /// <param name="transpiler">Optional transpiler method name.</param>
  /// <param name="finalizer">Optional finalizer method name.</param>
  /// <param name="prefixPriority">Optional Harmony prefix priority.</param>
  /// <param name="finalizerPriority">
  /// Optional Harmony finalizer priority.
  /// </param>
  /// <returns>Number of overloads patched.</returns>
  public static int PatchAllOverloads(
    Harmony harmony,
    Type targetType,
    string methodName,
    Type patchType,
    string? prefix = null,
    string? postfix = null,
    string? transpiler = null,
    string? finalizer = null,
    int? prefixPriority = null,
    int? finalizerPriority = null) {
    HarmonyMethod? prefixHm = CreateMethod(patchType, prefix, prefixPriority);
    HarmonyMethod? postfixHm = CreateMethod(patchType, postfix, null);
    HarmonyMethod? transpilerHm = CreateMethod(patchType, transpiler, null);
    HarmonyMethod? finalizerHm = CreateMethod(
      patchType, finalizer, finalizerPriority);

    int count = 0;
    foreach (MethodInfo method in AccessTools.GetDeclaredMethods(targetType)) {
      if (method.Name != methodName ||
          method.IsAbstract ||
          method.IsGenericMethodDefinition) {
        continue;
      }
      harmony.Patch(
        method,
        prefix: prefixHm,
        postfix: postfixHm,
        transpiler: transpilerHm,
        finalizer: finalizerHm);
      count++;
    }
    return count;
  }

  /// <summary>
  /// Returns <c>true</c> if any Harmony patch owned by another mod is
  /// currently attached to <paramref name="method"/>.
  /// </summary>
  /// <param name="method">Target method to inspect.</param>
  /// <returns>
  /// <c>true</c> when a foreign Harmony owner patches
  /// <paramref name="method"/>; otherwise <c>false</c>.
  /// </returns>
  public static bool HasForeignPatches(MethodBase method) {
    Patches? info = Harmony.GetPatchInfo(method);
    if (info == null) {
      return false;
    }
    string self = Bootstrap.PatchBootstrap.HarmonyId;
    return HasForeignOwner(info.Prefixes, self) ||
      HasForeignOwner(info.Postfixes, self) ||
      HasForeignOwner(info.Transpilers, self) ||
      HasForeignOwner(info.Finalizers, self);
  }

  /// <summary>
  /// Returns <c>true</c> if any prefix, postfix, or finalizer in
  /// <paramref name="info"/> has an owner starting with
  /// <paramref name="ownerPrefix"/>.
  /// </summary>
  /// <param name="info">Patch metadata returned by Harmony.</param>
  /// <param name="ownerPrefix">Ordinal owner ID prefix to match.</param>
  /// <returns><c>true</c> when a matching owner is present.</returns>
  public static bool HasOwnerPrefix(Patches info, string ownerPrefix) {
    return CollectionHasOwnerPrefix(info.Prefixes, ownerPrefix) ||
      CollectionHasOwnerPrefix(info.Postfixes, ownerPrefix) ||
      CollectionHasOwnerPrefix(info.Finalizers, ownerPrefix);
  }

  private static bool CollectionHasOwnerPrefix(
    ReadOnlyCollection<Patch>? patches,
    string ownerPrefix) {
    if (patches == null) {
      return false;
    }
    for (int i = 0; i < patches.Count; i++) {
      if (patches[i].owner.StartsWith(
          ownerPrefix, StringComparison.Ordinal)) {
        return true;
      }
    }
    return false;
  }

  private static bool HasForeignOwner(
    ReadOnlyCollection<Patch>? patches,
    string selfOwner) {
    if (patches == null) {
      return false;
    }
    for (int i = 0; i < patches.Count; i++) {
      if (!string.Equals(
          patches[i].owner, selfOwner, StringComparison.Ordinal)) {
        return true;
      }
    }
    return false;
  }

  private static MethodInfo? ResolveMethod(
    Type targetType,
    string methodName,
    Type[]? parameters) {
    return parameters == null
      ? AccessTools.Method(targetType, methodName)
      : AccessTools.Method(targetType, methodName, parameters);
  }

  private static HarmonyMethod? CreateMethod(
    Type patchType,
    string? methodName,
    int? priority) {
    if (methodName == null) {
      return null;
    }
    var hm = new HarmonyMethod(patchType, methodName);
    if (priority.HasValue) {
      hm.priority = priority.Value;
    }
    return hm;
  }

  private static void ApplyPatch(
    Harmony harmony,
    MethodInfo method,
    Type patchType,
    string? prefix,
    string? postfix,
    string? transpiler,
    string? finalizer,
    int? prefixPriority,
    int? finalizerPriority) {
    harmony.Patch(
      method,
      prefix: CreateMethod(patchType, prefix, prefixPriority),
      postfix: CreateMethod(patchType, postfix, null),
      transpiler: CreateMethod(patchType, transpiler, null),
      finalizer: CreateMethod(patchType, finalizer, finalizerPriority));
  }
}
