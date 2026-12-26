using System;
using System.Collections.Concurrent;

namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Thread-safe FIFO queue allowing parallel worker threads to defer unsafe
/// main-thread operations (sound playback, UI messages, letter firing, or
/// global collection mutations) until after a fork-join tick barrier.
/// </summary>
public sealed class DeferredCommitQueue {
  private readonly ConcurrentQueue<Action> _queue = new();

  /// <summary>Gets the approximate number of queued actions.</summary>
  public int Count => _queue.Count;

  /// <summary>
  /// Enqueues an action to run sequentially on the main thread after the
  /// active parallel phase completes.
  /// </summary>
  /// <param name="action">Deferred callback to execute.</param>
  public void Enqueue(Action action) {
    if (action == null) {
      throw new ArgumentNullException(nameof(action));
    }
    _queue.Enqueue(action);
  }

  /// <summary>
  /// Drains and executes all queued actions on the calling (main) thread.
  /// </summary>
  /// <param name="onError">Optional error handler per failed item.</param>
  /// <returns>Number of drained actions.</returns>
  public int DrainAll(Action<Exception>? onError = null) {
    int drained = 0;
    while (_queue.TryDequeue(out Action? action)) {
      drained++;
      try {
        action();
      } catch (Exception ex) {
        if (onError != null) {
          onError(ex);
        } else {
          throw;
        }
      }
    }
    return drained;
  }

  /// <summary>Discards all pending actions without invoking them.</summary>
  public void Clear() {
    while (_queue.TryDequeue(out _)) {
    }
  }
}
