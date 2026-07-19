using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace AssetStudio.StageC.Tests;

public sealed class CanonicalAssetMapTests
{
    [Fact]
    public void CanonicalMapFiltersSortsAndNormalizesIdentity()
    {
        var root = Path.Combine(Path.GetTempPath(), $"canonical-map-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var textureSource = CreateFile(root, "a", "texture.assets");
            var audioSource = CreateFile(root, "z", "audio.assets");
            var records = CanonicalAssetMap.Create(new List<AssetEntry>
            {
                Entry(audioSource, ClassIDType.AudioClip, 9, "sound"),
                Entry(textureSource, ClassIDType.Texture2D, 2, "texture")
            }, root);
            Assert.Equal(new[] { "a/texture.assets", "z/audio.assets" }, records.Select(record => record.SourceFile));
            Assert.Equal(new[] { "Texture2D", "AudioClip" }, records.Select(record => record.Type));
            Assert.All(records, record => Assert.False(Path.IsPathRooted(record.SourceFile)));
            Assert.Equal("2", records[0].PathId);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void CanonicalMapRejectsDuplicateUnsupportedAndEscapingRecords()
    {
        var root = Path.Combine(Path.GetTempPath(), $"canonical-map-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var source = CreateFile(root, "same.assets");
            var outside = Path.Combine(Path.GetTempPath(), $"outside-{Guid.NewGuid():N}.assets");
            File.WriteAllBytes(outside, new byte[] { 1 });
            Assert.Throws<InvalidDataException>(() => CanonicalAssetMap.Create(new[] { Entry(source, ClassIDType.Texture2D, 1, "one"), Entry(source, ClassIDType.Texture2D, 1, "two") }, root));
            Assert.Throws<InvalidDataException>(() => CanonicalAssetMap.Create(new[] { Entry(source, ClassIDType.TextAsset, 2, "text") }, root));
            Assert.Throws<InvalidDataException>(() => CanonicalAssetMap.Create(new[] { Entry(outside, ClassIDType.Texture2D, 3, "outside") }, root));
            File.Delete(outside);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void CanonicalDocumentUsesStableCamelCaseSchema()
    {
        var root = Path.Combine(Path.GetTempPath(), $"canonical-map-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var source = CreateFile(root, "texture.assets");
            var document = CanonicalAssetMap.CreateDocument(new[] { Entry(source, ClassIDType.Texture2D, 2, "texture") }, root);
            var json = JObject.Parse(JsonConvert.SerializeObject(document, Formatting.None));
            Assert.Equal(new[] { "schemaVersion", "assets" }, json.Properties().Select(property => property.Name));
            Assert.Equal(1, (int)json["schemaVersion"]);
            Assert.Equal(new[] { "sourceFile", "type", "classId", "pathId", "name", "container" }, ((JObject)json["assets"][0]).Properties().Select(property => property.Name));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void CanonicalRootSupportsFileAndDirectoryInputs()
    {
        var parent = Path.Combine(Path.GetTempPath(), $"canonical-root-{Guid.NewGuid():N}");
        var root = Path.Combine(parent, "RimWorldWin64_Data");
        var source = CreateFile(root, "resources.assets");
        try
        {
            Assert.Equal(root, AssetsHelper.ResolveCanonicalGameDataRoot(root));
            Assert.Equal(root, AssetsHelper.ResolveCanonicalGameDataRoot(source));
            Assert.Equal(new[] { source }, AssetsHelper.EnumerateCanonicalInputFiles(source));
        }
        finally { Directory.Delete(parent, true); }
    }

    [Fact]
    public void CanonicalMapRejectsContainerInputsBeforeParsing()
    {
        var root = Path.Combine(Path.GetTempPath(), $"canonical-container-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var zip = Path.Combine(root, "input.zip");
            File.WriteAllBytes(zip, new byte[] { 0x50, 0x4b, 0x03, 0x04 });
            var error = Assert.Throws<NotSupportedException>(() => CanonicalAssetMap.ValidatePhysicalInputs(new[] { zip }));
            Assert.Contains("ZipFile", error.Message);
        }
        finally { Directory.Delete(root, true); }
    }

    private static AssetEntry Entry(string source, ClassIDType type, long pathId, string name) => new() { Source = source, Type = type, PathID = pathId, Name = name, Container = "" };

    private static string CreateFile(string root, params string[] parts)
    {
        var path = parts.Aggregate(root, Path.Combine);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllBytes(path, new byte[] { 1 });
        return path;
    }
}
