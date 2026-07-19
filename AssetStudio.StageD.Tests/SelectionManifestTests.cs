using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using AssetStudio.CLI;
using Xunit;

namespace AssetStudio.StageD.Tests;

public sealed class SelectionManifestTests
{
    [Fact]
    public void ManifestUsesCanonicalEnvelopeAndSelectsExactPathId()
    {
        var path = WriteManifest();
        try
        {
            var selections = SelectionManifest.Load(path);
            var resolved = SelectionManifest.Resolve(selections, new[]
            {
                new SelectionCandidate("resources.assets", "Texture2D", 28, "1", "same", null),
                new SelectionCandidate("resources.assets", "Texture2D", 28, "2", "same", null)
            });
            Assert.Single(resolved);
            Assert.Equal("2", resolved[0].PathId);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ManifestRejectsHashUnknownDuplicateAndExpectedMismatch()
    {
        var path = WriteManifest();
        try
        {
            var selections = SelectionManifest.Load(path);
            Assert.Throws<InvalidDataException>(() => SelectionManifest.Resolve(selections, Array.Empty<SelectionCandidate>()));
            Assert.Throws<InvalidDataException>(() => SelectionManifest.Resolve(selections, new[] { new SelectionCandidate("resources.assets", "Texture2D", 28, "2", "wrong", null) }));
            Assert.Throws<InvalidDataException>(() => SelectionManifest.Resolve(selections, new[] { new SelectionCandidate("resources.assets", "Texture2D", 28, "2", "same", null), new SelectionCandidate("resources.assets", "Texture2D", 28, "2", "same", null) }));
            File.WriteAllText(path, "{\"schemaVersion\":1,\"adapterId\":\"raztools-studio-contract-v1\",\"sourceLockHash\":\"" + new string('a', 64) + "\",\"upstreamSelectionHash\":\"" + new string('b', 64) + "\",\"entries\":[],\"contentHash\":\"" + new string('0', 64) + "\"}");
            Assert.Throws<InvalidDataException>(() => SelectionManifest.Load(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ManifestRejectsTypeClassMismatchAndResolverRejectsWrongType()
    {
        var path = WriteManifest();
        try
        {
            var selections = SelectionManifest.Load(path);
            Assert.Throws<InvalidDataException>(() => SelectionManifest.Resolve(selections, new[] { new SelectionCandidate("resources.assets", "AudioClip", 28, "2", "same", null) }));
            File.WriteAllText(path, "{\"adapterId\":\"raztools-studio-contract-v1\",\"entries\":[{\"classId\":83,\"expectedContainer\":null,\"expectedName\":\"same\",\"logicalId\":\"target\",\"pathId\":\"2\",\"sourceFile\":\"resources.assets\",\"type\":\"Texture2D\"}],\"schemaVersion\":1,\"sourceLockHash\":\"" + new string('a', 64) + "\",\"upstreamSelectionHash\":\"" + new string('b', 64) + "\",\"contentHash\":\"" + new string('0', 64) + "\"}");
            Assert.Throws<InvalidDataException>(() => SelectionManifest.Load(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ManifestRejectsUnknownEnvelopeAndEntryFields()
    {
        var envelope = WriteCanonicalManifest("{\"adapterId\":\"raztools-studio-contract-v1\",\"entries\":[{\"classId\":28,\"expectedContainer\":null,\"expectedName\":\"same\",\"logicalId\":\"target\",\"pathId\":\"2\",\"sourceFile\":\"resources.assets\",\"type\":\"Texture2D\"}],\"schemaVersion\":1,\"sourceLockHash\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"unexpected\":true,\"upstreamSelectionHash\":\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\"}");
        var entry = WriteCanonicalManifest("{\"adapterId\":\"raztools-studio-contract-v1\",\"entries\":[{\"classId\":28,\"expectedContainer\":null,\"expectedName\":\"same\",\"logicalId\":\"target\",\"pathId\":\"2\",\"sourceFile\":\"resources.assets\",\"type\":\"Texture2D\",\"unexpected\":true}],\"schemaVersion\":1,\"sourceLockHash\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"upstreamSelectionHash\":\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\"}");
        try
        {
            Assert.Throws<InvalidDataException>(() => SelectionManifest.Load(envelope));
            Assert.Throws<InvalidDataException>(() => SelectionManifest.Load(entry));
        }
        finally
        {
            File.Delete(envelope);
            File.Delete(entry);
        }
    }

    [Fact]
    public void ManifestRejectsWrongCasingScalarTypesAndDuplicateProperties()
    {
        var wrongType = WriteCanonicalManifest("{\"adapterId\":\"raztools-studio-contract-v1\",\"entries\":[{\"classId\":\"28\",\"expectedContainer\":null,\"expectedName\":\"same\",\"logicalId\":\"target\",\"pathId\":\"2\",\"sourceFile\":\"resources.assets\",\"type\":\"Texture2D\"}],\"schemaVersion\":1,\"sourceLockHash\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"upstreamSelectionHash\":\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\"}");
        var wrongCasing = WriteRaw("{\"AdapterId\":\"raztools-studio-contract-v1\",\"entries\":[],\"schemaVersion\":1,\"sourceLockHash\":\"" + new string('a', 64) + "\",\"upstreamSelectionHash\":\"" + new string('b', 64) + "\",\"contentHash\":\"" + new string('0', 64) + "\"}");
        var duplicate = WriteRaw("{\"adapterId\":\"raztools-studio-contract-v1\",\"adapterId\":\"raztools-studio-contract-v1\",\"entries\":[],\"schemaVersion\":1,\"sourceLockHash\":\"" + new string('a', 64) + "\",\"upstreamSelectionHash\":\"" + new string('b', 64) + "\",\"contentHash\":\"" + new string('0', 64) + "\"}");
        try
        {
            Assert.Throws<InvalidDataException>(() => SelectionManifest.Load(wrongType));
            Assert.Throws<InvalidDataException>(() => SelectionManifest.Load(wrongCasing));
            Assert.ThrowsAny<Exception>(() => SelectionManifest.Load(duplicate));
        }
        finally
        {
            File.Delete(wrongType);
            File.Delete(wrongCasing);
            File.Delete(duplicate);
        }
    }

    private static string WriteManifest()
    {
        const string baseJson = "{\"adapterId\":\"raztools-studio-contract-v1\",\"entries\":[{\"classId\":28,\"expectedContainer\":null,\"expectedName\":\"same\",\"logicalId\":\"target\",\"pathId\":\"2\",\"sourceFile\":\"resources.assets\",\"type\":\"Texture2D\"}],\"schemaVersion\":1,\"sourceLockHash\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"upstreamSelectionHash\":\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\"}";
        return WriteCanonicalManifest(baseJson);
    }

    private static string WriteCanonicalManifest(string baseJson)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(baseJson))).ToLowerInvariant();
        var path = Path.Combine(Path.GetTempPath(), $"selection-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, baseJson[..^1] + ",\"contentHash\":\"" + hash + "\"}");
        return path;
    }

    private static string WriteRaw(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), $"selection-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        return path;
    }
}
