using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using PerformanceEnhancer.Core.Caches;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Core.Settings;
using PerformanceEnhancer.Settings;
using Verse;

namespace PerformanceEnhancer.Modules.Gc;

/// <summary>
/// OPT-GC-01: Provides allocation-free generic collection helpers (in
/// <c>Core.Collections.ZeroAllocHelpers</c>) preserving exact RNG call order.
/// </summary>
public sealed class ZeroAllocCollectionHelpersModule : IPatchModule {
  public const string ModuleId = "OPT-GC-01";

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableZeroAllocCollectionHelpers);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableZeroAllocCollectionHelpers;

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
        "Core helpers active; awaiting caller transpiler sites."),
      0);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
  }
}

/// <summary>
/// OPT-GC-02: Stack-only struct enumerator adapter over
/// <see cref="GenRadial.RadialPattern"/> eliminating iterator state-machine
/// allocations on hot radial loops.
/// </summary>
public sealed class ZeroAllocRadialModule : IPatchModule {
  public const string ModuleId = "OPT-GC-02";

  /// <summary>
  /// Value-type enumerator over cells inside a radial distance around
  /// <paramref name="center"/>.
  /// </summary>
  public struct RadialCellsEnumerator {
    private readonly IntVec3 _center;
    private readonly int _end;
    private int _idx;

    /// <summary>Initializes a zero-alloc radial cell enumerator.</summary>
    public RadialCellsEnumerator(IntVec3 center, float radius) {
      _center = center;
      _end = GenRadial.NumCellsInRadius(radius);
      _idx = -1;
    }

    /// <summary>Current cell coordinate.</summary>
    public readonly IntVec3 Current => _center + GenRadial.RadialPattern[_idx];

    /// <summary>Advances to the next radial cell.</summary>
    public bool MoveNext() {
      int next = _idx + 1;
      if (next >= _end) {
        return false;
      }
      _idx = next;
      return true;
    }

    /// <summary>Returns this enumerator for <c>foreach</c>.</summary>
    public readonly RadialCellsEnumerator GetEnumerator() => this;
  }

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableZeroAllocRadial);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableZeroAllocRadial;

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
        "Struct enumerator ready for hot-loop callers."),
      0);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
  }
}

/// <summary>
/// OPT-GC-03: Guards <see cref="ColoredText.Resolve(TaggedString)"/> with a
/// bounded thread-safe LRU cache (protecting its static StringBuilders) and
/// caches <see cref="GenTypes"/> mixed-assembly generic type lookups
/// permanently per session to avoid repeated Regex scans.
/// </summary>
public sealed class TextAndGrammarCacheModule : IPatchModule {
  public const string ModuleId = "OPT-GC-03";

  private static readonly BoundedLruCache<string, string> ResolveCache =
    new(SettingsDefaults.ColoredTextCacheCapacity, StringComparer.Ordinal);
  private static readonly Lock ResolveGate = new();
  private static readonly ConcurrentDictionary<string, Type?>
    GenericTypeCache = new(StringComparer.Ordinal);

  private static bool _active;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableTextAndGrammarCache);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableTextAndGrammarCache;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    int count = 0;

    MethodInfo resolve = AccessTools.Method(
      typeof(ColoredText),
      nameof(ColoredText.Resolve),
      new[] { typeof(TaggedString) })
      ?? throw new MissingMethodException(
        nameof(ColoredText), nameof(ColoredText.Resolve));

    harmony.Patch(
      resolve,
      prefix: new HarmonyMethod(
        typeof(TextAndGrammarCacheModule), nameof(PrefixResolve)),
      postfix: new HarmonyMethod(
        typeof(TextAndGrammarCacheModule), nameof(PostfixResolve)),
      finalizer: new HarmonyMethod(
        typeof(TextAndGrammarCacheModule), nameof(FinalizerResolve)));
    count++;

    MethodInfo clearCache = AccessTools.Method(
      typeof(ColoredText), nameof(ColoredText.ClearCache), Type.EmptyTypes)
      ?? throw new MissingMethodException(
        nameof(ColoredText), nameof(ColoredText.ClearCache));
    harmony.Patch(
      clearCache,
      postfix: new HarmonyMethod(
        typeof(TextAndGrammarCacheModule), nameof(OnClearCache)));
    count++;

    MethodInfo? mixedGeneric = AccessTools.Method(
      typeof(GenTypes),
      "TryGetMixedAssemblyGenericType",
      new[] { typeof(string), typeof(Type).MakeByRefType() });
    if (mixedGeneric != null) {
      harmony.Patch(
        mixedGeneric,
        prefix: new HarmonyMethod(
          typeof(TextAndGrammarCacheModule), nameof(PrefixMixedGeneric)),
        postfix: new HarmonyMethod(
          typeof(TextAndGrammarCacheModule), nameof(PostfixMixedGeneric)));
      count++;
    }

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    ResolveCache.Clear();
  }

  private static void OnClearCache() {
    ResolveCache.Clear();
  }

  private static bool PrefixResolve(
    TaggedString taggedStr,
    ref string __result,
    ref bool __state) {
    if (!_active) {
      __state = false;
      return true;
    }
    string? raw = taggedStr.RawText;
    if (string.IsNullOrEmpty(raw)) {
      __result = raw ?? string.Empty;
      __state = false;
      return false;
    }
    if (ResolveCache.TryGet(raw, out string cached)) {
      __result = cached;
      __state = false;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    ResolveGate.Enter();
    __state = true;
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }

  private static void PostfixResolve(
    TaggedString taggedStr,
    string __result,
    bool __state) {
    if (!__state) {
      return;
    }
    string? raw = taggedStr.RawText;
    if (!string.IsNullOrEmpty(raw) && __result != null) {
      ResolveCache.Set(raw, __result);
    }
  }

  private static void FinalizerResolve(bool __state) {
    if (__state) {
      ResolveGate.Exit();
    }
  }

  private static bool PrefixMixedGeneric(
    string name,
    ref Type? type,
    ref bool __result,
    ref bool __state) {
    if (!_active || string.IsNullOrEmpty(name)) {
      __state = false;
      return true;
    }
    if (GenericTypeCache.TryGetValue(name, out Type? cached)) {
      type = cached;
      __result = cached != null;
      __state = false;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    __state = true;
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }

  private static void PostfixMixedGeneric(
    string name,
    Type? type,
    bool __result,
    bool __state) {
    if (!__state || string.IsNullOrEmpty(name)) {
      return;
    }
    GenericTypeCache[name] = __result ? type : null;
  }
}

/// <summary>
/// OPT-GC-04: Computes and atomically persists a deterministic content-hash
/// manifest over active mod XML load metadata. Automatically yields to
/// Missile Girl's Gagarin module when detected.
/// </summary>
public sealed class XmlLoadCacheModule : IPatchModule {
  public const string ModuleId = "OPT-GC-04";
  private const string FormatVersion = "PE-XML-MANIFEST-V1";

  private static string _lastStatus = "Not yet evaluated";

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableXmlLoadCache);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableXmlLoadCache;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => compat.ResolveGagarin();

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _ = harmony;
    string manifestPath = Path.Combine(
      GenFilePaths.ConfigFolderPath,
      "PerformanceEnhancer_XmlManifest.sha256");

    try {
      string digest = ComputeActiveModManifestDigest();
      string? existing = File.Exists(manifestPath)
        ? File.ReadAllText(manifestPath, Encoding.UTF8).Trim()
        : null;

      if (string.Equals(existing, digest, StringComparison.Ordinal)) {
        _lastStatus = $"Manifest match ({digest[..8]}).";
      } else {
        XmlCacheManifest.WriteAtomic(
          manifestPath, Encoding.UTF8.GetBytes(digest));
        _lastStatus = $"Manifest updated ({digest[..8]}).";
      }
    } catch (Exception ex) {
      _lastStatus = $"Manifest skipped: {ex.Message}";
    }

    return PatchApplyResult.Succeeded(
      this,
      new CompatDecision(CompatStatus.Active, _lastStatus),
      0);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
  }

  private static string ComputeActiveModManifestDigest() {
    var entries = new List<string>(256);
    List<ModContentPack> mods = LoadedModManager.RunningModsListForReading;
    for (int i = 0; i < mods.Count; i++) {
      ModContentPack mod = mods[i];
      if (mod == null) {
        continue;
      }
      string scope = $"{i}:{mod.PackageId}";
      entries.Add($"{scope}:{mod.Name}");
      if (!string.IsNullOrEmpty(mod.RootDir)) {
        XmlManifestScanner.AppendDirectoryEntries(
          $"{scope}/Defs", Path.Combine(mod.RootDir, "Defs"), entries);
        XmlManifestScanner.AppendDirectoryEntries(
          $"{scope}/Patches", Path.Combine(mod.RootDir, "Patches"), entries);
      }
    }
    return XmlCacheManifest.ComputeDigest(FormatVersion, entries);
  }
}
