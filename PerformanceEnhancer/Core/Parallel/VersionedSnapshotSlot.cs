namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Fully lock-free/wait-free snapshot container with linearizable writer
/// fencing. Readers observe the currently published immutable snapshot via
/// wait-free volatile reads without acquiring any lock; writers atomically
/// bump the packed version/writer state and clear the published reference so
/// in-flight rebuilds on cache misses can never expose stale state.
/// </summary>
/// <typeparam name="T">Immutable snapshot reference type.</typeparam>
public sealed class VersionedSnapshotSlot<T> where T : class {
  private sealed class Envelope(T value, long version) {
    public readonly T Value = value;
    public readonly long Version = version;
  }

  private const int WriterBits = 16;
  private const long WriterMask = (1L << WriterBits) - 1;
  private const long VersionStep = 1L << WriterBits;

  private Envelope? _envelope;
  // Packed atomic state: (version << 16) | activeWriters.
  private long _state;

  /// <summary>
  /// Gets the currently published immutable snapshot, or <c>null</c> when
  /// unpopulated or invalidated. Wait-free.
  /// </summary>
  public T? Current {
    get {
      Envelope? env = Volatile.Read(ref _envelope);
      if (env == null) {
        return null;
      }
      return Volatile.Read(ref _state) == (env.Version << WriterBits)
        ? env.Value
        : null;
    }
  }

  /// <summary>
  /// Gets whether one or more writers are currently mutating the backing
  /// state. Wait-free.
  /// </summary>
  public bool HasActiveWriters =>
    (Volatile.Read(ref _state) & WriterMask) != 0;

  /// <summary>
  /// Marks the start of a backing-state mutation, clearing any published
  /// snapshot and preventing concurrent rebuilds from publishing until the
  /// matching <see cref="EndWrite"/> call completes. Safe for reentrant
  /// writer nesting. Lock-free.
  /// </summary>
  public void BeginWrite() {
    while (true) {
      long cur = Volatile.Read(ref _state);
      long writers = cur & WriterMask;
      long nextWriters = writers < WriterMask ? writers + 1 : WriterMask;
      long next = ((cur >> WriterBits) + 1 << WriterBits) | nextWriters;
      if (Interlocked.CompareExchange(ref _state, next, cur) == cur) {
        break;
      }
    }
    Volatile.Write(ref _envelope, null);
  }

  /// <summary>
  /// Marks the end of a backing-state mutation, bumping the version and
  /// clearing any published snapshot so subsequent readers rebuild from
  /// the updated state. Lock-free.
  /// </summary>
  public void EndWrite() {
    Volatile.Write(ref _envelope, null);
    while (true) {
      long cur = Volatile.Read(ref _state);
      long writers = cur & WriterMask;
      long nextWriters = writers > 0 ? writers - 1 : 0;
      long next = ((cur >> WriterBits) + 1 << WriterBits) | nextWriters;
      if (Interlocked.CompareExchange(ref _state, next, cur) == cur) {
        return;
      }
    }
  }

  /// <summary>
  /// Evicts the published snapshot and bumps the version without blocking
  /// in-flight readers that already captured a previous reference.
  /// Wait-free.
  /// </summary>
  public void Invalidate() {
    Interlocked.Add(ref _state, VersionStep);
    Volatile.Write(ref _envelope, null);
  }

  /// <summary>
  /// Captures the current version before reading backing state to build a
  /// new snapshot. Returns <c>-1</c> if a writer is currently active.
  /// Wait-free.
  /// </summary>
  /// <returns>
  /// Non-negative version token suitable for <see cref="TryPublish"/>, or
  /// <c>-1</c> when publishing must be skipped.
  /// </returns>
  public long CaptureVersion() {
    long state = Volatile.Read(ref _state);
    return (state & WriterMask) == 0 ? (state >> WriterBits) : -1L;
  }

  /// <summary>
  /// Publishes <paramref name="snapshot"/> only if no writer is active and
  /// no mutation or invalidation occurred since
  /// <paramref name="observedVersion"/> was captured. Lock-free.
  /// </summary>
  /// <param name="observedVersion">
  /// Token previously returned by <see cref="CaptureVersion"/>.
  /// </param>
  /// <param name="snapshot">Immutable snapshot to publish.</param>
  /// <returns>
  /// <c>true</c> if <paramref name="snapshot"/> became the published value;
  /// <c>false</c> if it was rejected as stale.
  /// </returns>
  public bool TryPublish(long observedVersion, T snapshot) {
    ArgumentNullException.ThrowIfNull(snapshot);
    if (observedVersion < 0) {
      return false;
    }

    long expectedState = observedVersion << WriterBits;
    if (Volatile.Read(ref _state) != expectedState) {
      return false;
    }

    var next = new Envelope(snapshot, observedVersion);
    while (true) {
      Envelope? cur = Volatile.Read(ref _envelope);
      if (cur != null && cur.Version > observedVersion) {
        return false;
      }
      if (Interlocked.CompareExchange(ref _envelope, next, cur) == cur) {
        break;
      }
    }

    // Re-validate state after the full-fence CAS; if a writer or
    // invalidation won the race, roll back our reference cleanly.
    if (Volatile.Read(ref _state) != expectedState) {
      Interlocked.CompareExchange(ref _envelope, null, next);
      return false;
    }
    return true;
  }
}
