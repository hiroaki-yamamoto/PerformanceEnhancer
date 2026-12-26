using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PerformanceEnhancer.Core.Caches;

/// <summary>
/// Bounded, sharded negative cache keyed by (itemId, factionId) and validated
/// against a monotonic version stamp plus bounded tick TTL. Uses per-shard
/// locks with <see cref="CollectionsMarshal"/> single-probe lookups so hot
/// paths incur zero per-entry node allocations and exact shard capacity
/// bounds without count-drift races.
/// </summary>
public sealed class VersionedNegativeCache {
  private struct Stamp {
    public int Version;
    public int Tick;
  }

  private sealed class Shard(int initialCap) {
    public readonly Lock Gate = new();
    public readonly Dictionary<ulong, Stamp> Map = new(initialCap);
  }

  private const int ShardCount = 16;
  private const int ShardMask = ShardCount - 1;

  private readonly Shard[] _shards;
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
    int initialCap = Math.Min(32, _maxEntriesPerShard);
    _shards = new Shard[ShardCount];
    for (int i = 0; i < ShardCount; i++) {
      _shards[i] = new Shard(initialCap);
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
    if (maxAgeTicks < 0) {
      return false;
    }
    Shard shard = _shards[itemId & ShardMask];
    ulong key = PackKey(itemId, factionId);
    int currentVersion = Volatile.Read(ref _version);
    lock (shard.Gate) {
      ref Stamp stamp = ref CollectionsMarshal.GetValueRefOrNullRef(
        shard.Map, key);
      if (Unsafe.IsNullRef(ref stamp)) {
        return false;
      }
      if (stamp.Version != currentVersion ||
          (uint)(currentTick - stamp.Tick) > (uint)maxAgeTicks) {
        shard.Map.Remove(key);
        return false;
      }
      return true;
    }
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
    Shard shard = _shards[itemId & ShardMask];
    ulong key = PackKey(itemId, factionId);
    lock (shard.Gate) {
      if (capturedVersion != Volatile.Read(ref _version)) {
        return;
      }
      if (shard.Map.Count >= _maxEntriesPerShard) {
        ref Stamp existing = ref CollectionsMarshal.GetValueRefOrNullRef(
          shard.Map, key);
        if (!Unsafe.IsNullRef(ref existing)) {
          existing.Version = capturedVersion;
          existing.Tick = currentTick;
          return;
        }
        shard.Map.Clear();
      }
      ref Stamp entry = ref CollectionsMarshal.GetValueRefOrAddDefault(
        shard.Map, key, out _);
      entry.Version = capturedVersion;
      entry.Tick = currentTick;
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
      lock (_shards[i].Gate) {
        _shards[i].Map.Clear();
      }
    }
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static ulong PackKey(int itemId, int factionId) {
    return ((ulong)(uint)factionId << 32) | (uint)itemId;
  }
}
