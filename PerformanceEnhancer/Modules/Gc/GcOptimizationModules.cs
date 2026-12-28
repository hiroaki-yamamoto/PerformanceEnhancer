using System.Collections.Concurrent;
using System.Text;
using HarmonyLib;
using PerformanceEnhancer.Core.Caches;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Core.Lifecycle;
using PerformanceEnhancer.Core.Settings;
using PerformanceEnhancer.Settings;
using Verse;

namespace PerformanceEnhancer.Modules.Gc;

/// <summary>
/// OPT-GC-01: Provides allocation-free generic collection helpers (in
/// <c>Core.Collections.ZeroAllocHelpers</c>) preserving exact RNG call order.
/// </summary>
public sealed class ZeroAllocCollectionHelpersModule : PatchModuleBase {
  public const string ModuleId = "OPT-GC-01";

  /// <summary>Initializes the OPT-GC-01 module descriptor.</summary>
  public ZeroAllocCollectionHelpersModule()
    : base(
      ModuleId,
      nameof(OptimizationSettings.EnableZeroAllocCollectionHelpers)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableZeroAllocCollectionHelpers;

  /// <inheritdoc />
  public override PatchApplyResult Apply(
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
}

/// <summary>
/// OPT-GC-02: Stack-only struct enumerator adapter over
/// <see cref="GenRadial.RadialPattern"/> eliminating iterator state-machine
/// allocations on hot radial loops.
/// </summary>
public sealed class ZeroAllocRadialModule : PatchModuleBase {
  public const string ModuleId = "OPT-GC-02";

  /// <summary>
  /// Value-type enumerator over cells inside a radial distance around a
  /// center coordinate.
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

  /// <summary>Initializes the OPT-GC-02 module descriptor.</summary>
  public ZeroAllocRadialModule()
    : base(ModuleId, nameof(OptimizationSettings.EnableZeroAllocRadial)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableZeroAllocRadial;

  /// <inheritdoc />
  public override PatchApplyResult Apply(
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
}

/// <summary>
/// OPT-GC-03: Guards <see cref="ColoredText.Resolve(TaggedString)"/> with a
/// bounded thread-safe LRU cache (protecting its static StringBuilders) and
/// caches <see cref="GenTypes"/> mixed-assembly generic type lookups
/// permanently per session to avoid repeated Regex scans.
/// </summary>
public sealed class TextAndGrammarCacheModule : PatchModuleBase {
  public const string ModuleId = "OPT-GC-03";

  private readonly record struct ResolveState(bool LockHeld, long Version);

  private static readonly BoundedLruCache<string, string> ResolveCache =
    new(SettingsDefaults.ColoredTextCacheCapacity, StringComparer.Ordinal);
  private static readonly Lock ResolveGate = new();
  private static readonly GenerationCounter ResolveVersion = new();
  private static readonly ConcurrentDictionary<string, Type?> GenericTypeCache
    = new(StringComparer.Ordinal);

  private static volatile bool _active;

  /// <summary>Initializes the OPT-GC-03 module descriptor.</summary>
  public TextAndGrammarCacheModule()
    : base(
      ModuleId,
      nameof(OptimizationSettings.EnableTextAndGrammarCache)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableTextAndGrammarCache;

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    Type patchType = typeof(TextAndGrammarCacheModule);
    int count = 0;

    count += HarmonyPatchHelper.PatchRequired(
      harmony,
      typeof(ColoredText),
      nameof(ColoredText.Resolve),
      new[] { typeof(TaggedString) },
      patchType,
      prefix: nameof(PrefixResolve),
      postfix: nameof(PostfixResolve),
      finalizer: nameof(FinalizerResolve));

    count += HarmonyPatchHelper.PatchRequired(
      harmony,
      typeof(ColoredText),
      nameof(ColoredText.ClearCache),
      Type.EmptyTypes,
      patchType,
      postfix: nameof(OnClearCache));

    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(GenTypes),
      "TryGetMixedAssemblyGenericType",
      new[] { typeof(string), typeof(Type).MakeByRefType() },
      patchType,
      prefix: nameof(PrefixMixedGeneric),
      postfix: nameof(PostfixMixedGeneric));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public override void OnWorldOrMapReset() {
    ResolveVersion.Advance();
    ResolveCache.Clear();
  }

  private static void OnClearCache() {
    ResolveVersion.Advance();
    ResolveCache.Clear();
  }

  private static bool PrefixResolve(
    TaggedString taggedStr,
    ref string __result,
    ref ResolveState __state) {
    if (!_active) {
      __state = default;
      return true;
    }
    string? raw = taggedStr.RawText;
    if (string.IsNullOrEmpty(raw)) {
      __result = raw!;
      __state = default;
      return false;
    }
    if (ResolveCache.TryGet(raw, out string cached)) {
      __result = cached;
      __state = default;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    ResolveGate.Enter();
    if (ResolveCache.TryGet(raw, out string cachedAfterLock)) {
      ResolveGate.Exit();
      __result = cachedAfterLock;
      __state = default;
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }
    __state = new ResolveState(true, ResolveVersion.Current);
    ModuleDiagnostics.RecordMiss(ModuleId);
    return true;
  }

  private static void PostfixResolve(
    TaggedString taggedStr,
    string __result,
    ResolveState __state) {
    if (!__state.LockHeld || ResolveVersion.Current != __state.Version) {
      return;
    }
    string? raw = taggedStr.RawText;
    if (!string.IsNullOrEmpty(raw) && __result != null) {
      ResolveCache.Set(raw, __result);
    }
  }

  private static void FinalizerResolve(ResolveState __state) {
    if (__state.LockHeld) {
      ResolveGate.Exit();
    }
  }

  private static bool PrefixMixedGeneric(
    string typeName,
    ref Type? type,
    ref bool __result,
    ref bool __state) {
    if (!_active || string.IsNullOrEmpty(typeName)) {
      __state = false;
      return true;
    }
    if (GenericTypeCache.TryGetValue(typeName, out Type? cached)) {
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
    string typeName,
    Type? type,
    bool __result,
    bool __state) {
    if (!__state || string.IsNullOrEmpty(typeName)) {
      return;
    }
    if (GenericTypeCache.Count < SettingsDefaults.ColoredTextCacheCapacity) {
      GenericTypeCache.TryAdd(typeName, __result ? type : null);
    }
  }
}

/// <summary>
/// OPT-GC-04: Computes and atomically persists a deterministic content-hash
/// manifest over active mod XML load metadata. Automatically yields to
/// Missile Girl's Gagarin module when detected.
/// </summary>
public sealed class XmlLoadCacheModule : PatchModuleBase {
  public const string ModuleId = "OPT-GC-04";
  private const string FormatVersion = "PE-XML-MANIFEST-V1";

  /// <summary>Initializes the OPT-GC-04 module descriptor.</summary>
  public XmlLoadCacheModule()
    : base(ModuleId, nameof(OptimizationSettings.EnableXmlLoadCache)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableXmlLoadCache;

  /// <inheritdoc />
  public override CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => compat.ResolveGagarin();

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    _ = harmony;
    string manifestPath = Path.Combine(
      GenFilePaths.ConfigFolderPath,
      "PerformanceEnhancer_XmlManifest.sha256");

    string status;
    try {
      string digest = ComputeActiveModManifestDigest();
      string? existing = File.Exists(manifestPath)
        ? File.ReadAllText(manifestPath, Encoding.UTF8).Trim()
        : null;

      if (string.Equals(existing, digest, StringComparison.Ordinal)) {
        status = $"Manifest match ({digest[..8]}).";
      } else {
        XmlCacheManifest.WriteAtomic(
          manifestPath, Encoding.UTF8.GetBytes(digest));
        status = $"Manifest updated ({digest[..8]}).";
      }
    } catch (Exception ex) {
      status = $"Manifest skipped: {ex.Message}";
    }

    return PatchApplyResult.Succeeded(
      this,
      new CompatDecision(CompatStatus.Active, status),
      0);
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
