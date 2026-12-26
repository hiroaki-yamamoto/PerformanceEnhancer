using System;
using System.Threading;

namespace PerformanceEnhancer.Core.Caches;

/// <summary>
/// Thread-safe flat grid caching per-cell float values with version stamps
/// and bounded tick TTL. Readers are lock-free via a striped seqlock so no
/// reader can ever observe a torn (value, version, tick) tuple.
/// </summary>
public sealed class StampedFloatGrid {
  private const int StripeCount = 64;
  private const int StripeMask = StripeCount - 1;

  private readonly int[] _valueBits;
  private readonly int[] _cachedVersions;
  private readonly int[] _cachedGlobalVersions;
  private readonly int[] _cachedTicks;
  private readonly int[] _cellVersions;
  private readonly int[] _seqLocks;
  private readonly Lock[] _writeStripes;
  private int _globalVersion = 1;

  /// <summary>
  /// Initializes a new grid sized to <paramref name="cellCount"/> cells.
  /// </summary>
  /// <param name="cellCount">Total number of cells on the map.</param>
  public StampedFloatGrid(int cellCount) {
    if (cellCount < 0) {
      throw new ArgumentOutOfRangeException(nameof(cellCount));
    }
    _valueBits = new int[cellCount];
    _cachedVersions = new int[cellCount];
    _cachedGlobalVersions = new int[cellCount];
    _cachedTicks = new int[cellCount];
    _cellVersions = new int[cellCount];
    _seqLocks = new int[cellCount];
    _writeStripes = new Lock[StripeCount];
    for (int i = 0; i < StripeCount; i++) {
      _writeStripes[i] = new Lock();
    }
  }

  /// <summary>
  /// Gets the total number of cells in this grid.
  /// </summary>
  public int Length => _valueBits.Length;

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
    if ((uint)index >= (uint)_cellVersions.Length) {
      cellVersion = 0;
      globalVersion = 0;
      return false;
    }
    globalVersion = Volatile.Read(ref _globalVersion);
    cellVersion = Volatile.Read(ref _cellVersions[index]);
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
    if ((uint)index >= (uint)_valueBits.Length) {
      value = 0f;
      return false;
    }
    int seq1 = Volatile.Read(ref _seqLocks[index]);
    if (seq1 == 0 || (seq1 & 1) != 0) {
      value = 0f;
      return false;
    }

    int cachedVer = Volatile.Read(ref _cachedVersions[index]);
    int cachedGlobal = Volatile.Read(ref _cachedGlobalVersions[index]);
    int cachedTick = Volatile.Read(ref _cachedTicks[index]);
    int bits = Volatile.Read(ref _valueBits[index]);

    int seq2 = Volatile.Read(ref _seqLocks[index]);
    if (seq1 != seq2) {
      value = 0f;
      return false;
    }

    if (cachedGlobal != Volatile.Read(ref _globalVersion)) {
      value = 0f;
      return false;
    }
    if (cachedVer != Volatile.Read(ref _cellVersions[index])) {
      value = 0f;
      return false;
    }
    if ((uint)(currentTick - cachedTick) > (uint)maxAgeTicks) {
      value = 0f;
      return false;
    }

    value = BitConverter.Int32BitsToSingle(bits);
    return true;
  }

  /// <summary>
  /// Stores a computed value if the cell and global versions still match
  /// those captured before computation began.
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
    if ((uint)index >= (uint)_valueBits.Length) {
      return;
    }
    lock (_writeStripes[index & StripeMask]) {
      if (capturedGlobalVersion != Volatile.Read(ref _globalVersion) ||
          capturedCellVersion != Volatile.Read(ref _cellVersions[index])) {
        return;
      }
      int seq = _seqLocks[index];
      Volatile.Write(ref _seqLocks[index], seq + 1);
      Volatile.Write(
        ref _valueBits[index], BitConverter.SingleToInt32Bits(value));
      Volatile.Write(ref _cachedVersions[index], capturedCellVersion);
      Volatile.Write(ref _cachedGlobalVersions[index], capturedGlobalVersion);
      Volatile.Write(ref _cachedTicks[index], currentTick);
      Volatile.Write(ref _seqLocks[index], seq + 2);
    }
  }

  /// <summary>
  /// Invalidates a single cell by atomically incrementing its version stamp.
  /// </summary>
  /// <param name="index">Linear cell index.</param>
  public void InvalidateCell(int index) {
    if ((uint)index >= (uint)_cellVersions.Length) {
      return;
    }
    Interlocked.Increment(ref _cellVersions[index]);
  }

  /// <summary>
  /// Invalidates every cell in O(1) by advancing the global version stamp.
  /// </summary>
  public void InvalidateAll() {
    Interlocked.Increment(ref _globalVersion);
  }
}
