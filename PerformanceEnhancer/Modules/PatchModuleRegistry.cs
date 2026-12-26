using System;
using System.Collections.Generic;
using System.Threading;
using HarmonyLib;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Settings;
using Verse;

namespace PerformanceEnhancer.Modules;

/// <summary>
/// Central registry managing guarded Harmony patch application, per-module
/// status reporting, and world/map cache resets.
/// </summary>
public sealed class PatchModuleRegistry {
  private readonly List<IPatchModule> _modules = new();
  private readonly Dictionary<string, PatchApplyResult> _results =
    new(StringComparer.Ordinal);
  private readonly Lock _gate = new();

  /// <summary>
  /// Registers a module before startup initialization runs.
  /// </summary>
  public void Register(IPatchModule module) {
    if (module == null) {
      throw new ArgumentNullException(nameof(module));
    }
    lock (_gate) {
      _modules.Add(module);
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
      _results.Clear();
      for (int i = 0; i < _modules.Count; i++) {
        IPatchModule module = _modules[i];
        if (!module.IsEnabled(settings)) {
          _results[module.Id] = PatchApplyResult.Skipped(
            module,
            new CompatDecision(CompatStatus.DisabledByUser, "Disabled"));
          continue;
        }

        CompatDecision decision = module.ResolveCompat(compat, settings);
        if (!decision.ShouldApply) {
          _results[module.Id] = PatchApplyResult.Skipped(module, decision);
          continue;
        }

        try {
          PatchApplyResult result = module.Apply(harmony, settings);
          _results[module.Id] = result;
        } catch (Exception ex) {
          string msg = $"{ex.GetType().Name}: {ex.Message}";
          Log.Error(
            $"[PerformanceEnhancer] Module {module.Id} failed to apply " +
            $"and will remain vanilla: {msg}");
          _results[module.Id] = PatchApplyResult.Failed(module, msg);
        }
      }
    }
  }

  /// <summary>
  /// Clears caches across every registered module on map/world reset.
  /// </summary>
  public void ResetAllCaches() {
    IPatchModule[] snapshot;
    lock (_gate) {
      snapshot = _modules.ToArray();
    }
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
  /// Looks up the startup apply result for a module ID.
  /// </summary>
  public bool TryGetResult(string moduleId, out PatchApplyResult? result) {
    lock (_gate) {
      return _results.TryGetValue(moduleId, out result);
    }
  }

  /// <summary>
  /// Returns a snapshot of all recorded apply results.
  /// </summary>
  public PatchApplyResult[] SnapshotResults() {
    lock (_gate) {
      var arr = new PatchApplyResult[_results.Count];
      _results.Values.CopyTo(arr, 0);
      return arr;
    }
  }
}
