namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Lock-free-read snapshot container with linearizable writer fencing.
/// Readers observe the currently published immutable snapshot via a single
/// <see cref="Volatile.Read{T}"/> without acquiring any lock; writers bump
/// the monotonic version and clear the published reference so in-flight
/// rebuilds on cache misses can never publish stale state.
/// </summary>
/// <typeparam name="T">Immutable snapshot reference type.</typeparam>
public sealed class VersionedSnapshotSlot<T> where T : class {
  private readonly Lock _publishGate = new();
  private T? _snapshot;
  private long _version;
  private int _activeWriters;

  /// <summary>
  /// Gets the currently published immutable snapshot, or <c>null</c> when
  /// unpopulated or invalidated. Wait-free single volatile read.
  /// </summary>
  public T? Current => Volatile.Read(ref _snapshot);

  /// <summary>
  /// Gets whether one or more writers are currently mutating the backing
  /// state.
  /// </summary>
  public bool HasActiveWriters => Volatile.Read(ref _activeWriters) > 0;

  /// <summary>
  /// Marks the start of a backing-state mutation, clearing any published
  /// snapshot and preventing concurrent rebuilds from publishing until the
  /// matching <see cref="EndWrite"/> call completes. Safe for reentrant
  /// writer nesting.
  /// </summary>
  public void BeginWrite() {
    _publishGate.Enter();
    try {
      _activeWriters++;
      _version++;
      Volatile.Write(ref _snapshot, null);
    } finally {
      _publishGate.Exit();
    }
  }

  /// <summary>
  /// Marks the end of a backing-state mutation, bumping the version and
  /// clearing any published snapshot so subsequent readers rebuild from
  /// the updated state.
  /// </summary>
  public void EndWrite() {
    _publishGate.Enter();
    try {
      Volatile.Write(ref _snapshot, null);
      _version++;
      if (_activeWriters > 0) {
        _activeWriters--;
      }
    } finally {
      _publishGate.Exit();
    }
  }

  /// <summary>
  /// Evicts the published snapshot and bumps the version without blocking
  /// in-flight readers that already captured a previous reference.
  /// </summary>
  public void Invalidate() {
    _publishGate.Enter();
    try {
      _version++;
      Volatile.Write(ref _snapshot, null);
    } finally {
      _publishGate.Exit();
    }
  }

  /// <summary>
  /// Captures the current version before reading backing state to build a
  /// new snapshot. Returns <c>-1</c> if a writer is currently active.
  /// </summary>
  /// <returns>
  /// Non-negative version token suitable for <see cref="TryPublish"/>, or
  /// <c>-1</c> when publishing must be skipped.
  /// </returns>
  public long CaptureVersion() {
    _publishGate.Enter();
    try {
      return _activeWriters == 0 ? _version : -1L;
    } finally {
      _publishGate.Exit();
    }
  }

  /// <summary>
  /// Publishes <paramref name="snapshot"/> only if no writer is active and
  /// no mutation or invalidation occurred since
  /// <paramref name="observedVersion"/> was captured.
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
    _publishGate.Enter();
    try {
      if (_activeWriters != 0 || _version != observedVersion) {
        return false;
      }
      Volatile.Write(ref _snapshot, snapshot);
      return true;
    } finally {
      _publishGate.Exit();
    }
  }
}
