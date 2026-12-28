namespace PerformanceEnhancer.Core.Caches;

/// <summary>
/// Thread-safe slot holding an immutable snapshot paired with a version stamp.
/// Readers execute a lock-free <see cref="Volatile.Read{T}"/>; writers
/// atomically swap in a newly constructed snapshot.
/// </summary>
/// <typeparam name="TSnapshot">Immutable snapshot reference type.</typeparam>
public sealed class SnapshotSlot<TSnapshot> where TSnapshot : class {
  private sealed class Envelope(TSnapshot value, long version) {
    public readonly TSnapshot Value = value;
    public readonly long Version = version;
  }

  private Envelope? _current;

  /// <summary>
  /// Attempts to retrieve the current snapshot when it matches
  /// <paramref name="expectedVersion"/>.
  /// </summary>
  /// <param name="expectedVersion">Current source generation stamp.</param>
  /// <param name="snapshot">Receives the snapshot on hit.</param>
  /// <returns><c>true</c> if a snapshot exists for the version.</returns>
  public bool TryGet(long expectedVersion, out TSnapshot? snapshot) {
    Envelope? env = Volatile.Read(ref _current);
    if (env != null && env.Version == expectedVersion) {
      snapshot = env.Value;
      return true;
    }
    snapshot = null;
    return false;
  }

  /// <summary>
  /// Publishes a new immutable snapshot for the specified version stamp.
  /// Older versions never overwrite a newer published snapshot.
  /// </summary>
  /// <param name="version">Version stamp associated with snapshot.</param>
  /// <param name="snapshot">Immutable snapshot instance.</param>
  public void Set(long version, TSnapshot snapshot) {
    ArgumentNullException.ThrowIfNull(snapshot);
    Envelope? cur = Volatile.Read(ref _current);
    if (cur != null && cur.Version > version) {
      return;
    }
    var next = new Envelope(snapshot, version);
    while (true) {
      if (Interlocked.CompareExchange(ref _current, next, cur) == cur) {
        return;
      }
      cur = Volatile.Read(ref _current);
      if (cur != null && cur.Version > version) {
        return;
      }
    }
  }

  /// <summary>
  /// Clears the stored snapshot immediately to release object references.
  /// </summary>
  public void Clear() {
    Volatile.Write(ref _current, null);
  }
}
