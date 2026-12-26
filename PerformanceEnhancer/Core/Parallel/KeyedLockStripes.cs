using System.Runtime.CompilerServices;

namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Fixed-size striped lock table providing allocation-free per-instance
/// mutual exclusion without retaining strong references to target objects.
/// </summary>
public sealed class KeyedLockStripes {
  private readonly Lock[] _stripes;
  private readonly int _mask;

  /// <summary>
  /// Initializes a striped lock table rounded up to a power of two.
  /// </summary>
  /// <param name="stripeCount">Requested number of lock stripes.</param>
  public KeyedLockStripes(int stripeCount = 64) {
    int size = 1;
    int target = Math.Max(1, stripeCount);
    while (size < target) {
      size <<= 1;
    }
    _stripes = new Lock[size];
    for (int i = 0; i < size; i++) {
      _stripes[i] = new Lock();
    }
    _mask = size - 1;
  }

  /// <summary>Gets the number of lock stripes.</summary>
  public int Count => _stripes.Length;

  /// <summary>
  /// Returns the lock stripe assigned to <paramref name="instance"/> using
  /// its identity hash code.
  /// </summary>
  /// <param name="instance">Object instance to synchronize on.</param>
  /// <returns>Reentrant <see cref="Lock"/> stripe.</returns>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public Lock GetLock(object instance) {
    int hash = RuntimeHelpers.GetHashCode(instance);
    return _stripes[hash & _mask];
  }
}
