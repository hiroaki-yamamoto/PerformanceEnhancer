using System.Collections.Frozen;
using HarmonyLib;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Settings;
using Verse;

namespace PerformanceEnhancer.Modules;

/// <summary>
/// Central registry managing guarded Harmony patch application, lock-free
/// per-module status reporting, and world/map cache resets.
/// </summary>
public sealed class PatchModuleRegistry {
  private readonly List<IPatchModule> _modules = new();
  private readonly Lock _gate = new();

  private FrozenDictionary<string, PatchApplyResult> _resultsLookup =
    FrozenDictionary<string, PatchApplyResult>.Empty;
  private PatchApplyResult[] _resultsSnapshot =
    Array.Empty<PatchApplyResult>();
  private IPatchModule[] _modulesSnapshot = Array.Empty<IPatchModule>();

  /// <summary>
  /// Registers a module before startup initialization runs.
  /// </summary>
  public void Register(IPatchModule module) {
    ArgumentNullException.ThrowIfNull(module);
    lock (_gate) {
      _modules.Add(module);
      Volatile.Write(ref _modulesSnapshot, _modules.ToArray());
    }
  }

  /// <summary>
  /// Applies every enabled, compatible module in its own guarded block so a
  /// single failure never prevents remaining modules from activating.
  /// </summary>
  public void ApplyAll(
    Harmony harmony,
    OptimizationSettings settings,
    MissileGirlState compat) {
    lock (_gate) {
      var results = new Dictionary<string, PatchApplyResult>(
        _modules.Count, StringComparer.Ordinal);
      var ordered = new PatchApplyResult[_modules.Count];

      for (int i = 0; i < _modules.Count; i++) {
        IPatchModule module = _modules[i];
        PatchApplyResult result;
        if (!module.IsEnabled(settings)) {
          result = PatchApplyResult.Skipped(
            module,
            new CompatDecision(CompatStatus.DisabledByUser, "Disabled"));
        } else {
          CompatDecision decision = module.ResolveCompat(compat, settings);
          if (!decision.ShouldApply) {
            result = PatchApplyResult.Skipped(module, decision);
          } else {
            try {
              result = module.Apply(harmony, settings);
            } catch (Exception ex) {
              string msg = $"{ex.GetType().Name}: {ex.Message}";
              Log.Error(
                $"[PerformanceEnhancer] Module {module.Id} failed to apply " +
                $"and will remain vanilla: {msg}");
              result = PatchApplyResult.Failed(module, msg);
            }
          }
        }
        results[module.Id] = result;
        ordered[i] = result;
      }

      Volatile.Write(
        ref _resultsLookup,
        results.ToFrozenDictionary(StringComparer.Ordinal));
      Volatile.Write(ref _resultsSnapshot, ordered);
    }
  }

  /// <summary>
  /// Clears caches across every registered module on map/world reset without
  /// locking or heap allocations.
  /// </summary>
  public void ResetAllCaches() {
    IPatchModule[] snapshot = Volatile.Read(ref _modulesSnapshot);
    for (int i = 0; i < snapshot.Length; i++) {
      try {
        snapshot[i].OnWorldOrMapReset();
      } catch (Exception ex) {
        Log.Warning(
          $"[PerformanceEnhancer] Reset failed for {snapshot[i].Id}: " +
          $"{ex.Message}");
      }
    }
  }

  /// <summary>
  /// Looks up the startup apply result for a module ID without locking.
  /// </summary>
  public bool TryGetResult(string moduleId, out PatchApplyResult? result) {
    return Volatile.Read(ref _resultsLookup).TryGetValue(
      moduleId, out result);
  }

  /// <summary>
  /// Returns an immutable snapshot array of all recorded apply results
  /// without allocating or acquiring locks.
  /// </summary>
  public PatchApplyResult[] SnapshotResults() {
    return Volatile.Read(ref _resultsSnapshot);
  }
}
