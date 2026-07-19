using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace AssetStudio
{
    public sealed record CanonicalAssetMapDocument(
        [property: JsonProperty("schemaVersion", Order = 1)] int SchemaVersion,
        [property: JsonProperty("assets", Order = 2)] IReadOnlyList<CanonicalAssetRecord> Assets);

    public sealed record CanonicalAssetRecord(
        [property: JsonProperty("sourceFile", Order = 1)] string SourceFile,
        [property: JsonProperty("type", Order = 2)] string Type,
        [property: JsonProperty("classId", Order = 3)] int ClassId,
        [property: JsonProperty("pathId", Order = 4)] string PathId,
        [property: JsonProperty("name", Order = 5)] string Name,
        [property: JsonProperty("container", Order = 6)] string Container);

    internal static class CanonicalAssetMap
    {
        internal static void ValidatePhysicalInputs(IEnumerable<string> files)
        {
            foreach (var file in files ?? throw new ArgumentNullException(nameof(files)))
            {
                using var reader = new FileReader(file);
                if (reader.FileType is not FileType.AssetsFile and not FileType.ResourceFile)
                    throw new NotSupportedException($"Canonical maps do not support container input {reader.FileType}: {file}");
            }
        }

        internal static IReadOnlyList<CanonicalAssetRecord> Create(IEnumerable<AssetEntry> entries, string gameDataRoot)
        {
            if (entries == null)
                throw new ArgumentNullException(nameof(entries));
            var root = Path.GetFullPath(gameDataRoot ?? throw new ArgumentNullException(nameof(gameDataRoot)));
            var records = entries.Select(entry => CreateRecord(entry, root))
                .OrderBy(entry => entry.SourceFile, StringComparer.Ordinal)
                .ThenBy(entry => entry.ClassId)
                .ThenBy(entry => entry.PathId, StringComparer.Ordinal)
                .ToArray();
            var duplicate = records.GroupBy(entry => $"{entry.SourceFile}\u001f{entry.ClassId}\u001f{entry.PathId}", StringComparer.Ordinal).FirstOrDefault(group => group.Count() != 1);
            if (duplicate != null)
                throw new InvalidDataException($"Canonical asset identity is duplicated: {duplicate.Key}");
            return records;
        }

        internal static CanonicalAssetMapDocument CreateDocument(IEnumerable<AssetEntry> entries, string gameDataRoot) => new(1, Create(entries, gameDataRoot));

        private static CanonicalAssetRecord CreateRecord(AssetEntry entry, string root)
        {
            if (entry == null || (entry.Type != ClassIDType.Texture2D && entry.Type != ClassIDType.AudioClip))
                throw new InvalidDataException("Canonical maps only support Texture2D and AudioClip entries.");
            if (string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.Source))
                throw new InvalidDataException("Canonical assets require non-empty source and name.");
            var source = Path.GetFullPath(entry.Source);
            if (!File.Exists(source))
                throw new FileNotFoundException("Canonical asset source does not exist.", source);
            var relative = Path.GetRelativePath(root, source).Replace('\\', '/');
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
                throw new InvalidDataException("Canonical asset source escapes the game data root.");
            EnsureNoReparsePoint(root, source);
            return new CanonicalAssetRecord(relative, entry.Type.ToString(), (int)entry.Type, entry.PathID.ToString(CultureInfo.InvariantCulture), entry.Name, string.IsNullOrEmpty(entry.Container) ? null : entry.Container);
        }

        private static void EnsureNoReparsePoint(string root, string source)
        {
            FileSystemInfo current = new FileInfo(source);
            while (current != null)
            {
                if (current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Canonical asset sources cannot traverse a reparse point.");
                if (current is DirectoryInfo directory && string.Equals(directory.FullName, root, StringComparison.OrdinalIgnoreCase))
                    return;
                current = current is FileInfo file ? file.Directory : ((DirectoryInfo)current).Parent;
            }
            throw new InvalidDataException("Canonical asset source is not contained by the game data root.");
        }
    }
}
