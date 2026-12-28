namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Coordinates lock-free read snapshots and optimistic out-of-lock
/// recalculation for a single <c>SituationalThoughtHandler</c> instance while
/// guaranteeing deadlock freedom under a strict 3-level lock DAG.
/// </summary>
/// <remarks>
/// <see cref="EnterGate"/> / <see cref="TryEnterGate"/> acquire a pure leaf
/// lock (Level 3): callers must never invoke external callbacks,
/// <c>ThoughtWorker</c> methods, <c>Precept</c> hooks,
/// <c>MemoryThoughtHandler</c> mutators, or Level 1/2 locks while holding
/// the gate. <see cref="MarkDirty"/> is completely wait-free/lock-free and
/// can safely be called while any lock is held.
/// </remarks>
/// <typeparam name="TThought">
/// Cached situational thought element type.
/// </typeparam>
public sealed class SituationalThoughtCoordinator<TThought> {
  /// <summary>
  /// Immutable mood snapshot pair published atomically with the generation
  /// counter it was computed from so readers never observe torn state.
  /// </summary>
  public sealed class MoodSnapshot {
    /// <summary>
    /// Gets the dirty generation when this snapshot was built.
    /// </summary>
    public int Generation { get; }

    /// <summary>Gets all cached situational mood thoughts.</summary>
    public List<TThought> All { get; }

    /// <summary>Gets only the active situational mood thoughts.</summary>
    public List<TThought> Active { get; }

    /// <summary>Initializes an immutable mood snapshot pair.</summary>
    /// <param name="generation">Observed mood dirty generation.</param>
    /// <param name="all">Immutable snapshot of all cached thoughts.</param>
    /// <param name="active">Immutable snapshot of active thoughts.</param>
    public MoodSnapshot(
      int generation,
      List<TThought> all,
      List<TThought> active) {
      ArgumentNullException.ThrowIfNull(all);
      ArgumentNullException.ThrowIfNull(active);
      Generation = generation;
      All = all;
      Active = active;
    }
  }

  private const long ClearPendingBit = 1L;

  private readonly Lock _gate = new();
  private MoodSnapshot? _moodSnapshot;
  // Packed atomic states: (generation << 1) | clearPendingBit so generation
  // bumps and pending-clear flags never tear across concurrent threads.
  private long _moodState;
  private long _socialState;

  /// <summary>Gets the current mood dirty generation.</summary>
  public int MoodDirtyGeneration =>
    (int)(Volatile.Read(ref _moodState) >> 1);

  /// <summary>Gets the current social dirty generation.</summary>
  public int SocialGeneration =>
    (int)(Volatile.Read(ref _socialState) >> 1);

  /// <summary>Gets whether cached mood thoughts need clearing.</summary>
  public bool NeedsMoodFlush =>
    (Volatile.Read(ref _moodState) & ClearPendingBit) != 0;

  /// <summary>Gets whether cached social thoughts need clearing.</summary>
  public bool NeedsSocialFlush =>
    (Volatile.Read(ref _socialState) & ClearPendingBit) != 0;

  /// <summary>
  /// Enters the pure Level 3 leaf gate protecting this handler's backing
  /// collections and thought stage fields.
  /// </summary>
  public void EnterGate() => _gate.Enter();

  /// <summary>
  /// Attempts to enter the pure Level 3 leaf gate without blocking.
  /// </summary>
  /// <returns><c>true</c> if acquired; otherwise <c>false</c>.</returns>
  public bool TryEnterGate() => _gate.TryEnter();

  /// <summary>Exits the pure Level 3 leaf gate.</summary>
  public void ExitGate() => _gate.Exit();

  /// <summary>
  /// Marks both mood and social situational thoughts dirty without acquiring
  /// any lock. Safe to invoke from any context, including while holding
  /// <c>SimulationLock</c>.
  /// </summary>
  public void MarkDirty() {
    // Advance generations and set clear-pending bits atomically first so
    // any concurrent reader or publisher immediately sees invalidation, then
    // drop the snapshot reference to release memory.
    AdvanceAndMarkClearPending(ref _moodState);
    AdvanceAndMarkClearPending(ref _socialState);
    Volatile.Write(ref _moodSnapshot, null);
  }

  /// <summary>
  /// Wait-free read of the current active mood snapshot. Returns <c>true</c>
  /// only when the snapshot matches the latest generation and no clear is
  /// pending.
  /// </summary>
  /// <param name="activeThoughts">Published active mood thoughts.</param>
  /// <returns>
  /// <c>true</c> on a valid cache hit; otherwise <c>false</c>.
  /// </returns>
  public bool TryGetActiveMoodSnapshot(out List<TThought>? activeThoughts) {
    MoodSnapshot? snap = TryGetValidMoodSnapshot();
    if (snap != null) {
      activeThoughts = snap.Active;
      return true;
    }
    activeThoughts = null;
    return false;
  }

  /// <summary>
  /// Wait-free read of the full cached mood thought snapshot. Returns
  /// <c>true</c> only when the snapshot matches the latest generation and no
  /// clear is pending.
  /// </summary>
  /// <param name="allThoughts">Published cached mood thoughts.</param>
  /// <returns>
  /// <c>true</c> on a valid cache hit; otherwise <c>false</c>.
  /// </returns>
  public bool TryGetAllMoodSnapshot(out List<TThought>? allThoughts) {
    MoodSnapshot? snap = TryGetValidMoodSnapshot();
    if (snap != null) {
      allThoughts = snap.All;
      return true;
    }
    allThoughts = null;
    return false;
  }

  /// <summary>
  /// Drops the published mood snapshot without bumping dirty generations
  /// (used when a single thought's active state flips during a targeted
  /// query).
  /// </summary>
  public void InvalidateMoodSnapshot() {
    Volatile.Write(ref _moodSnapshot, null);
  }

  /// <summary>
  /// Atomically consumes the pending mood-clear flag without altering the
  /// generation counter. Callers must hold the leaf gate and clear the
  /// underlying mood cache list when this returns <c>true</c>.
  /// </summary>
  /// <returns><c>true</c> if a pending mood clear was consumed.</returns>
  public bool ConsumeMoodClearPending() =>
    (Interlocked.And(ref _moodState, ~ClearPendingBit) &
      ClearPendingBit) != 0;

  /// <summary>
  /// Atomically consumes the pending social-clear flag without altering the
  /// generation counter. Callers must hold the leaf gate and clear the
  /// underlying social cache dictionary when this returns <c>true</c>.
  /// </summary>
  /// <returns><c>true</c> if a pending social clear was consumed.</returns>
  public bool ConsumeSocialClearPending() =>
    (Interlocked.And(ref _socialState, ~ClearPendingBit) &
      ClearPendingBit) != 0;

  /// <summary>
  /// Checks whether an out-of-lock mood evaluation captured at
  /// <paramref name="observedGeneration"/> is still valid to commit. Must be
  /// called while holding the leaf gate.
  /// </summary>
  /// <param name="observedGeneration">
  /// Mood generation captured before out-of-lock evaluation started.
  /// </param>
  /// <returns><c>true</c> if still current; otherwise <c>false</c>.</returns>
  public bool CanCommitMood(int observedGeneration) =>
    Volatile.Read(ref _moodState) == PackCleanState(observedGeneration);

  /// <summary>
  /// Attempts to publish a newly computed mood snapshot pair. Must be called
  /// while holding the leaf gate. Rejects stale evaluations when
  /// <see cref="MarkDirty"/> ran concurrently.
  /// </summary>
  /// <param name="observedGeneration">
  /// Generation captured before out-of-lock evaluation started.
  /// </param>
  /// <param name="allThoughts">Immutable copy of all cached thoughts.</param>
  /// <param name="activeThoughts">Immutable copy of active thoughts.</param>
  /// <returns>
  /// <c>true</c> if published; <c>false</c> if discarded as stale.
  /// </returns>
  public bool TryPublishMoodSnapshot(
    int observedGeneration,
    List<TThought> allThoughts,
    List<TThought> activeThoughts) {
    if (!CanCommitMood(observedGeneration)) {
      return false;
    }
    var snap = new MoodSnapshot(
      observedGeneration, allThoughts, activeThoughts);
    Volatile.Write(ref _moodSnapshot, snap);
    if (!CanCommitMood(observedGeneration)) {
      Interlocked.CompareExchange(ref _moodSnapshot, null, snap);
      return false;
    }
    return true;
  }

  /// <summary>
  /// Checks whether an out-of-lock social evaluation captured at
  /// <paramref name="observedGeneration"/> is still valid to commit. Must be
  /// called while holding the leaf gate.
  /// </summary>
  /// <param name="observedGeneration">
  /// Social generation captured before out-of-lock evaluation started.
  /// </param>
  /// <returns><c>true</c> if still current; otherwise <c>false</c>.</returns>
  public bool CanCommitSocial(int observedGeneration) =>
    Volatile.Read(ref _socialState) == PackCleanState(observedGeneration);

  private MoodSnapshot? TryGetValidMoodSnapshot() {
    MoodSnapshot? snap = Volatile.Read(ref _moodSnapshot);
    if (snap != null &&
        Volatile.Read(ref _moodState) == PackCleanState(snap.Generation)) {
      return snap;
    }
    return null;
  }

  private static long PackCleanState(int generation) =>
    (long)generation << 1;

  private static void AdvanceAndMarkClearPending(ref long state) {
    while (true) {
      long cur = Volatile.Read(ref state);
      int nextGen = unchecked((int)(cur >> 1) + 1);
      long next = ((long)nextGen << 1) | ClearPendingBit;
      if (Interlocked.CompareExchange(ref state, next, cur) == cur) {
        return;
      }
    }
  }
}
