using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace PerformanceEnhancer.Core.Caches;

/// <summary>
/// Provides deterministic content hashing and atomic file writes for the
/// versioned XML load-time cache (OPT-GC-04).
/// </summary>
public static class XmlCacheManifest {
  private const int StackBufferLimit = 512;

  /// <summary>
  /// Computes a lowercase hex SHA-256 hash over an ordered sequence of
  /// manifest entries (such as mod IDs, versions, relative paths, sizes,
  /// and UTC write ticks).
  /// </summary>
  /// <param name="modVersion">PerformanceEnhancer format version tag.</param>
  /// <param name="entries">Ordered manifest input strings.</param>
  /// <returns>64-character hex SHA-256 digest.</returns>
  public static string ComputeDigest(
    string modVersion,
    IEnumerable<string> entries) {
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    AppendString(hash, modVersion ?? string.Empty);
    if (entries != null) {
      foreach (string entry in entries) {
        AppendString(hash, entry ?? string.Empty);
      }
    }
    Span<byte> digest = stackalloc byte[32];
    hash.GetHashAndReset(digest);
    return Convert.ToHexStringLower(digest);
  }

  /// <summary>
  /// Atomically writes <paramref name="payload"/> to
  /// <paramref name="targetPath"/> by writing a sibling temp file and
  /// replacing the target in place.
  /// </summary>
  /// <param name="targetPath">Destination file path.</param>
  /// <param name="payload">Raw bytes to persist.</param>
  public static void WriteAtomic(string targetPath, byte[] payload) {
    if (string.IsNullOrWhiteSpace(targetPath)) {
      throw new ArgumentException("Path required.", nameof(targetPath));
    }
    ArgumentNullException.ThrowIfNull(payload);
    string? dir = Path.GetDirectoryName(targetPath);
    if (!string.IsNullOrEmpty(dir)) {
      Directory.CreateDirectory(dir);
    }
    string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
    try {
      File.WriteAllBytes(tempPath, payload);
      File.Move(tempPath, targetPath, overwrite: true);
    } finally {
      if (File.Exists(tempPath)) {
        try {
          File.Delete(tempPath);
        } catch {
          // Best-effort cleanup of temp artifact.
        }
      }
    }
  }

  private static void AppendString(IncrementalHash hash, string value) {
    int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
    if (maxBytes < StackBufferLimit) {
      Span<byte> stackBuf = stackalloc byte[StackBufferLimit];
      int written = Encoding.UTF8.GetBytes(value.AsSpan(), stackBuf);
      stackBuf[written] = 0x00;
      hash.AppendData(stackBuf[..(written + 1)]);
      return;
    }

    byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes + 1);
    try {
      int written = Encoding.UTF8.GetBytes(value.AsSpan(), rented);
      rented[written] = 0x00;
      hash.AppendData(rented.AsSpan(0, written + 1));
    } finally {
      ArrayPool<byte>.Shared.Return(rented);
    }
  }
}
