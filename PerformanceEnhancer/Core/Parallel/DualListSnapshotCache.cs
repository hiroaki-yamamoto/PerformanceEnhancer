namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Thread-safe snapshot cache for a pair of derived <see cref="List{T}"/>
/// collections that are rebuilt together (such as normal and emergency
/// <c>WorkGiver</c> lists). Readers observe immutable published lists via
/// wait-free volatile reads, writer fencing (<see cref="BeginWrite"/>,
/// <see cref="EndWrite"/>, <see cref="Invalidate"/>) is lock-free so writers
/// never block on reader rebuilds, and rebuilds serialize per instance while
/// rejecting stale state if a writer intervened.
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

  private sealed class Envelope(Snapshot value, long version) {
    public readonly Snapshot Value = value;
    public readonly long Version = version;
  }

  private const int WriterBits = 16;
  private const long WriterMask = (1L << WriterBits) - 1;
  private const long VersionStep = 1L << WriterBits;

  private readonly Lock _rebuildGate = new();
  private Envelope? _envelope;
  // Packed atomic state: (version << 16) | activeWriters.
  private long _state;

  /// <summary>
  /// Gets the currently published immutable snapshot, or <c>null</c> when
  /// unpopulated or invalidated. Wait-free.
  /// </summary>
  public Snapshot? Current {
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
  /// Marks the start of a backing-state mutation, clearing any cached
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
  /// Marks the end of a backing-state mutation and clears any cached
  /// snapshot so subsequent readers rebuild from the updated state.
  /// Lock-free.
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
  /// Evicts the published snapshot without blocking concurrent readers or
  /// rebuilders. Wait-free.
  /// </summary>
  public void Invalidate() {
    Interlocked.Add(ref _state, VersionStep);
    Volatile.Write(ref _envelope, null);
  }

  /// <summary>
  /// Returns the currently published snapshot or builds a fresh one under
  /// the per-instance rebuild gate. If a writer is active or intervenes
  /// during the rebuild, the built snapshot is returned directly to the
  /// caller without publishing or invoking <paramref name="onPublished"/> so
  /// in-flight mutations can never be overwritten with stale state.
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
      Snapshot? fast = Current;
      if (fast != null) {
        return fast;
      }
    }

    _rebuildGate.Enter();
    try {
      Snapshot? existing = Current;
      if (existing != null && (isStale == null || !isStale(state))) {
        return existing;
      }

      long observedState = Volatile.Read(ref _state);
      bool canPublish = (observedState & WriterMask) == 0;
      long observedVersion = observedState >> WriterBits;

      Snapshot built = build(state);
      if (canPublish && Volatile.Read(ref _state) == observedState) {
        onPublished?.Invoke(state, built);
        var next = new Envelope(built, observedVersion);
        Volatile.Write(ref _envelope, next);
        if (Volatile.Read(ref _state) != observedState) {
          Interlocked.CompareExchange(ref _envelope, null, next);
        }
      }
      return built;
    } finally {
      _rebuildGate.Exit();
    }
  }
}
