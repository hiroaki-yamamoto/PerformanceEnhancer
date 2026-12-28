using System.Runtime.CompilerServices;

namespace PerformanceEnhancer.Core.Collections;

/// <summary>
/// Stack-only struct enumerator iterating a precomputed radial offset table
/// around an origin coordinate without allocating iterator state machines.
/// </summary>
public struct RadialOffsetEnumerator {
  private readonly (int X, int Z)[] _pattern;
  private readonly int _originX;
  private readonly int _originZ;
  private readonly int _endIndex;
  private int _index;

  /// <summary>
  /// Initializes an enumerator covering <c>0..cellCount - 1</c> offsets.
  /// </summary>
  public RadialOffsetEnumerator(
    (int X, int Z)[] pattern,
    int originX,
    int originZ,
    int cellCount) {
    _pattern = pattern ?? throw new ArgumentNullException(nameof(pattern));
    _originX = originX;
    _originZ = originZ;
    _endIndex = Math.Clamp(cellCount, 0, pattern.Length);
    _index = -1;
  }

  /// <summary>Gets the current offset-adjusted coordinate.</summary>
  public readonly (int X, int Z) Current {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    get {
      (int dx, int dz) = _pattern[_index];
      return (_originX + dx, _originZ + dz);
    }
  }

  /// <summary>Advances to the next radial offset.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool MoveNext() {
    int next = _index + 1;
    if (next >= _endIndex) {
      return false;
    }
    _index = next;
    return true;
  }

  /// <summary>Returns this struct enumerator for <c>foreach</c>.</summary>
  public readonly RadialOffsetEnumerator GetEnumerator() => this;
}
