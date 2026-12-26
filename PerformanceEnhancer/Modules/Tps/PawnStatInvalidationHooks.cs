using HarmonyLib;
using RimWorld;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Shared pawn state-mutation invalidation hook installed at most once for
/// both <see cref="StatCacheModule"/> and
/// <see cref="ComfortTempCacheModule"/>. Sharing a single postfix chain
/// avoids stacking duplicate Harmony postfixes on hot mutation methods under
/// Waylith's non-inlined dynamic-method runtime.
/// </summary>
internal static class PawnStatInvalidationHooks {
  private static readonly Lock InitGate = new();
  private static int _hooked;
  private static int _version = 1;

  /// <summary>
  /// Gets the current shared pawn state mutation version.
  /// </summary>
  public static int CurrentVersion => Volatile.Read(ref _version);

  /// <summary>
  /// Advances the shared version counter (e.g., on world/map reset).
  /// </summary>
  public static void Invalidate() {
    Interlocked.Increment(ref _version);
  }

  /// <summary>
  /// Ensures the nine pawn state-mutation postfixes are patched exactly once.
  /// Returns the number of newly applied Harmony patches (9 on first call,
  /// 0 on subsequent calls).
  /// </summary>
  /// <param name="harmony">Harmony host instance.</param>
  /// <returns>Number of patches installed by this call.</returns>
  public static int EnsureHooked(Harmony harmony) {
    if (Volatile.Read(ref _hooked) != 0) {
      return 0;
    }

    lock (InitGate) {
      if (_hooked != 0) {
        return 0;
      }

      Type patch = typeof(PawnStatInvalidationHooks);
      int count = 0;

      count += HarmonyPatchHelper.PatchRequired(
        harmony, typeof(Pawn_ApparelTracker),
        nameof(Pawn_ApparelTracker.Notify_ApparelChanged),
        Type.EmptyTypes, patch, postfix: nameof(OnPawnStateChanged));
      count += HarmonyPatchHelper.PatchRequired(
        harmony, typeof(Pawn_EquipmentTracker),
        nameof(Pawn_EquipmentTracker.Notify_EquipmentAdded),
        new[] { typeof(ThingWithComps) }, patch,
        postfix: nameof(OnPawnStateChanged));
      count += HarmonyPatchHelper.PatchRequired(
        harmony, typeof(Pawn_EquipmentTracker),
        nameof(Pawn_EquipmentTracker.Notify_EquipmentRemoved),
        new[] { typeof(ThingWithComps) }, patch,
        postfix: nameof(OnPawnStateChanged));
      count += HarmonyPatchHelper.PatchRequired(
        harmony, typeof(Pawn_HealthTracker),
        nameof(Pawn_HealthTracker.Notify_HediffChanged),
        new[] { typeof(Hediff) }, patch,
        postfix: nameof(OnPawnStateChanged));
      count += HarmonyPatchHelper.PatchRequired(
        harmony, typeof(Pawn_GeneTracker),
        nameof(Pawn_GeneTracker.AddGene),
        new[] { typeof(GeneDef), typeof(bool) }, patch,
        postfix: nameof(OnPawnStateChanged));
      count += HarmonyPatchHelper.PatchRequired(
        harmony, typeof(Pawn_GeneTracker),
        nameof(Pawn_GeneTracker.RemoveGene),
        new[] { typeof(Gene) }, patch,
        postfix: nameof(OnPawnStateChanged));
      count += HarmonyPatchHelper.PatchRequired(
        harmony, typeof(Pawn_GeneTracker),
        nameof(Pawn_GeneTracker.ClearXenogenes),
        Type.EmptyTypes, patch, postfix: nameof(OnPawnStateChanged));
      count += HarmonyPatchHelper.PatchRequired(
        harmony, typeof(TraitSet), nameof(TraitSet.GainTrait),
        new[] { typeof(Trait), typeof(bool) }, patch,
        postfix: nameof(OnPawnStateChanged));
      count += HarmonyPatchHelper.PatchRequired(
        harmony, typeof(TraitSet), nameof(TraitSet.RemoveTrait),
        new[] { typeof(Trait), typeof(bool) }, patch,
        postfix: nameof(OnPawnStateChanged));

      Volatile.Write(ref _hooked, 1);
      return count;
    }
  }

  private static void OnPawnStateChanged() {
    Interlocked.Increment(ref _version);
  }
}
