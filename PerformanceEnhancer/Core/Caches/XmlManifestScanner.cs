using System;
using System.Collections.Generic;
using System.IO;

namespace PerformanceEnhancer.Core.Caches;

/// <summary>
/// Deterministically enumerates XML files inside mod folders and formats
/// relative path, length, and UTC write ticks for cache manifest hashing.
/// </summary>
public static class XmlManifestScanner {
  /// <summary>
  /// Appends sorted XML file metadata records from
  /// <paramref name="rootFolder"/> to <paramref name="output"/>. Missing
  /// folders are ignored cleanly.
  /// </summary>
  /// <param name="scopeLabel">Mod/folder identifier prefix.</param>
  /// <param name="rootFolder">Directory path to scan recursively.</param>
  /// <param name="output">Target manifest entry list.</param>
  public static void AppendDirectoryEntries(
    string scopeLabel,
    string rootFolder,
    List<string> output) {
    if (output == null) {
      throw new ArgumentNullException(nameof(output));
    }
    if (string.IsNullOrEmpty(rootFolder) || !Directory.Exists(rootFolder)) {
      return;
    }

    string[] files = Directory.GetFiles(
      rootFolder, "*.xml", SearchOption.AllDirectories);
    Array.Sort(files, StringComparer.OrdinalIgnoreCase);

    for (int i = 0; i < files.Length; i++) {
      string full = files[i];
      var info = new FileInfo(full);
      string rel = Path.GetRelativePath(rootFolder, full)
        .Replace('\\', '/');
      output.Add(
        $"{scopeLabel}:{rel}:{info.Length}:{info.LastWriteTimeUtc.Ticks}");
    }
  }
}
