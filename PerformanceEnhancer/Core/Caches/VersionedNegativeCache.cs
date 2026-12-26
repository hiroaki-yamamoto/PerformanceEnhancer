using System.Collections.Concurrent;

namespace PerformanceEnhancer.Core.Caches;

/// <summary>
/// Bounded, sharded negative cache keyed by (itemId, factionId) and validated
/// against a monotonic version stamp plus bounded tick TTL. Tracks per-shard
/// approximate counts atomically to avoid lock-all <c>ConcurrentDictionary
/// .Count</c> calls on hot write paths.
/// </summary>
public sealed class VersionedNegativeCache {
  private readonly record struct Stamp(int Version, int Tick);

  private const int ShardCount = 16;
  private const int ShardMask = ShardCount - 1;

  private readonly ConcurrentDictionary<ulong, Stamp>[] _shards;
  private readonly int[] _shardCounts;
  private readonly int _maxEntriesPerShard;
  private int _version = 1;

  /// <summary>
  /// Initializes a new negative cache with bounded per-shard capacity.
  /// </summary>
  /// <param name="totalCapacity">Max entries across all shards.</param>
  public VersionedNegativeCache(int totalCapacity = 4096) {
    if (totalCapacity < ShardCount) {
      throw new ArgumentOutOfRangeException(nameof(totalCapacity));
    }
    _maxEntriesPerShard = Math.Max(1, totalCapacity / ShardCount);
    _shards = new ConcurrentDictionary<ulong, Stamp>[ShardCount];
    _shardCounts = new int[ShardCount];
    for (int i = 0; i < ShardCount; i++) {
      _shards[i] = new ConcurrentDictionary<ulong, Stamp>();
    }
  }

  /// <summary>
  /// Gets the current invalidation version stamp.
  /// </summary>
  public int CurrentVersion => Volatile.Read(ref _version);

  /// <summary>
  /// Checks whether the specified item/faction pair is negatively cached for
  /// the current version within <paramref name="maxAgeTicks"/>.
  /// </summary>
  /// <param name="itemId">Unique item identifier.</param>
  /// <param name="factionId">Faction load ID (or -1 for none).</param>
  /// <param name="currentTick">Current simulation tick.</param>
  /// <param name="maxAgeTicks">Safety TTL in ticks.</param>
  /// <returns><c>true</c> if the pair is known invalid.</returns>
  public bool IsMarkedInvalid(
    int itemId,
    int factionId,
    int currentTick,
    int maxAgeTicks) {
    int shardIndex = itemId & ShardMask;
    ulong key = PackKey(itemId, factionId);
    ConcurrentDictionary<ulong, Stamp> shard = _shards[shardIndex];
    if (!shard.TryGetValue(key, out Stamp stamp)) {
      return false;
    }
    if (stamp.Version != Volatile.Read(ref _version) ||
        (uint)(currentTick - stamp.Tick) > (uint)maxAgeTicks) {
      if (shard.TryRemove(key, out _)) {
        Interlocked.Decrement(ref _shardCounts[shardIndex]);
      }
      return false;
    }
    return true;
  }

  /// <summary>
  /// Marks an item/faction pair as invalid at the supplied version stamp.
  /// </summary>
  /// <param name="itemId">Unique item identifier.</param>
  /// <param name="factionId">Faction load ID (or -1 for none).</param>
  /// <param name="capturedVersion">Version observed before search.</param>
  /// <param name="currentTick">Current simulation tick.</param>
  public void MarkInvalid(
    int itemId,
    int factionId,
    int capturedVersion,
    int currentTick) {
    if (capturedVersion != Volatile.Read(ref _version)) {
      return;
    }
    int shardIndex = itemId & ShardMask;
    ConcurrentDictionary<ulong, Stamp> shard = _shards[shardIndex];
    if (Volatile.Read(ref _shardCounts[shardIndex]) >= _maxEntriesPerShard) {
      shard.Clear();
      Volatile.Write(ref _shardCounts[shardIndex], 0);
    }
    ulong key = PackKey(itemId, factionId);
    var stamp = new Stamp(capturedVersion, currentTick);
    if (shard.TryAdd(key, stamp)) {
      Interlocked.Increment(ref _shardCounts[shardIndex]);
    } else {
      shard[key] = stamp;
    }
  }

  /// <summary>
  /// Invalidates all entries in O(1) by advancing the version counter.
  /// </summary>
  public void InvalidateAll() {
    Interlocked.Increment(ref _version);
  }

  /// <summary>
  /// Clears every shard and advances the version counter.
  /// </summary>
  public void Clear() {
    Interlocked.Increment(ref _version);
    for (int i = 0; i < ShardCount; i++) {
      _shards[i].Clear();
      Volatile.Write(ref _shardCounts[i], 0);
    }
  }

  private static ulong PackKey(int itemId, int factionId) {
    return ((ulong)(uint)factionId << 32) | (uint)itemId;
  }
}
