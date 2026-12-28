using System.Collections.Concurrent;
using PerformanceEnhancer.Core.Parallel;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class JobTickGateTests {
  [Fact]
  public void TickOwnershipIsReentrantAndExcludesOtherThreads() {
    var gate = new JobTickGate();
    const int threadA = 1;
    const int threadB = 2;

    Assert.True(gate.TryEnterTick(threadA));
    Assert.True(gate.TryEnterTick(threadA));
    Assert.False(gate.TryEnterTick(threadB));

    gate.ExitTick(threadA);
    Assert.False(gate.TryEnterTick(threadB));

    gate.ExitTick(threadA);
    Assert.True(gate.TryEnterTick(threadB));
    gate.ExitTick(threadB);
  }

  [Fact]
  public void MutationBlocksOtherThreadTickButAllowsSameThreadReentry() {
    var gate = new JobTickGate();
    const int threadA = 1;
    const int threadB = 2;

    gate.EnterMutation(threadA);
    Assert.False(gate.TryEnterTick(threadB));
    Assert.True(gate.TryEnterTick(threadA));
    gate.ExitTick(threadA);

    gate.EnterMutation(threadA);
    gate.ExitMutation();
    Assert.False(gate.TryEnterTick(threadB));

    gate.ExitMutation();
    Assert.True(gate.TryEnterTick(threadB));
    gate.ExitTick(threadB);
  }

  [Fact]
  public void CrossPawnOperationDefersUntilTickExitsInFifoOrder() {
    var gate = new JobTickGate();
    const int owner = 1;
    const int other = 2;
    var executed = new List<int>();
    var fallback = new ConcurrentQueue<Action>();

    Assert.True(gate.TryEnterTick(owner));

    // Same-thread call runs inline (not deferred).
    Assert.False(gate.TryDeferIfTickingOnOtherThread(
      owner, () => executed.Add(0), fallback.Enqueue));

    // Cross-thread calls defer until ExitTick drains them.
    Assert.True(gate.TryDeferIfTickingOnOtherThread(
      other, () => executed.Add(1), fallback.Enqueue));
    Assert.True(gate.TryDeferIfTickingOnOtherThread(
      other, () => executed.Add(2), fallback.Enqueue));

    Assert.Empty(executed);

    gate.ExitTick(owner, fallback.Enqueue);
    Assert.Equal(new[] { 1, 2 }, executed);
    Assert.Empty(fallback);
  }

  [Fact]
  public async Task StressTestNeverLosesDeferredOperationsOrOverlapsTicks() {
    const int iterations = 2500;
    const int callerCount = 4;
    var gate = new JobTickGate();
    var fallback = new ConcurrentQueue<Action>();
    int activeTickOverlap = 0;
    int inTick = 0;
    int expectedOps = 0;
    int executedOps = 0;
    int done = 0;
    int ownerError = 0;

    Task owner = Task.Run(() => {
      int tid = Environment.CurrentManagedThreadId;
      for (int i = 0; i < iterations; i++) {
        if (!gate.TryEnterTick(tid)) {
          continue;
        }
        try {
          if (Interlocked.Increment(ref inTick) != 1) {
            Interlocked.Exchange(ref activeTickOverlap, 1);
          }
          Thread.SpinWait(8);
          Interlocked.Decrement(ref inTick);
        } finally {
          gate.ExitTick(
            tid,
            fallback.Enqueue,
            _ => Interlocked.Exchange(ref ownerError, 1));
        }
      }
      Volatile.Write(ref done, 1);
    });

    Task[] callers = new Task[callerCount];
    for (int c = 0; c < callerCount; c++) {
      callers[c] = Task.Run(() => {
        int tid = Environment.CurrentManagedThreadId;
        while (Volatile.Read(ref done) == 0) {
          Interlocked.Increment(ref expectedOps);
          bool deferred = gate.TryDeferIfTickingOnOtherThread(
            tid,
            () => Interlocked.Increment(ref executedOps),
            fallback.Enqueue);
          if (!deferred) {
            Interlocked.Increment(ref executedOps);
          }
        }
      });
    }

    await Task.WhenAll(callers.Prepend(owner));

    // Drain any fallback items scheduled on the barrier handoff.
    while (fallback.TryDequeue(out Action? op)) {
      op();
    }
    gate.DrainPending();

    Assert.Equal(0, ownerError);
    Assert.Equal(0, activeTickOverlap);
    Assert.Equal(expectedOps, executedOps);
  }

  [Fact]
  public void DrainPendingContinuesAfterExceptionWhenOnErrorProvided() {
    var gate = new JobTickGate();
    const int owner = 1;
    const int other = 2;
    var errors = new List<Exception>();
    var ranAfter = false;

    Assert.True(gate.TryEnterTick(owner));
    Assert.True(gate.TryDeferIfTickingOnOtherThread(
      other, () => throw new InvalidOperationException("boom")));
    Assert.True(gate.TryDeferIfTickingOnOtherThread(
      other, () => ranAfter = true));

    gate.ExitTick(owner, onError: errors.Add);

    Assert.Single(errors);
    Assert.True(ranAfter);
    // Gate must remain usable after a failing deferred callback.
    Assert.True(gate.TryEnterTick(other));
    gate.ExitTick(other);
  }

  [Fact]
  public void ExitTickIgnoresNonOwnerThread() {
    var gate = new JobTickGate();
    const int owner = 1;
    const int intruder = 2;

    Assert.True(gate.TryEnterTick(owner));
    gate.ExitTick(intruder);
    Assert.False(gate.TryEnterTick(intruder));

    gate.ExitTick(owner);
    Assert.True(gate.TryEnterTick(intruder));
    gate.ExitTick(intruder);
  }
}
