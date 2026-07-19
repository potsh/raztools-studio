using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace AssetStudio
{
    public static class AssetMapCompletion
    {
        public static Task WriteAsync(string completionPath, string operation, AssetsHelper.AssetMapBuildResult result)
        {
            if (string.IsNullOrWhiteSpace(completionPath))
                throw new ArgumentException("A completion path is required.", nameof(completionPath));
            if (File.Exists(completionPath) || Directory.Exists(completionPath))
                throw new IOException("Completion output already exists.");

            var parent = Path.GetDirectoryName(Path.GetFullPath(completionPath));
            Directory.CreateDirectory(parent);
            var temporary = Path.Combine(parent, $".{Path.GetFileName(completionPath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                var payload = new
                {
                    schemaVersion = 1,
                    status = "success",
                    operation,
                    visited = result.Files.Visited,
                    valid = result.Files.Valid,
                    invalid = result.Files.Invalid,
                    forkVersion = typeof(AssetsHelper).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                        ?? typeof(AssetsHelper).Assembly.GetName().Version?.ToString()
                };
                var json = JsonConvert.SerializeObject(payload, Formatting.Indented);
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, true))
                {
                    writer.Write(json);
                    writer.Flush();
                    stream.Flush(true);
                }
                File.Move(temporary, completionPath);
            }
            catch
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
                throw;
            }
            return Task.CompletedTask;
        }
    }
}
