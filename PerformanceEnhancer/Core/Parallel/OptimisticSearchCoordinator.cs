namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Tracks lock-free telemetry and orchestrates optimistic search-then-commit
/// execution so concurrent job searches run without holding a global lock
/// while reservations and job starts commit atomically.
/// </summary>
public sealed class OptimisticSearchCoordinator {
  private long _totalSearches;
  private long _totalNoJobExits;
  private long _totalCommits;
  private long _totalConflicts;
  private long _totalSerializedFallbacks;

  /// <summary>Gets total optimistic searches attempted.</summary>
  public long TotalSearches => Interlocked.Read(ref _totalSearches);

  /// <summary>
  /// Gets total optimistic searches that found no candidate and exited
  /// without ever acquiring the commit lock.
  /// </summary>
  public long TotalNoJobExits => Interlocked.Read(ref _totalNoJobExits);

  /// <summary>Gets total optimistic candidates committed cleanly.</summary>
  public long TotalCommits => Interlocked.Read(ref _totalCommits);

  /// <summary>
  /// Gets total optimistic commits rejected due to concurrent reservation or
  /// state conflicts.
  /// </summary>
  public long TotalConflicts => Interlocked.Read(ref _totalConflicts);

  /// <summary>
  /// Gets total fallbacks to a single serialized search-and-commit pass.
  /// </summary>
  public long TotalSerializedFallbacks =>
    Interlocked.Read(ref _totalSerializedFallbacks);

  /// <summary>Records the start of an optimistic search attempt.</summary>
  public void RecordSearch() => Interlocked.Increment(ref _totalSearches);

  /// <summary>Records a lock-free exit when no job was found.</summary>
  public void RecordNoJob() => Interlocked.Increment(ref _totalNoJobExits);

  /// <summary>Records a successful optimistic commit.</summary>
  public void RecordCommit() => Interlocked.Increment(ref _totalCommits);

  /// <summary>Records a conflict discovered during commit.</summary>
  public void RecordConflict() => Interlocked.Increment(ref _totalConflicts);

  /// <summary>Records a fallback to a serialized pass.</summary>
  public void RecordSerializedFallback() =>
    Interlocked.Increment(ref _totalSerializedFallbacks);

  /// <summary>Resets all diagnostic counters to zero.</summary>
  public void ResetStats() {
    Interlocked.Exchange(ref _totalSearches, 0);
    Interlocked.Exchange(ref _totalNoJobExits, 0);
    Interlocked.Exchange(ref _totalCommits, 0);
    Interlocked.Exchange(ref _totalConflicts, 0);
    Interlocked.Exchange(ref _totalSerializedFallbacks, 0);
  }

  /// <summary>
  /// Outcome of an optimistic search-and-commit execution.
  /// </summary>
  public enum Outcome {
    /// <summary>No candidate found; commit lock was never acquired.</summary>
    NoCandidate,
    /// <summary>Candidate committed atomically.</summary>
    Committed,
    /// <summary>
    /// Candidate conflicted during commit and was discarded; serialized
    /// fallback was executed instead.
    /// </summary>
    ConflictedThenFallback
  }

  /// <summary>
  /// Runs <paramref name="search"/> optimistically without holding
  /// <paramref name="commitGate"/>. If a candidate is found, acquires
  /// <paramref name="commitGate"/> solely to run
  /// <paramref name="tryCommit"/>; on conflict, calls
  /// <paramref name="discard"/> and executes
  /// <paramref name="serializedFallback"/> once under
  /// <paramref name="commitGate"/> to prevent livelock.
  /// </summary>
  /// <typeparam name="TCandidate">Search candidate type.</typeparam>
  /// <param name="commitGate">Short commit lock.</param>
  /// <param name="search">Lock-free candidate search function.</param>
  /// <param name="hasCandidate">Checks whether search found work.</param>
  /// <param name="tryCommit">
  /// Validates and commits the candidate under <paramref name="commitGate"/>.
  /// Returns <c>false</c> on conflict (stale target or failed reservation).
  /// </param>
  /// <param name="discard">
  /// Releases any partial state or returns the conflicted candidate to its
  /// pool under <paramref name="commitGate"/>.
  /// </param>
  /// <param name="serializedFallback">
  /// Single serialized fallback invoked under <paramref name="commitGate"/>
  /// after a conflict.
  /// </param>
  /// <returns>Final execution outcome.</returns>
  public Outcome Execute<TCandidate>(
    Lock commitGate,
    Func<TCandidate> search,
    Func<TCandidate, bool> hasCandidate,
    Func<TCandidate, bool> tryCommit,
    Action<TCandidate> discard,
    Action serializedFallback) {
    if (commitGate is null) {
      throw new ArgumentNullException(nameof(commitGate));
    }
    ArgumentNullException.ThrowIfNull(search);
    ArgumentNullException.ThrowIfNull(hasCandidate);
    ArgumentNullException.ThrowIfNull(tryCommit);
    ArgumentNullException.ThrowIfNull(discard);
    ArgumentNullException.ThrowIfNull(serializedFallback);

    RecordSearch();
    TCandidate candidate = search();
    if (!hasCandidate(candidate)) {
      RecordNoJob();
      return Outcome.NoCandidate;
    }

    commitGate.Enter();
    try {
      if (tryCommit(candidate)) {
        RecordCommit();
        return Outcome.Committed;
      }
      discard(candidate);
      RecordConflict();
      RecordSerializedFallback();
      serializedFallback();
      return Outcome.ConflictedThenFallback;
    } finally {
      commitGate.Exit();
    }
  }
}
