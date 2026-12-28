namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Provides zero-contention, re-entrant, thread-local BFS scratch buffers
/// so graph traversals never mutate shared node markers (such as
/// <c>Region.closedIndex</c> or <c>Region.reachedIndex</c>) or share global
/// worker queues across threads.
/// </summary>
/// <typeparam name="TNode">Reference node type.</typeparam>
public static class ThreadLocalBfsState<TNode> where TNode : class {
  /// <summary>
  /// Reusable scratch state for a single BFS invocation.
  /// </summary>
  public sealed class Frame {
    /// <summary>Gets the BFS open queue.</summary>
    public readonly Queue<TNode> Open = new(32);

    /// <summary>
    /// Gets the reference-identity visited set for this traversal.
    /// </summary>
    public readonly HashSet<TNode> Visited =
      new(64, ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Gets the neighbor snapshot buffer filled under a leaf read lock so
    /// caller callbacks never execute while holding topology locks.
    /// </summary>
    public readonly List<TNode> Neighbors = new(16);

    /// <summary>
    /// Gets the starting-region list for multi-root reachability checks.
    /// </summary>
    public readonly List<TNode> StartNodes = new(8);

    /// <summary>
    /// Gets the destination-region list for reachability checks.
    /// </summary>
    public readonly List<TNode> DestNodes = new(8);

    /// <summary>Clears all collections without shrinking capacity.</summary>
    public void Clear() {
      Open.Clear();
      Visited.Clear();
      Neighbors.Clear();
      StartNodes.Clear();
      DestNodes.Clear();
    }

    internal bool ExceedsRetentionCap(int maxCap) =>
      Visited.Capacity > maxCap ||
      Open.Capacity > maxCap ||
      Neighbors.Capacity > maxCap;
  }

  private const int MaxRetainedFramesPerThread = 16;
  private const int MaxRetainedCollectionCapacity = 4096;

  [ThreadStatic]
  private static Stack<Frame>? _freeFrames;

  /// <summary>
  /// Rents an empty <see cref="Frame"/> local to the calling thread.
  /// Supports arbitrary nesting without colliding with outer traversals.
  /// </summary>
  /// <returns>A cleared <see cref="Frame"/> owned by this call.</returns>
  public static Frame Rent() {
    Stack<Frame>? stack = _freeFrames;
    if (stack != null && stack.Count > 0) {
      return stack.Pop();
    }
    return new Frame();
  }

  /// <summary>
  /// Clears and returns <paramref name="frame"/> to the calling thread's
  /// local pool so subsequent traversals reuse its backing storage.
  /// Oversized frames are dropped so spikes do not pin excess memory.
  /// </summary>
  /// <param name="frame">
  /// Frame previously obtained from <see cref="Rent"/>.
  /// </param>
  public static void Return(Frame? frame) {
    if (frame == null) {
      return;
    }
    frame.Clear();
    if (frame.ExceedsRetentionCap(MaxRetainedCollectionCapacity)) {
      return;
    }
    Stack<Frame> stack = _freeFrames ??= new Stack<Frame>(4);
    if (stack.Count < MaxRetainedFramesPerThread) {
      stack.Push(frame);
    }
  }

  /// <summary>
  /// Drops retained thread-local frames on the calling thread so finished
  /// worker ticks do not hold stale references to unloaded map nodes.
  /// </summary>
  public static void ClearThreadPool() {
    _freeFrames?.Clear();
  }

  /// <summary>
  /// Runs a breadth-first traversal using a rented thread-local frame,
  /// snapshotting each node's neighbors via <paramref name="copyNeighbors"/>
  /// before invoking <paramref name="entryCondition"/> or
  /// <paramref name="processor"/>.
  /// </summary>
  /// <param name="root">Starting node.</param>
  /// <param name="copyNeighbors">
  /// Callback that appends adjacent candidate nodes into the supplied buffer
  /// (typically under a brief leaf read lock).
  /// </param>
  /// <param name="entryCondition">
  /// Optional edge predicate taking <c>(from, to)</c>.
  /// </param>
  /// <param name="processor">
  /// Optional node visitor returning <c>true</c> to stop traversal early.
  /// </param>
  /// <param name="shouldCountNode">
  /// Optional predicate deciding whether a dequeued node counts toward
  /// <paramref name="maxNodes"/>.
  /// </param>
  /// <param name="maxNodes">Maximum counted nodes to process.</param>
  public static void Traverse(
    TNode root,
    Action<TNode, List<TNode>> copyNeighbors,
    Func<TNode, TNode, bool>? entryCondition,
    Func<TNode, bool>? processor,
    Func<TNode, bool>? shouldCountNode,
    int maxNodes) {
    ArgumentNullException.ThrowIfNull(root);
    ArgumentNullException.ThrowIfNull(copyNeighbors);

    Frame frame = Rent();
    try {
      int processed = 0;
      frame.Open.Enqueue(root);
      frame.Visited.Add(root);

      while (frame.Open.Count > 0) {
        TNode current = frame.Open.Dequeue();
        if (processor != null && processor(current)) {
          return;
        }
        if (shouldCountNode == null || shouldCountNode(current)) {
          processed++;
        }
        if (processed >= maxNodes) {
          return;
        }

        frame.Neighbors.Clear();
        copyNeighbors(current, frame.Neighbors);
        int count = frame.Neighbors.Count;
        if (entryCondition == null) {
          for (int i = 0; i < count; i++) {
            TNode neighbor = frame.Neighbors[i];
            if (neighbor != null && frame.Visited.Add(neighbor)) {
              frame.Open.Enqueue(neighbor);
            }
          }
        } else {
          for (int i = 0; i < count; i++) {
            TNode neighbor = frame.Neighbors[i];
            if (neighbor == null || frame.Visited.Contains(neighbor)) {
              continue;
            }
            if (!entryCondition(current, neighbor)) {
              continue;
            }
            if (frame.Visited.Add(neighbor)) {
              frame.Open.Enqueue(neighbor);
            }
          }
        }
      }
    } finally {
      Return(frame);
    }
  }
}
