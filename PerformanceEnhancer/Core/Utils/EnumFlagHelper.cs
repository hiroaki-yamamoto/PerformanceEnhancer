using System.Runtime.CompilerServices;

namespace PerformanceEnhancer.Core.Utils;

/// <summary>
/// Allocation-free bitwise flag helpers replacing boxed
/// <see cref="System.Enum.HasFlag(System.Enum)"/> checks on hot paths.
/// </summary>
public static class EnumFlagHelper {
  /// <summary>
  /// Returns true when every bit set in <paramref name="flag"/> is also set
  /// in <paramref name="value"/>, matching <c>Enum.HasFlag</c> semantics
  /// for both single-bit and composite flags without boxing.
  /// </summary>
  /// <param name="value">Combined bitmask value.</param>
  /// <param name="flag">Flag bits to test.</param>
  /// <returns><c>true</c> if all bits of flag are present.</returns>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static bool HasFlag(int value, int flag) {
    return (value & flag) == flag;
  }
}
