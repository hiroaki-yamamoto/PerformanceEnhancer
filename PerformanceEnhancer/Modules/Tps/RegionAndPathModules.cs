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
public sealed class RegionUpdateSkipModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-09a";

  private sealed class RegionEntry(Map map, IntVec3 cell, Region region) {
    public readonly Map Map = map;
    public readonly IntVec3 Cell = cell;
    public readonly Region Region = region;
  }

  private sealed class StampBox {
    public RegionEntry? Current;
  }

  private static readonly ConditionalWeakTable<Thing, StampBox> Stamps =
    new();
  private static volatile bool _active;

  /// <summary>Initializes the OPT-TPS-09a module descriptor.</summary>
  public RegionUpdateSkipModule()
    : base(ModuleId, nameof(OptimizationSettings.EnableRegionUpdateSkip)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnableRegionUpdateSkip;

  /// <inheritdoc />
  public override PatchApplyResult Apply(
    Harmony harmony,
    OptimizationSettings settings) {
    Type target = typeof(RegionListersUpdater);
    Type patch = typeof(RegionUpdateSkipModule);
    Type[] args = { typeof(Thing), typeof(Map) };
    int count = 0;

    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(RegionListersUpdater.RegisterInRegions), args,
      patch, prefix: nameof(PrefixRegisterInRegions));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, target, nameof(RegionListersUpdater.DeregisterInRegions), args,
      patch, prefix: nameof(PrefixDeregisterInRegions));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, count);
  }

  /// <inheritdoc />
  public override void OnWorldOrMapReset() {
    Stamps.Clear();
  }

  private static void PrefixDeregisterInRegions(Thing thing) {
    if (!_active || thing == null) {
      return;
    }
    if (Stamps.TryGetValue(thing, out StampBox? box)) {
      Volatile.Write(ref box.Current, null);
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

    // Fast path for single-cell things still on the exact same cell and
    // valid region. CanRegisterInAdjacentRegions is always true in 1.7, so
    // matching only the center region would skip adjacent-region updates.
    IntVec2 size = thing.def.size;
    IntVec3 pos = thing.Position;
    if (size.x == 1 && size.z == 1 && pos.InBounds(map)) {
      Region? current = map.regionGrid.GetValidRegionAt_NoRebuild(pos);
      if (current != null && Stamps.TryGetValue(thing, out StampBox? box)) {
        RegionEntry? entry = Volatile.Read(ref box.Current);
        if (entry != null &&
            ReferenceEquals(entry.Map, map) &&
            entry.Cell == pos &&
            ReferenceEquals(entry.Region, current) &&
            current.ListerThings.Contains(thing)) {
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
        StampBox box = Stamps.GetOrCreateValue(thing);
        Volatile.Write(
          ref box.Current, new RegionEntry(map, pos, scratch[0]));
      } else if (Stamps.TryGetValue(thing, out StampBox? existingBox)) {
        Volatile.Write(ref existingBox.Current, null);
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
public sealed class PathFinderPoolingModule : PatchModuleBase {
  public const string ModuleId = "OPT-TPS-09b";

  [ThreadStatic]
  private static PathRequest[]? _singleRequestBuffer;

  [ThreadStatic]
  private static int _callDepth;

  private static volatile bool _active;

  /// <summary>Initializes the OPT-TPS-09b module descriptor.</summary>
  public PathFinderPoolingModule()
    : base(ModuleId, nameof(OptimizationSettings.EnablePathFinderPooling)) {
  }

  /// <inheritdoc />
  public override bool IsEnabled(OptimizationSettings settings) =>
    settings.EnablePathFinderPooling;

  /// <inheritdoc />
  public override PatchApplyResult Apply(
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
      prefix: new HarmonyMethod(
        typeof(PathFinderPoolingModule), nameof(PrefixFindPathNow)),
      transpiler: new HarmonyMethod(
        typeof(PathFinderPoolingModule), nameof(TranspileFindPathNow)),
      finalizer: new HarmonyMethod(
        typeof(PathFinderPoolingModule), nameof(ClearPooledRequest)));

    _active = true;
    return PatchApplyResult.Succeeded(this, CompatDecision.Active, 1);
  }

  /// <inheritdoc />
  public override void OnWorldOrMapReset() {
    if (_singleRequestBuffer != null && _callDepth == 0) {
      _singleRequestBuffer[0] = null!;
    }
  }

  private static void PrefixFindPathNow() {
    _callDepth++;
  }

  private static PathRequest[] RentSingleRequest(int length) {
    // Only reuse the thread-local buffer on non-reentrant calls so nested
    // FindPathNow invocations never clobber an outer caller's slot.
    if (!_active || length != 1 || _callDepth != 1) {
      return new PathRequest[length];
    }
    PathRequest[] buf = _singleRequestBuffer ??= new PathRequest[1];
    buf[0] = null!;
    ModuleDiagnostics.RecordHit(ModuleId);
    return buf;
  }

  private static void ClearPooledRequest() {
    if (_callDepth == 1) {
      PathRequest[]? buf = _singleRequestBuffer;
      if (buf != null) {
        buf[0] = null!;
      }
    }
    if (_callDepth > 0) {
      _callDepth--;
    }
  }

  private static IEnumerable<CodeInstruction> TranspileFindPathNow(
    IEnumerable<CodeInstruction> instructions) {
    MethodInfo rentMethod = HarmonyPatchHelper.RequireMethod(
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
