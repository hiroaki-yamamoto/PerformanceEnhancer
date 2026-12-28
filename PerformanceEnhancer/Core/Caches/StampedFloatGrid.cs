namespace PerformanceEnhancer.Core.Caches;

/// <summary>
/// Lock-free flat grid caching per-cell float values with version stamps
/// and bounded tick TTL. Uses an array-of-structures layout so each cell's
/// fields share a single cache line and lock-free per-cell seqlock readers
/// and writers with full memory barriers never observe a torn
/// (value, version, tick) tuple across strong or weak memory models.
/// </summary>
public sealed class StampedFloatGrid {
  private struct CellSlot {
    public int SeqLock;
    public int ValueBits;
    public int CachedVersion;
    public int CachedGlobalVersion;
    public int CachedTick;
    public int CellVersion;
  }

  private readonly CellSlot[] _cells;
  private int _globalVersion = 1;

  /// <summary>
  /// Initializes a new grid sized to <paramref name="cellCount"/> cells.
  /// </summary>
  /// <param name="cellCount">Total number of cells on the map.</param>
  public StampedFloatGrid(int cellCount) {
    ArgumentOutOfRangeException.ThrowIfNegative(cellCount);
    _cells = new CellSlot[cellCount];
  }

  /// <summary>
  /// Gets the total number of cells in this grid.
  /// </summary>
  public int Length => _cells.Length;

  /// <summary>
  /// Captures the current version pair for a cell prior to computing its
  /// value so a concurrent invalidation aborts any stale writeback.
  /// </summary>
  /// <param name="index">Linear cell index.</param>
  /// <param name="cellVersion">Captured per-cell version.</param>
  /// <param name="globalVersion">Captured global version.</param>
  /// <returns><c>true</c> if <paramref name="index"/> is in range.</returns>
  public bool TryCaptureVersion(
    int index,
    out int cellVersion,
    out int globalVersion) {
    if ((uint)index >= (uint)_cells.Length) {
      cellVersion = 0;
      globalVersion = 0;
      return false;
    }
    globalVersion = Volatile.Read(ref _globalVersion);
    cellVersion = Volatile.Read(ref _cells[index].CellVersion);
    return true;
  }

  /// <summary>
  /// Attempts to read a fresh cached float value for
  /// <paramref name="index"/> without taking any lock.
  /// </summary>
  /// <param name="index">Linear cell index.</param>
  /// <param name="currentTick">Current simulation tick.</param>
  /// <param name="maxAgeTicks">Maximum allowed entry age in ticks.</param>
  /// <param name="value">Receives the cached value on hit.</param>
  /// <returns><c>true</c> on a valid, fresh cache hit.</returns>
  public bool TryGet(
    int index,
    int currentTick,
    int maxAgeTicks,
    out float value) {
    if ((uint)index >= (uint)_cells.Length || maxAgeTicks < 0) {
      value = 0f;
      return false;
    }
    ref CellSlot cell = ref _cells[index];
    int seq1 = Volatile.Read(ref cell.SeqLock);
    if (seq1 == 0 || (seq1 & 1) != 0) {
      value = 0f;
      return false;
    }

    int cachedVer = cell.CachedVersion;
    int cachedGlobal = cell.CachedGlobalVersion;
    int cachedTick = cell.CachedTick;
    int bits = cell.ValueBits;

    // Ensure payload reads complete before re-checking the sequence counter
    // on weak memory architectures (e.g., ARM64).
    Interlocked.MemoryBarrier();
    int seq2 = Volatile.Read(ref cell.SeqLock);
    if (seq1 != seq2) {
      value = 0f;
      return false;
    }

    if (cachedGlobal != Volatile.Read(ref _globalVersion) ||
        cachedVer != Volatile.Read(ref cell.CellVersion) ||
        (uint)(currentTick - cachedTick) > (uint)maxAgeTicks) {
      value = 0f;
      return false;
    }

    value = BitConverter.Int32BitsToSingle(bits);
    return true;
  }

  /// <summary>
  /// Stores a computed value lock-free via the per-cell seqlock if the cell
  /// and global versions still match those captured before computation began.
  /// </summary>
  /// <param name="index">Linear cell index.</param>
  /// <param name="value">Computed float value.</param>
  /// <param name="currentTick">Current simulation tick.</param>
  /// <param name="capturedCellVersion">Version captured pre-compute.</param>
  /// <param name="capturedGlobalVersion">Global version pre-compute.</param>
  public void SetIfCurrent(
    int index,
    float value,
    int currentTick,
    int capturedCellVersion,
    int capturedGlobalVersion) {
    if ((uint)index >= (uint)_cells.Length) {
      return;
    }
    ref CellSlot cell = ref _cells[index];
    var spinner = new SpinWait();
    while (true) {
      if (capturedGlobalVersion != Volatile.Read(ref _globalVersion) ||
          capturedCellVersion != Volatile.Read(ref cell.CellVersion)) {
        return;
      }

      int seq = Volatile.Read(ref cell.SeqLock);
      if ((seq & 1) != 0) {
        spinner.SpinOnce(-1);
        continue;
      }

      int oddSeq = unchecked(seq + 1);
      // Full barrier on odd transition acquires exclusive write ownership of
      // this cell and prevents payload stores from reordering before it.
      if (Interlocked.CompareExchange(
          ref cell.SeqLock, oddSeq, seq) != seq) {
        spinner.SpinOnce(-1);
        continue;
      }

      int nextEven = unchecked(oddSeq + 1);
      if (nextEven == 0) {
        // Reserve 0 exclusively for uninitialized slots.
        nextEven = 2;
      }

      if (capturedGlobalVersion == Volatile.Read(ref _globalVersion) &&
          capturedCellVersion == Volatile.Read(ref cell.CellVersion)) {
        cell.ValueBits = BitConverter.SingleToInt32Bits(value);
        cell.CachedVersion = capturedCellVersion;
        cell.CachedGlobalVersion = capturedGlobalVersion;
        cell.CachedTick = currentTick;
      }
      Volatile.Write(ref cell.SeqLock, nextEven);
      return;
    }
  }

  /// <summary>
  /// Invalidates a single cell by atomically incrementing its version stamp.
  /// </summary>
  /// <param name="index">Linear cell index.</param>
  public void InvalidateCell(int index) {
    if ((uint)index >= (uint)_cells.Length) {
      return;
    }
    Interlocked.Increment(ref _cells[index].CellVersion);
  }

  /// <summary>
  /// Invalidates every cell in O(1) by advancing the global version stamp.
  /// </summary>
  public void InvalidateAll() {
    Interlocked.Increment(ref _globalVersion);
  }
}
