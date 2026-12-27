using PerformanceEnhancer.Core.Parallel;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class JobSearchParallelTests {
  private sealed class TestNode(string id, bool countTowardLimit = true) {
    public string Id { get; } = id;
    public bool CountTowardLimit { get; } = countTowardLimit;
    public List<TestNode> Neighbors { get; } = new();
  }

  private static TestNode BuildChain(int length, bool countEvenOnly = false) {
    var nodes = new TestNode[length];
    for (int i = 0; i < length; i++) {
      nodes[i] = new TestNode($"N{i}", !countEvenOnly || (i % 2 == 0));
    }
    for (int i = 0; i < length - 1; i++) {
      nodes[i].Neighbors.Add(nodes[i + 1]);
      nodes[i + 1].Neighbors.Add(nodes[i]);
    }
    return nodes[0];
  }

  private static void CopyNeighbors(TestNode node, List<TestNode> buffer) {
    for (int i = 0; i < node.Neighbors.Count; i++) {
      buffer.Add(node.Neighbors[i]);
    }
  }

  [Fact]
  public void Traverse_RespectsMaxNodesAndShouldCountNode() {
    TestNode root = BuildChain(10, countEvenOnly: true);
    var visited = new List<string>();

    ThreadLocalBfsState<TestNode>.Traverse(
      root,
      CopyNeighbors,
      entryCondition: null,
      processor: node => {
        visited.Add(node.Id);
        return false;
      },
      shouldCountNode: node => node.CountTowardLimit,
      maxNodes: 3);

    // Counted nodes: N0 (1), N2 (2), N4 (3); uncounted N1, N3 also visited.
    Assert.Equal(new[] { "N0", "N1", "N2", "N3", "N4" }, visited);
  }

  [Fact]
  public void Traverse_StopsEarlyAndFiltersEdges() {
    TestNode root = BuildChain(6);
    var visited = new List<string>();

    ThreadLocalBfsState<TestNode>.Traverse(
      root,
      CopyNeighbors,
      entryCondition: (_, to) => to.Id != "N4",
      processor: node => {
        visited.Add(node.Id);
        return node.Id == "N3";
      },
      shouldCountNode: null,
      maxNodes: 100);

    Assert.Equal(new[] { "N0", "N1", "N2", "N3" }, visited);
  }

  [Fact]
  public void Traverse_SupportsDeepNestingBeyondVanillaWorkerLimit() {
    TestNode root = BuildChain(4);
    int maxDepthObserved = 0;

    void Recurse(int depth) {
      if (depth > maxDepthObserved) {
        maxDepthObserved = depth;
      }
      int seen = 0;
      ThreadLocalBfsState<TestNode>.Traverse(
        root,
        CopyNeighbors,
        entryCondition: null,
        processor: _ => {
          seen++;
          if (depth < 12 && seen == 1) {
            Recurse(depth + 1);
          }
          return false;
        },
        shouldCountNode: null,
        maxNodes: 10);
      Assert.Equal(4, seen);
    }

    Recurse(1);
    Assert.Equal(12, maxDepthObserved);
  }

  [Fact]
  public void Traverse_RecoversCleanlyAfterException() {
    TestNode root = BuildChain(4);

    Assert.Throws<InvalidOperationException>(() =>
      ThreadLocalBfsState<TestNode>.Traverse(
        root,
        CopyNeighbors,
        entryCondition: null,
        processor: node => {
          if (node.Id == "N2") {
            throw new InvalidOperationException("boom");
          }
          return false;
        },
        shouldCountNode: null,
        maxNodes: 10));

    int count = 0;
    ThreadLocalBfsState<TestNode>.Traverse(
      root,
      CopyNeighbors,
      entryCondition: null,
      processor: _ => {
        count++;
        return false;
      },
      shouldCountNode: null,
      maxNodes: 10);
    Assert.Equal(4, count);
    ThreadLocalBfsState<TestNode>.ClearThreadPool();
  }

  [Fact]
  public void Traverse_ConcurrentThreadsStayIsolated() {
    TestNode root = BuildChain(12);
    const int threads = 8;
    const int iterationsPerThread = 200;
    var barrier = new Barrier(threads);
    var errors =
      new System.Collections.Concurrent.ConcurrentQueue<Exception>();

    Parallel.For(0, threads, _ => {
      try {
        barrier.SignalAndWait();
        for (int i = 0; i < iterationsPerThread; i++) {
          int count = 0;
          ThreadLocalBfsState<TestNode>.Traverse(
            root,
            CopyNeighbors,
            entryCondition: null,
            processor: _ => {
              count++;
              return false;
            },
            shouldCountNode: null,
            maxNodes: 100);
          if (count != 12) {
            throw new InvalidOperationException($"Expected 12, got {count}.");
          }
        }
      } catch (Exception ex) {
        errors.Enqueue(ex);
      } finally {
        ThreadLocalBfsState<TestNode>.ClearThreadPool();
      }
    });

    Assert.Empty(errors);
  }

  [Fact]
  public void OptimisticCoordinator_NoCandidateSkipsCommitLock() {
    var coord = new OptimisticSearchCoordinator();
    var gate = new Lock();
    bool commitCalled = false;
    bool fallbackCalled = false;

    OptimisticSearchCoordinator.Outcome outcome = coord.Execute(
      gate,
      search: () => {
        Assert.False(gate.IsHeldByCurrentThread);
        return (string?)null;
      },
      hasCandidate: c => c != null,
      tryCommit: _ => {
        commitCalled = true;
        return true;
      },
      discard: _ => Assert.Fail("Discard should not be called."),
      serializedFallback: () => fallbackCalled = true);

    Assert.Equal(OptimisticSearchCoordinator.Outcome.NoCandidate, outcome);
    Assert.False(commitCalled);
    Assert.False(fallbackCalled);
    Assert.Equal(1, coord.TotalSearches);
    Assert.Equal(1, coord.TotalNoJobExits);
    Assert.Equal(0, coord.TotalCommits);
    Assert.Equal(0, coord.TotalConflicts);
    Assert.Equal(0, coord.TotalSerializedFallbacks);
  }

  [Fact]
  public void OptimisticCoordinator_CommitsOutsideSearchLock() {
    var coord = new OptimisticSearchCoordinator();
    var gate = new Lock();
    bool searchUnlocked = false;
    bool commitLocked = false;

    OptimisticSearchCoordinator.Outcome outcome = coord.Execute(
      gate,
      search: () => {
        searchUnlocked = !gate.IsHeldByCurrentThread;
        return "job-1";
      },
      hasCandidate: c => c != null,
      tryCommit: _ => {
        commitLocked = gate.IsHeldByCurrentThread;
        return true;
      },
      discard: _ => Assert.Fail("Discard should not be called."),
      serializedFallback: () =>
        Assert.Fail("Fallback should not be called."));

    Assert.Equal(OptimisticSearchCoordinator.Outcome.Committed, outcome);
    Assert.True(searchUnlocked);
    Assert.True(commitLocked);
    Assert.Equal(1, coord.TotalSearches);
    Assert.Equal(1, coord.TotalCommits);
    Assert.Equal(0, coord.TotalConflicts);
  }

  [Fact]
  public void OptimisticCoordinator_DiscardsAndFallsBackOnceOnConflict() {
    var coord = new OptimisticSearchCoordinator();
    var gate = new Lock();
    var events = new List<string>();

    OptimisticSearchCoordinator.Outcome outcome = coord.Execute(
      gate,
      search: () => {
        events.Add("search");
        return "stale-job";
      },
      hasCandidate: c => c != null,
      tryCommit: _ => {
        Assert.True(gate.IsHeldByCurrentThread);
        events.Add("tryCommit");
        return false;
      },
      discard: c => {
        Assert.True(gate.IsHeldByCurrentThread);
        events.Add($"discard:{c}");
      },
      serializedFallback: () => {
        Assert.True(gate.IsHeldByCurrentThread);
        events.Add("fallback");
      });

    Assert.Equal(
      OptimisticSearchCoordinator.Outcome.ConflictedThenFallback, outcome);
    Assert.Equal(
      new[] { "search", "tryCommit", "discard:stale-job", "fallback" },
      events);
    Assert.Equal(1, coord.TotalConflicts);
    Assert.Equal(1, coord.TotalSerializedFallbacks);
  }

  [Fact]
  public void OptimisticCoordinator_ConcurrentClaimsNeverDoubleCommit() {
    const int targetCount = 12;
    const int workerCount = 16;
    var claimed = new int[targetCount];
    var gate = new Lock();
    var coord = new OptimisticSearchCoordinator();
    var barrier = new Barrier(workerCount);
    int totalAssigned = 0;

    int FindFirstFree() {
      for (int i = 0; i < targetCount; i++) {
        if (Volatile.Read(ref claimed[i]) == 0) {
          return i;
        }
      }
      return -1;
    }

    Parallel.For(0, workerCount, _ => {
      barrier.SignalAndWait();
      coord.Execute(
        gate,
        search: FindFirstFree,
        hasCandidate: idx => idx >= 0,
        tryCommit: idx => {
          if (claimed[idx] != 0) {
            return false;
          }
          claimed[idx] = 1;
          totalAssigned++;
          return true;
        },
        discard: _ => { },
        serializedFallback: () => {
          int fallback = FindFirstFree();
          if (fallback >= 0 && claimed[fallback] == 0) {
            claimed[fallback] = 1;
            totalAssigned++;
          }
        });
    });

    Assert.Equal(targetCount, totalAssigned);
    Assert.Equal(targetCount, claimed.Sum());
    Assert.Equal(workerCount, coord.TotalSearches);
    Assert.Equal(
      workerCount,
      coord.TotalNoJobExits + coord.TotalCommits + coord.TotalConflicts);
  }
}
