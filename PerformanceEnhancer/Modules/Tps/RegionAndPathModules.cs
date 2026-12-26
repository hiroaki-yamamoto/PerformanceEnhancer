using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Compat;
using PerformanceEnhancer.Core.Diagnostics;
using PerformanceEnhancer.Core.Pools;
using PerformanceEnhancer.Settings;
using Verse;
using Verse.AI;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// OPT-TPS-09a: Makes <see cref="RegionListersUpdater.RegisterInRegions"/>
/// thread-safe via <see cref="ThreadStaticLists{T}"/> and skips redundant
/// region membership checks for unchanged single-cell registrations.
/// </summary>
public sealed class RegionUpdateSkipModule : IPatchModule {
  public const string ModuleId = "OPT-TPS-09a";

  private sealed class RegionStamp {
    public Region? LastRegion;
    public Map? LastMap;
  }

  private static readonly ConditionalWeakTable<Thing, RegionStamp> Stamps =
    new();
  private static bool _active;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnableRegionUpdateSkip);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableRegionUpdateSkip;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    MethodInfo register = AccessTools.Method(
      typeof(RegionListersUpdater),
      nameof(RegionListersUpdater.RegisterInRegions),
      new[] { typeof(Thing), typeof(Map) })
      ?? throw new MissingMethodException(
        nameof(RegionListersUpdater),
        nameof(RegionListersUpdater.RegisterInRegions));

    MethodInfo deregister = AccessTools.Method(
      typeof(RegionListersUpdater),
      nameof(RegionListersUpdater.DeregisterInRegions),
      new[] { typeof(Thing), typeof(Map) })
      ?? throw new MissingMethodException(
        nameof(RegionListersUpdater),
        nameof(RegionListersUpdater.DeregisterInRegions));

    harmony.Patch(
      register,
      prefix: new HarmonyMethod(
        typeof(RegionUpdateSkipModule), nameof(PrefixRegisterInRegions)));
    harmony.Patch(
      deregister,
      prefix: new HarmonyMethod(
        typeof(RegionUpdateSkipModule), nameof(PrefixDeregisterInRegions)));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, 2);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    Stamps.Clear();
  }

  private static void PrefixDeregisterInRegions(Thing thing) {
    if (!_active || thing == null) {
      return;
    }
    if (Stamps.TryGetValue(thing, out RegionStamp? stamp)) {
      stamp.LastRegion = null;
      stamp.LastMap = null;
    }
  }

  private static bool PrefixRegisterInRegions(Thing thing, Map map) {
    if (!_active || thing == null || map == null) {
      return true;
    }
    if (!ListerThings.EverListable(thing.def, ListerThingsUse.Region)) {
      ModuleDiagnostics.RecordHit(ModuleId);
      return false;
    }

    // Fast path for single-cell things whose valid region is unchanged.
    IntVec2 size = thing.def.size;
    if (size.x == 1 && size.z == 1 && thing.Position.InBounds(map)) {
      Region? current = map.regionGrid.GetValidRegionAt_NoRebuild(
        thing.Position);
      if (current != null &&
          Stamps.TryGetValue(thing, out RegionStamp? stamp) &&
          ReferenceEquals(stamp.LastMap, map) &&
          ReferenceEquals(stamp.LastRegion, current)) {
        if (current.ListerThings.Contains(thing)) {
          ModuleDiagnostics.RecordHit(ModuleId);
          return false;
        }
      }
    }

    List<Region> scratch = ThreadStaticLists<Region>.Rent();
    try {
      RegionListersUpdater.GetTouchableRegions(
        thing, map, scratch, allowAdjacentEvenIfCantTouch: false);
      for (int i = 0; i < scratch.Count; i++) {
        ListerThings lister = scratch[i].ListerThings;
        if (!lister.Contains(thing)) {
          lister.Add(thing);
        }
      }
      if (size.x == 1 && size.z == 1 && scratch.Count == 1) {
        RegionStamp stamp = Stamps.GetOrCreateValue(thing);
        stamp.LastMap = map;
        stamp.LastRegion = scratch[0];
      }
      ModuleDiagnostics.RecordMiss(ModuleId);
      return false;
    } finally {
      ThreadStaticLists<Region>.Return(scratch);
    }
  }
}

/// <summary>
/// OPT-TPS-09b: Replaces the per-call <c>new PathRequest[1]</c> allocation in
/// synchronous <see cref="PathFinder.FindPathNow"/> with a thread-local
/// pooled array cleared immediately after the call completes.
/// </summary>
public sealed class PathFinderPoolingModule : IPatchModule {
  public const string ModuleId = "OPT-TPS-09b";

  [ThreadStatic]
  private static PathRequest[]? _singleRequestBuffer;

  private static bool _active;

  /// <inheritdoc />
  public string Id => ModuleId;

  /// <inheritdoc />
  public string SettingKey =>
    nameof(OptimizationSettings.EnablePathFinderPooling);

  /// <inheritdoc />
  public bool RequiresRestart => true;

  /// <inheritdoc />
  public bool IsEnabled(OptimizationSettings settings) =>
    settings.EnablePathFinderPooling;

  /// <inheritdoc />
  public CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings) => CompatDecision.Active;

  /// <inheritdoc />
  public PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    MethodInfo? findPathNow = null;
    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(
        typeof(PathFinder))) {
      if (m.Name == nameof(PathFinder.FindPathNow) &&
          m.GetParameters().Length == 6) {
        findPathNow = m;
        break;
      }
    }
    if (findPathNow == null) {
      throw new MissingMethodException(
        nameof(PathFinder), nameof(PathFinder.FindPathNow));
    }

    harmony.Patch(
      findPathNow,
      transpiler: new HarmonyMethod(
        typeof(PathFinderPoolingModule), nameof(TranspileFindPathNow)),
      finalizer: new HarmonyMethod(
        typeof(PathFinderPoolingModule), nameof(ClearPooledRequest)));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, 1);
  }

  /// <inheritdoc />
  public void OnWorldOrMapReset() {
    if (_singleRequestBuffer != null) {
      _singleRequestBuffer[0] = null!;
    }
  }

  private static PathRequest[] RentSingleRequest(int length) {
    if (!_active || length != 1) {
      return new PathRequest[length];
    }
    PathRequest[] buf = _singleRequestBuffer ??= new PathRequest[1];
    buf[0] = null!;
    ModuleDiagnostics.RecordHit(ModuleId);
    return buf;
  }

  private static void ClearPooledRequest() {
    PathRequest[]? buf = _singleRequestBuffer;
    if (buf != null) {
      buf[0] = null!;
    }
  }

  private static IEnumerable<CodeInstruction> TranspileFindPathNow(
    IEnumerable<CodeInstruction> instructions) {
    MethodInfo rentMethod = AccessTools.Method(
      typeof(PathFinderPoolingModule), nameof(RentSingleRequest));
    foreach (CodeInstruction instr in instructions) {
      if (instr.opcode == OpCodes.Newarr &&
          instr.operand is Type t &&
          t == typeof(PathRequest)) {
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
