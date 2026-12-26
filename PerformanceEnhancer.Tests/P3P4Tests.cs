using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using PerformanceEnhancer.Core.Caches;
using PerformanceEnhancer.Core.Parallel;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class P3P4Tests {
  [Fact]
  public void DeferredCommitQueueDrainsAllConcurrentActions() {
    var queue = new DeferredCommitQueue();
    int total = 0;

    Parallel.For(0, 8, worker => {
      for (int i = 0; i < 100; i++) {
        queue.Enqueue(() => total++);
      }
    });

    int drained = queue.DrainAll();
    Assert.Equal(800, drained);
    Assert.Equal(800, total);
    Assert.Equal(0, queue.Count);
  }

  [Fact]
  public void DeferredCommitQueueCapturesErrorsWhenHandlerProvided() {
    var queue = new DeferredCommitQueue();
    int errors = 0;
    queue.Enqueue(() => throw new InvalidOperationException("boom"));
    queue.Enqueue(() => { });

    int drained = queue.DrainAll(_ => errors++);
    Assert.Equal(2, drained);
    Assert.Equal(1, errors);
  }

  [Fact]
  public void WorkerSeedProviderIsDeterministicAndWellSeparated() {
    int s1 = WorkerSeedProvider.DeriveSeed(100, 1);
    int s2 = WorkerSeedProvider.DeriveSeed(100, 1);
    int s3 = WorkerSeedProvider.DeriveSeed(100, 2);
    int s4 = WorkerSeedProvider.DeriveSeed(101, 1);

    Assert.Equal(s1, s2);
    Assert.NotEqual(s1, s3);
    Assert.NotEqual(s1, s4);
  }

  [Fact]
  public void XmlManifestScannerDetectsFileChangesDeterministically() {
    string tempDir = Path.Combine(
      Path.GetTempPath(), $"pe_scan_{Guid.NewGuid():N}");
    try {
      Directory.CreateDirectory(tempDir);
      string fileA = Path.Combine(tempDir, "a.xml");
      string fileB = Path.Combine(tempDir, "b.xml");
      File.WriteAllText(fileA, "<Defs />");
      File.WriteAllText(fileB, "<Defs />");

      var entries1 = new List<string>();
      XmlManifestScanner.AppendDirectoryEntries("mod0", tempDir, entries1);
      Assert.Equal(2, entries1.Count);
      string d1 = XmlCacheManifest.ComputeDigest("v1", entries1);

      File.WriteAllText(fileB, "<Defs><Item /></Defs>");
      var entries2 = new List<string>();
      XmlManifestScanner.AppendDirectoryEntries("mod0", tempDir, entries2);
      string d2 = XmlCacheManifest.ComputeDigest("v1", entries2);

      Assert.NotEqual(d1, d2);
    } finally {
      if (Directory.Exists(tempDir)) {
        Directory.Delete(tempDir, recursive: true);
      }
    }
  }
}
