using System.Globalization;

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
    ArgumentNullException.ThrowIfNull(output);
    if (string.IsNullOrEmpty(rootFolder) || !Directory.Exists(rootFolder)) {
      return;
    }

    var dirInfo = new DirectoryInfo(rootFolder);
    var files = new List<FileInfo>(
      dirInfo.EnumerateFiles("*.xml", SearchOption.AllDirectories));
    files.Sort(static (a, b) =>
      StringComparer.OrdinalIgnoreCase.Compare(a.FullName, b.FullName));

    for (int i = 0; i < files.Count; i++) {
      FileInfo info = files[i];
      string rel = Path.GetRelativePath(rootFolder, info.FullName)
        .Replace('\\', '/');
      output.Add(string.Create(
        CultureInfo.InvariantCulture,
        $"{scopeLabel}:{rel}:{info.Length}:{info.LastWriteTimeUtc.Ticks}"));
    }
  }
}
