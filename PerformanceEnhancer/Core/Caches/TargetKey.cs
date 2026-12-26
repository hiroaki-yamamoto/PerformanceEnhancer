using System.Runtime.CompilerServices;

namespace PerformanceEnhancer.Core.Caches;

/// <summary>
/// Compact value-type key that uniquely identifies either a Thing (by its
/// numeric ID) or a map cell (by its linear cell index) with zero boxing.
/// </summary>
public readonly struct TargetKey : IEquatable<TargetKey> {
  private const ulong ThingFlag = 1UL << 32;

  private readonly ulong _packed;

  private TargetKey(ulong packed) {
    _packed = packed;
  }

  /// <summary>
  /// Gets whether this key represents a Thing rather than a cell index.
  /// </summary>
  public bool IsThing => (_packed & ThingFlag) != 0;

  /// <summary>
  /// Gets the raw Thing ID or linear cell index stored in this key.
  /// </summary>
  public int RawId => unchecked((int)(_packed & 0xFFFFFFFFUL));

  /// <summary>
  /// Creates a key for a Thing using its unique numeric identifier.
  /// </summary>
  /// <param name="thingId">The Thing's <c>thingIDNumber</c>.</param>
  /// <returns>A packed <see cref="TargetKey"/> for the Thing.</returns>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static TargetKey ForThing(int thingId) {
    return new TargetKey(ThingFlag | (uint)thingId);
  }

  /// <summary>
  /// Creates a key for a map cell using its linear cell index.
  /// </summary>
  /// <param name="cellIndex">Linear grid index of the cell.</param>
  /// <returns>A packed <see cref="TargetKey"/> for the cell.</returns>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static TargetKey ForCell(int cellIndex) {
    return new TargetKey((uint)cellIndex);
  }

  /// <summary>
  /// Compares this key to another for exact equality.
  /// </summary>
  /// <param name="other">Other key to compare.</param>
  /// <returns><c>true</c> if both kind and ID match.</returns>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool Equals(TargetKey other) => _packed == other._packed;

  /// <inheritdoc />
  public override bool Equals(object? obj) =>
    obj is TargetKey other && Equals(other);

  /// <inheritdoc />
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public override int GetHashCode() {
    unchecked {
      int lo = (int)_packed;
      int hi = (int)(_packed >> 32);
      return (lo * 397) ^ hi;
    }
  }

  /// <summary>Equality operator.</summary>
  public static bool operator ==(TargetKey left, TargetKey right) =>
    left._packed == right._packed;

  /// <summary>Inequality operator.</summary>
  public static bool operator !=(TargetKey left, TargetKey right) =>
    left._packed != right._packed;
}
