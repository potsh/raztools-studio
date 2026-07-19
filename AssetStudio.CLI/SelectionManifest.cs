using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AssetStudio.CLI
{
    public sealed record SelectionManifestDocument(
        [property: JsonProperty("schemaVersion", Required = Required.Always)] int SchemaVersion,
        [property: JsonProperty("adapterId", Required = Required.Always)] string AdapterId,
        [property: JsonProperty("sourceLockHash", Required = Required.Always)] string SourceLockHash,
        [property: JsonProperty("upstreamSelectionHash", Required = Required.Always)] string UpstreamSelectionHash,
        [property: JsonProperty("entries", Required = Required.Always)] IReadOnlyList<ExtractionSelection> Entries,
        [property: JsonProperty("contentHash", Required = Required.Always)] string ContentHash);
    public sealed record ExtractionSelection(
        [property: JsonProperty("logicalId", Required = Required.Always)] string LogicalId,
        [property: JsonProperty("sourceFile", Required = Required.Always)] string SourceFile,
        [property: JsonProperty("type", Required = Required.Always)] string Type,
        [property: JsonProperty("classId", Required = Required.Always)] int ClassId,
        [property: JsonProperty("pathId", Required = Required.Always)] string PathId,
        [property: JsonProperty("expectedName", Required = Required.Always)] string ExpectedName,
        [property: JsonProperty("expectedContainer", Required = Required.AllowNull)] string ExpectedContainer);
    public sealed record SelectionCandidate(string SourceFile, string Type, int ClassId, string PathId, string Name, string Container);

    public static class SelectionManifest
    {
        private static readonly string[] DocumentKeys = { "schemaVersion", "adapterId", "sourceLockHash", "upstreamSelectionHash", "entries", "contentHash" };
        private static readonly string[] EntryKeys = { "logicalId", "sourceFile", "type", "classId", "pathId", "expectedName", "expectedContainer" };

        public static IReadOnlyList<ExtractionSelection> Load(string path)
        {
            return LoadDocument(path).Entries;
        }

        public static string ComputeHash(string path) => LoadDocument(path).ContentHash;

        public static SelectionManifestDocument LoadDocument(string path)
        {
            JObject raw;
            using (var reader = new JsonTextReader(File.OpenText(path)))
            {
                raw = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            }
            RequireExactKeys(raw, DocumentKeys, "Selection manifest");
            RequireType(raw, "schemaVersion", JTokenType.Integer, "Selection manifest");
            RequireType(raw, "adapterId", JTokenType.String, "Selection manifest");
            RequireType(raw, "sourceLockHash", JTokenType.String, "Selection manifest");
            RequireType(raw, "upstreamSelectionHash", JTokenType.String, "Selection manifest");
            RequireType(raw, "entries", JTokenType.Array, "Selection manifest");
            RequireType(raw, "contentHash", JTokenType.String, "Selection manifest");
            if (raw["entries"] is not JArray entries)
                throw new InvalidDataException("Selection manifest entries must be an array.");
            foreach (var token in entries)
            {
                if (token is not JObject entry)
                    throw new InvalidDataException("Selection manifest entries must be objects.");
                RequireExactKeys(entry, EntryKeys, "Selection manifest entry");
                foreach (var key in new[] { "logicalId", "sourceFile", "type", "pathId", "expectedName" })
                    RequireType(entry, key, JTokenType.String, "Selection manifest entry");
                RequireType(entry, "classId", JTokenType.Integer, "Selection manifest entry");
                if (entry["expectedContainer"]?.Type is not (JTokenType.String or JTokenType.Null))
                    throw new InvalidDataException("Selection manifest entry expectedContainer must be a string or null.");
            }
            var expected = raw.Value<string>("contentHash");
            raw.Remove("contentHash");
            if (!string.Equals(expected, StableJsonHash(raw), StringComparison.Ordinal))
                throw new InvalidDataException("Selection manifest contentHash does not match canonical content.");
            raw["contentHash"] = expected;
            var document = raw.ToObject<SelectionManifestDocument>() ?? throw new InvalidDataException("Selection manifest must be a JSON object.");
            if (document.SchemaVersion != 1 || document.AdapterId != "raztools-studio-contract-v1" || !IsHash(document.SourceLockHash) || !IsHash(document.UpstreamSelectionHash) || !IsHash(document.ContentHash))
                throw new InvalidDataException("Selection manifest envelope is not supported.");
            var selections = document.Entries?.ToList() ?? throw new InvalidDataException("Selection manifest entries are required.");
            if (selections.Count == 0)
                throw new InvalidDataException("Selection manifest must not be empty.");
            foreach (var selection in selections)
                Validate(selection);
            if (selections.Select(selection => selection.LogicalId).Distinct(StringComparer.Ordinal).Count() != selections.Count)
                throw new InvalidDataException("Selection manifest contains duplicate logicalId values.");
            if (selections.Select(Identity).Distinct(StringComparer.Ordinal).Count() != selections.Count)
                throw new InvalidDataException("Selection manifest contains duplicate asset identities.");
            return document;
        }

        private static bool IsHash(string value) => value?.Length == 64 && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
        private static string StableJsonHash(JToken token) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(CanonicalJson(token)))).ToLowerInvariant();
        private static string CanonicalJson(JToken token) => token switch
        {
            JObject obj => "{" + string.Join(",", obj.Properties().OrderBy(property => property.Name, StringComparer.Ordinal).Select(property => JsonConvert.SerializeObject(property.Name, Formatting.None) + ":" + CanonicalJson(property.Value))) + "}",
            JArray array => "[" + string.Join(",", array.Select(CanonicalJson)) + "]",
            _ => token.ToString(Formatting.None)
        };

        public static IReadOnlyList<SelectionCandidate> Resolve(IReadOnlyList<ExtractionSelection> selections, IReadOnlyList<SelectionCandidate> candidates)
        {
            var resolved = new List<SelectionCandidate>();
            foreach (var selection in selections)
            {
                var matches = candidates.Where(candidate => Identity(candidate) == Identity(selection) && candidate.Type == selection.Type).ToArray();
                if (matches.Length != 1)
                    throw new InvalidDataException(matches.Length == 0 ? $"Selection identity was not found: {Identity(selection)}" : $"Selection identity is ambiguous: {Identity(selection)}");
                var candidate = matches[0];
                if (!string.Equals(selection.ExpectedName, candidate.Name, StringComparison.Ordinal)
                    || !string.Equals(selection.ExpectedContainer, candidate.Container, StringComparison.Ordinal))
                    throw new InvalidDataException($"Selection expected name/container mismatch: {selection.LogicalId}");
                resolved.Add(candidate);
            }
            return resolved;
        }

        public static string Identity(ExtractionSelection selection) => $"{selection.SourceFile}\u001f{selection.ClassId}\u001f{selection.PathId}";
        public static string Identity(SelectionCandidate candidate) => $"{candidate.SourceFile}\u001f{candidate.ClassId}\u001f{candidate.PathId}";

        private static void Validate(ExtractionSelection selection)
        {
            if (selection == null || string.IsNullOrWhiteSpace(selection.LogicalId) || !char.IsAsciiLetterOrDigit(selection.LogicalId[0]) || !selection.LogicalId.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.') || selection.LogicalId.EndsWith('.') || Path.GetInvalidFileNameChars().Any(selection.LogicalId.Contains) || IsReservedWindowsName(selection.LogicalId))
                throw new InvalidDataException("Selection logicalId must be a safe non-empty identifier.");
            if (string.IsNullOrWhiteSpace(selection.SourceFile) || Path.IsPathRooted(selection.SourceFile) || selection.SourceFile.Split('/').Any(segment => segment is "" or "." or "..") || selection.SourceFile.Contains('\\'))
                throw new InvalidDataException("Selection sourceFile must be a relative slash-normalized path.");
            if ((selection.Type != "Texture2D" || selection.ClassId != (int)ClassIDType.Texture2D) && (selection.Type != "AudioClip" || selection.ClassId != (int)ClassIDType.AudioClip) || string.IsNullOrWhiteSpace(selection.PathId) || string.IsNullOrWhiteSpace(selection.ExpectedName))
                throw new InvalidDataException("Selection contains an unsupported or incomplete asset identity.");
        }

        private static bool IsReservedWindowsName(string logicalId)
        {
            var stem = logicalId.Split('.')[0].ToUpperInvariant();
            return stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] is >= '1' and <= '9');
        }

        private static void RequireExactKeys(JObject value, IReadOnlyCollection<string> expected, string label)
        {
            var actual = value.Properties().Select(property => property.Name).ToArray();
            if (actual.Length != expected.Count || actual.Except(expected, StringComparer.Ordinal).Any())
                throw new InvalidDataException($"{label} fields do not exactly match the contract.");
        }

        private static void RequireType(JObject value, string key, JTokenType expected, string label)
        {
            if (value[key]?.Type != expected)
                throw new InvalidDataException($"{label} field {key} has the wrong JSON type.");
        }
    }
}
