namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Thread-safe snapshot cache for a pair of derived <see cref="List{T}"/>
/// collections that are rebuilt together (such as normal and emergency
/// <c>WorkGiver</c> lists). Readers observe immutable published lists via a
/// lock-free volatile read, while rebuilds serialize per instance and respect
/// in-flight writer guards so stale results can never be published.
/// </summary>
/// <typeparam name="T">Element type stored in both lists.</typeparam>
public sealed class DualListSnapshotCache<T> {
  /// <summary>
  /// Immutable pair of published lists safe to iterate without holding a
  /// lock.
  /// </summary>
  public sealed class Snapshot {
    /// <summary>Gets the primary list snapshot.</summary>
    public List<T> Primary { get; }

    /// <summary>Gets the secondary list snapshot.</summary>
    public List<T> Secondary { get; }

    /// <summary>Initializes a new immutable list pair snapshot.</summary>
    /// <param name="primary">Primary list snapshot.</param>
    /// <param name="secondary">Secondary list snapshot.</param>
    public Snapshot(List<T> primary, List<T> secondary) {
      ArgumentNullException.ThrowIfNull(primary);
      ArgumentNullException.ThrowIfNull(secondary);
      Primary = primary;
      Secondary = secondary;
    }
  }

  private readonly Lock _gate = new();
  private Snapshot? _snapshot;
  private int _activeWriters;

  /// <summary>
  /// Gets the currently published immutable snapshot, or <c>null</c> when
  /// unpopulated or invalidated. Lock-free single volatile read.
  /// </summary>
  public Snapshot? Current => Volatile.Read(ref _snapshot);

  /// <summary>
  /// Gets whether one or more writers are currently mutating the backing
  /// state.
  /// </summary>
  public bool HasActiveWriters => Volatile.Read(ref _activeWriters) > 0;

  /// <summary>
  /// Marks the start of a backing-state mutation, clearing any cached
  /// snapshot and preventing concurrent rebuilds from publishing until the
  /// matching <see cref="EndWrite"/> call completes. Safe for reentrant
  /// writer nesting.
  /// </summary>
  public void BeginWrite() {
    _gate.Enter();
    try {
      _activeWriters++;
      Volatile.Write(ref _snapshot, null);
    } finally {
      _gate.Exit();
    }
  }

  /// <summary>
  /// Marks the end of a backing-state mutation and clears any cached
  /// snapshot so subsequent readers rebuild from the updated state.
  /// </summary>
  public void EndWrite() {
    _gate.Enter();
    try {
      Volatile.Write(ref _snapshot, null);
      if (_activeWriters > 0) {
        _activeWriters--;
      }
    } finally {
      _gate.Exit();
    }
  }

  /// <summary>
  /// Evicts the published snapshot without blocking concurrent readers that
  /// already hold a previously returned <see cref="Snapshot"/>.
  /// </summary>
  public void Invalidate() {
    _gate.Enter();
    try {
      Volatile.Write(ref _snapshot, null);
    } finally {
      _gate.Exit();
    }
  }

  /// <summary>
  /// Returns the currently published snapshot or builds a fresh one under
  /// the per-instance rebuild gate. If a writer is active, the built
  /// snapshot is returned directly to the caller without publishing or
  /// invoking <paramref name="onPublished"/> so in-flight mutations can
  /// never be overwritten with stale state.
  /// </summary>
  /// <typeparam name="TState">
  /// Caller context type to avoid closures.
  /// </typeparam>
  /// <param name="state">Caller context passed to delegates.</param>
  /// <param name="build">Factory that produces a fresh immutable pair.</param>
  /// <param name="onPublished">
  /// Optional callback invoked while holding the rebuild gate immediately
  /// before the snapshot becomes visible to lock-free readers.
  /// </param>
  /// <param name="isStale">
  /// Optional predicate evaluated under the rebuild gate when a cached
  /// snapshot already exists. Returning <c>true</c> forces a rebuild (for
  /// example, when external code sets a dirty flag directly); returning
  /// <c>false</c> lets concurrent waiters reuse a just-published snapshot.
  /// </param>
  /// <returns>An immutable snapshot safe to read lock-free.</returns>
  public Snapshot GetOrBuild<TState>(
    TState state,
    Func<TState, Snapshot> build,
    Action<TState, Snapshot>? onPublished = null,
    Func<TState, bool>? isStale = null) {
    ArgumentNullException.ThrowIfNull(build);

    if (isStale == null) {
      Snapshot? fast = Volatile.Read(ref _snapshot);
      if (fast != null) {
        return fast;
      }
    }

    _gate.Enter();
    try {
      Snapshot? existing = Volatile.Read(ref _snapshot);
      if (existing != null && (isStale == null || !isStale(state))) {
        return existing;
      }

      Snapshot built = build(state);
      if (_activeWriters == 0) {
        onPublished?.Invoke(state, built);
        Volatile.Write(ref _snapshot, built);
      }
      return built;
    } finally {
      _gate.Exit();
    }
  }
}
