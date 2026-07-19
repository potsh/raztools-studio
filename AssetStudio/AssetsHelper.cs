using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Globalization;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Text;
using MessagePack;
using System.Threading.Tasks;
using System.Reflection;

namespace AssetStudio
{
    public static class AssetsHelper
    {
        public const string MapName = "Maps";

        public static bool Minimal = true;
        public static CancellationTokenSource tokenSource = new CancellationTokenSource();

        private static string BaseFolder = "";
        private static Dictionary<string, Entry> CABMap = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        private static Dictionary<string, HashSet<long>> Offsets = new Dictionary<string, HashSet<long>>();
        private static AssetsManager assetsManager = new AssetsManager() { Silent = true, SkipProcess = true, ResolveDependencies = false, ThrowOnError = true };

        public sealed record FileProcessingStatistics(int Total, int Visited, int Valid, int Invalid);
        public sealed record AssetMapBuildResult(FileProcessingStatistics Files, int Assets);

        public record Entry
        {
            public string Path { get; set; }
            public long Offset { get; set; }
            public List<string> Dependencies { get; set; }
        }

        public static void SetUnityVersion(string version)
        {
            assetsManager.SpecifyUnityVersion = version;
        }

        public static string[] GetMaps()
        {
            Directory.CreateDirectory(MapName);
            var files = Directory.GetFiles(MapName, "*.bin", SearchOption.TopDirectoryOnly);
            var mapNames = files.Select(Path.GetFileNameWithoutExtension).ToArray();
            Logger.Verbose($"Found {mapNames.Length} CABMaps under Maps folder");
            return mapNames;
        }

        public static void Clear()
        {
            CABMap.Clear();
            Offsets.Clear();
            BaseFolder = string.Empty;
            assetsManager.SpecifyUnityVersion = string.Empty;

            tokenSource.Dispose();
            tokenSource = new CancellationTokenSource();

            Logger.Verbose("Cleared AssetsHelper successfully !!");
        }

        public static void ClearOffsets()
        {
            Offsets.Clear();
            Logger.Verbose("Cleared cached offsets");
        }

        public static bool TryGet(string path, out long[] offsets)
        {
            if (Offsets.TryGetValue(path, out var list) && list.Count > 0)
            {
                Logger.Verbose($"Found {list.Count} offsets for path {path}");
                offsets = list.ToArray();
                return true;
            }
            offsets = Array.Empty<long>();
            return false;
        }

        public static void AddCABOffsets(string[] paths, List<string> cabs)
        {
            for (int i = 0; i < cabs.Count; i++)
            {
                var cab = cabs[i];
                if (CABMap.TryGetValue(cab, out var entry))
                {
                    var fullPath = Path.Combine(BaseFolder, entry.Path);
                    Logger.Verbose($"Found {cab} in {fullPath}");
                    if (!paths.Contains(fullPath))
                    {
                        Offsets.TryAdd(fullPath, new HashSet<long>());
                        Offsets[fullPath].Add(entry.Offset);
                        Logger.Verbose($"Added {fullPath} to Offsets, at offset {entry.Offset}");
                    }
                    foreach (var dep in entry.Dependencies)
                    {
                        if (!cabs.Contains(dep))
                            cabs.Add(dep);
                    }
                }
            }
        }

        public static bool FindCAB(string path, out List<string> cabs)
        {
            var relativePath = Path.GetRelativePath(BaseFolder, path);
            cabs = CABMap.AsParallel().Where(x => x.Value.Path.Equals(relativePath, StringComparison.OrdinalIgnoreCase)).Select(x => x.Key).Distinct().ToList();
            Logger.Verbose($"Found {cabs.Count} that belongs to {relativePath}");
            return cabs.Count != 0;
        }

        public static string[] ProcessFiles(string[] files)
        {
            foreach (var file in files)
            {
                Offsets.TryAdd(file, new HashSet<long>());
                Logger.Verbose($"Added {file} to Offsets dictionary");
                if (FindCAB(file, out var cabs))
                {
                    AddCABOffsets(files, cabs);
                }
            }
            Logger.Verbose($"Finished resolving dependncies, the original {files.Length} files will be loaded entirely, and the {Offsets.Count - files.Length} dependicnes will be loaded from cached offsets only");
            return Offsets.Keys.ToArray();
        }

        public static string[] ProcessDependencies(string[] files)
        {
            if (CABMap.Count == 0)
            {
                Logger.Warning("CABMap is not build, skip resolving dependencies...");
            }
            else
            {
                Logger.Info("Resolving Dependencies...");
                files = ProcessFiles(files);
            }
            return files;
        }

        public static void BuildCABMap(string[] files, string mapName, string baseFolder, Game game)
        {
            Logger.Info("Building CABMap...");
            CABMap.Clear();
            Progress.Reset();
            var collision = 0;
            BaseFolder = baseFolder;
            assetsManager.Game = game;
            LoadFiles(files, file => BuildCABMap(file, ref collision));
            DumpCABMap(mapName);
            Logger.Info($"CABMap build successfully !! {collision} collisions found");
        }

        private static FileProcessingStatistics LoadFiles(string[] files, Action<string> process)
        {
            if (files == null || files.Length == 0)
                throw new InvalidOperationException("No input files were provided.");

            var path = Path.GetDirectoryName(Path.GetFullPath(files[0]));
            ImportHelper.MergeSplitAssets(path);
            return ProcessFileSnapshot(
                ImportHelper.ProcessingSplitFiles(files.ToList()),
                file => assetsManager.LoadFiles(file),
                () => assetsManager.assetsFileList.Count > 0,
                process,
                () => assetsManager.Clear(),
                (visited, total, file, valid) =>
                {
                    var message = valid ? $"Processed {Path.GetFileName(file)}" : $"Removed {Path.GetFileName(file)}, no assets found";
                    Logger.Info($"[{visited}/{total}] {message}");
                    Progress.Report(visited, total);
                });
        }

        // Snapshotting prevents invalid entries from changing traversal order or progress totals.
        internal static FileProcessingStatistics ProcessFileSnapshot(
            IEnumerable<string> files,
            Action<string> load,
            Func<bool> hasAssets,
            Action<string> process,
            Action clear,
            Action<int, int, string, bool> report = null)
        {
            var snapshot = files?.ToArray() ?? Array.Empty<string>();
            if (snapshot.Length == 0)
                throw new InvalidOperationException("No input files were found.");

            var valid = 0;
            var invalid = 0;
            for (var index = 0; index < snapshot.Length; index++)
            {
                var file = snapshot[index];
                try
                {
                    load(file);
                    var isValid = hasAssets();
                    if (isValid)
                    {
                        valid++;
                        process(file);
                    }
                    else
                    {
                        invalid++;
                    }
                    report?.Invoke(index + 1, snapshot.Length, file, isValid);
                }
                finally
                {
                    clear();
                }
            }

            if (valid == 0)
                throw new InvalidOperationException("No valid Unity asset files were found.");

            return new FileProcessingStatistics(snapshot.Length, snapshot.Length, valid, invalid);
        }

        private static void BuildCABMap(string file, ref int collision)
        {
            var relativePath = Path.GetRelativePath(BaseFolder, file);
            foreach (var assetsFile in assetsManager.assetsFileList)
            {
                if (tokenSource.IsCancellationRequested)
                {
                    throw new OperationCanceledException("Building CABMap was cancelled.", tokenSource.Token);
                }
                var entry = new Entry()
                {
                    Path = relativePath,
                    Offset = assetsFile.offset,
                    Dependencies = assetsFile.m_Externals.Select(x => x.fileName).ToList()
                };

                if (CABMap.ContainsKey(assetsFile.fileName))
                {
                    collision++;
                    continue;
                }
                CABMap.Add(assetsFile.fileName, entry);
            }
        }

        private static void DumpCABMap(string mapName)
        {
            WriteAtomically(new List<(string Final, Action<string> Write)> { CreateCabMapOutput(mapName) });
        }

        public static bool LoadCABMapInternal(string mapName)
        {
            Logger.Info($"Loading {mapName}...");
            try
            {
                CABMap.Clear();
                using var fs = File.OpenRead(Path.Combine(MapName, $"{mapName}.bin"));
                using var reader = new BinaryReader(fs);
                ParseCABMap(reader);
                Logger.Verbose($"Initialized CABMap with {CABMap.Count} entries");
                Logger.Info($"Loaded {mapName} !!");
            }
            catch (Exception e)
            {
                Logger.Warning($"{mapName} was not loaded, {e}");
                return false;
            }

            return true;
        }

        public static bool LoadCABMap(string path)
        {
            var mapName = Path.GetFileNameWithoutExtension(path);
            Logger.Info($"Loading {mapName}...");
            try
            {
                CABMap.Clear();
                using var fs = File.OpenRead(path);
                using var reader = new BinaryReader(fs);
                ParseCABMap(reader);
                Logger.Verbose($"Initialized CABMap with {CABMap.Count} entries");
                Logger.Info($"Loaded {mapName} !!");
            }
            catch (Exception e)
            {
                Logger.Warning($"{mapName} was not loaded, {e}");
                return false;
            }

            return true;
        }

        private static void ParseCABMap(BinaryReader reader)
        {
            BaseFolder = reader.ReadString();
            var count = reader.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                var cab = reader.ReadString();
                var path = reader.ReadString();
                var offset = reader.ReadInt64();
                var depCount = reader.ReadInt32();
                var dependencies = new List<string>();
                for (int j = 0; j < depCount; j++)
                {
                    dependencies.Add(reader.ReadString());
                }
                var entry = new Entry()
                {
                    Path = path,
                    Offset = offset,
                    Dependencies = dependencies
                };
                CABMap.Add(cab, entry);
            }
        } 

        public static async Task<AssetMapBuildResult> BuildAssetMap(string[] files, string mapName, Game game, string savePath, ExportListType exportListType, ClassIDType[] typeFilters = null, Regex[] nameFilters = null, Regex[] containerFilters = null)
        {
            Logger.Info("Building AssetMap...");
            Progress.Reset();
            assetsManager.Game = game;
            var assets = new List<AssetEntry>();
            var statistics = LoadFiles(files, file => BuildAssetMap(file, assets, typeFilters, nameFilters, containerFilters));
            UpdateContainers(assets, game);
            await ExportAssetsMap(assets, game, mapName, savePath, exportListType);
            return new AssetMapBuildResult(statistics, assets.Count);
        }

        public static async Task<AssetMapBuildResult> BuildCanonicalAssetMap(string[] files, string mapName, string gameDataRoot, Game game, string savePath)
        {
            Logger.Info("Building canonical asset map...");
            Progress.Reset();
            CanonicalAssetMap.ValidatePhysicalInputs(files);
            assetsManager.Game = game;
            var assets = new List<AssetEntry>();
            var types = new[] { ClassIDType.Texture2D, ClassIDType.AudioClip };
            var statistics = LoadFiles(files, file => BuildAssetMap(file, assets, types, canonicalInputFile: file));
            var document = CanonicalAssetMap.CreateDocument(assets, gameDataRoot);
            var outputRoot = GetSafeOutputRoot(savePath);
            var final = CombineOutput(outputRoot, $"{ValidateMapName(mapName)}.canonical.json");
            Action<string> write = temporary =>
            {
                using var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, true);
                var serializer = new JsonSerializer { Formatting = Newtonsoft.Json.Formatting.None };
                serializer.Serialize(writer, document);
                writer.Flush();
                stream.Flush(true);
            };
            await Task.Run(() => WriteAtomically(new List<(string Final, Action<string> Write)> { (final, write) }));
            return new AssetMapBuildResult(statistics, document.Assets.Count);
        }

        private static void BuildAssetMap(string file, List<AssetEntry> assets, ClassIDType[] typeFilters = null, Regex[] nameFilters = null, Regex[] containerFilters = null, string canonicalInputFile = null)
        {
            var containers = new List<(PPtr<Object>, string)>();
            var mihoyoBinDataNames = new List<(PPtr<Object>, string)>();
            var objectAssetItemDic = new Dictionary<Object, AssetEntry>();
            var animators = new List<(PPtr<Object>, AssetEntry)>();
            foreach (var assetsFile in assetsManager.assetsFileList)
            {
                var source = string.IsNullOrWhiteSpace(assetsFile.originalPath) ? assetsFile.fullName : assetsFile.originalPath;
                if (canonicalInputFile != null && !string.Equals(Path.GetFullPath(source), Path.GetFullPath(canonicalInputFile), StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var objInfo in assetsFile.m_Objects)
                {
                    if (tokenSource.IsCancellationRequested)
                    {
                        throw new OperationCanceledException("Building AssetMap was cancelled.", tokenSource.Token);
                    }
                    var objectReader = new ObjectReader(assetsFile.reader, assetsFile, objInfo, assetsManager.Game);
                    var obj = new Object(objectReader);
                    var asset = new AssetEntry()
                    {
                        Source = canonicalInputFile == null ? file : source,
                        PathID = objectReader.m_PathID,
                        Type = objectReader.type,
                        Container = ""
                    };

                    var exportable = false;
                    try
                    {
                        switch (objectReader.type)
                        {
                            case ClassIDType.AssetBundle when ClassIDType.AssetBundle.CanParse():
                                var assetBundle = new AssetBundle(objectReader);
                                foreach (var m_Container in assetBundle.m_Container)
                                {
                                    var preloadIndex = m_Container.Value.preloadIndex;
                                    var preloadSize = m_Container.Value.preloadSize;
                                    var preloadEnd = preloadIndex + preloadSize;
                                    for (int k = preloadIndex; k < preloadEnd; k++)
                                    {
                                        containers.Add((assetBundle.m_PreloadTable[k], m_Container.Key));
                                    }
                                }

                                obj = null;
                                asset.Name = assetBundle.m_Name;
                                exportable = ClassIDType.AssetBundle.CanExport();
                                break;
                            case ClassIDType.GameObject when ClassIDType.GameObject.CanParse():
                                var gameObject = new GameObject(objectReader);
                                obj = gameObject;
                                asset.Name = gameObject.m_Name;
                                exportable = ClassIDType.GameObject.CanExport();
                                break;
                            case ClassIDType.Shader when ClassIDType.Shader.CanParse():
                                asset.Name = objectReader.ReadAlignedString();
                                if (string.IsNullOrEmpty(asset.Name))
                                {
                                    var m_parsedForm = new SerializedShader(objectReader);
                                    asset.Name = m_parsedForm.m_Name;
                                }

                                exportable = ClassIDType.Shader.CanExport();
                                break;
                            case ClassIDType.Animator when ClassIDType.Animator.CanParse():
                                var component = new PPtr<Object>(objectReader);
                                animators.Add((component, asset));
                                exportable = ClassIDType.Animator.CanExport();
                                break;
                            case ClassIDType.MiHoYoBinData when ClassIDType.MiHoYoBinData.CanParse():
                                var MiHoYoBinData = new MiHoYoBinData(objectReader);
                                obj = MiHoYoBinData;
                                exportable = ClassIDType.MiHoYoBinData.CanExport();
                                break;
                            case ClassIDType.IndexObject when ClassIDType.IndexObject.CanParse():
                                var indexObject = new IndexObject(objectReader);
                                obj = null;
                                foreach (var index in indexObject.AssetMap)
                                {
                                    mihoyoBinDataNames.Add((index.Value.Object, index.Key));
                                }
                                asset.Name = "IndexObject";
                                exportable = ClassIDType.IndexObject.CanExport();
                                break;
                            case ClassIDType.Font when ClassIDType.Font.CanExport():
                            case ClassIDType.Material when ClassIDType.Material.CanExport():
                            case ClassIDType.Texture when ClassIDType.Texture.CanExport():
                            case ClassIDType.Mesh when ClassIDType.Mesh.CanExport():
                            case ClassIDType.Sprite when ClassIDType.Sprite.CanExport():
                            case ClassIDType.TextAsset when ClassIDType.TextAsset.CanExport():
                            case ClassIDType.Texture2D when ClassIDType.Texture2D.CanExport():
                            case ClassIDType.VideoClip when ClassIDType.VideoClip.CanExport():
                            case ClassIDType.AudioClip when ClassIDType.AudioClip.CanExport():
                            case ClassIDType.AnimationClip when ClassIDType.AnimationClip.CanExport():
                                asset.Name = objectReader.ReadAlignedString();
                                exportable = true;
                                break;
                            default:
                                asset.Name = objectReader.type.ToString();
                                exportable = !Minimal;
                                break;
                        }
                    }
                    catch (Exception e)
                    {
                        var sb = new StringBuilder();
                        sb.AppendLine("Unable to load object")
                            .AppendLine($"Assets {assetsFile.fileName}")
                            .AppendLine($"Path {assetsFile.originalPath}")
                            .AppendLine($"Type {objectReader.type}")
                            .AppendLine($"PathID {objectReader.m_PathID}")
                            .Append(e);
                        throw new InvalidDataException(sb.ToString(), e);
                    }
                    if (obj != null)
                    {
                        objectAssetItemDic.Add(obj, asset);
                        assetsFile.AddObject(obj);
                    }
                    var isMatchRegex = nameFilters.IsNullOrEmpty() || nameFilters.Any(x => x.IsMatch(asset.Name) || asset.Type == ClassIDType.Animator);
                    var isFilteredType = typeFilters.IsNullOrEmpty() || typeFilters.Contains(asset.Type) || asset.Type == ClassIDType.Animator;
                    if (isMatchRegex && isFilteredType && exportable)
                    {
                        assets.Add(asset);
                    }
                }
            }
            foreach ((var pptr, var asset) in animators)
            {
                if (pptr.TryGet<GameObject>(out var gameObject) && (nameFilters.IsNullOrEmpty() || nameFilters.Any(x => x.IsMatch(gameObject.m_Name))) && (typeFilters.IsNullOrEmpty() || typeFilters.Contains(asset.Type)))
                {
                    asset.Name = gameObject.m_Name;
                }
                else
                {
                    assets.Remove(asset);
                }

            }
            foreach ((var pptr, var name) in mihoyoBinDataNames)
            {
                if (pptr.TryGet<MiHoYoBinData>(out var miHoYoBinData) && objectAssetItemDic.TryGetValue(miHoYoBinData, out var asset))
                {
                    if (int.TryParse(name, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hash))
                    {
                        asset.Name = name;
                        asset.Container = hash.ToString();
                    }
                    else asset.Name = $"BinFile #{asset.PathID}";
                }
            }
            foreach ((var pptr, var container) in containers)
            {
                if (pptr.TryGet(out var obj) && objectAssetItemDic.TryGetValue(obj, out var item))
                {
                    if (containerFilters.IsNullOrEmpty() || containerFilters.Any(x => x.IsMatch(container)))
                    {
                        item.Container = container;
                    }
                    else
                    {
                        assets.Remove(item);
                    }
                }
            }
        }

        public static string ResolveCanonicalGameDataRoot(string inputPath)
        {
            if (string.IsNullOrWhiteSpace(inputPath))
                throw new ArgumentException("Canonical input path is required.", nameof(inputPath));
            var full = Path.GetFullPath(inputPath);
            DirectoryInfo current = Directory.Exists(full) ? new DirectoryInfo(full) : File.Exists(full) ? new FileInfo(full).Directory : null;
            while (current != null && !string.Equals(current.Name, "RimWorldWin64_Data", StringComparison.OrdinalIgnoreCase))
                current = current.Parent;
            if (current == null)
                throw new ArgumentException("--canonical_map input_path must be inside RimWorldWin64_Data.", nameof(inputPath));
            FileSystemInfo input = Directory.Exists(full) ? new DirectoryInfo(full) : new FileInfo(full);
            for (var candidate = input; candidate != null; candidate = candidate is FileInfo file ? file.Directory : ((DirectoryInfo)candidate).Parent)
            {
                if (candidate.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Canonical input paths cannot traverse a reparse point.");
                if (candidate is DirectoryInfo directory && string.Equals(directory.FullName, current.FullName, StringComparison.OrdinalIgnoreCase))
                    break;
            }
            return current.FullName;
        }

        public static string[] EnumerateCanonicalInputFiles(string inputPath)
        {
            var full = Path.GetFullPath(inputPath);
            if (File.Exists(full))
                return new[] { full };
            if (!Directory.Exists(full))
                throw new DirectoryNotFoundException(full);
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false,
                MatchType = MatchType.Simple
            };
            return Directory.GetFiles(full, "*", options).OrderBy(path => path, StringComparer.Ordinal).ToArray();
        }

        public static string[] ParseAssetMap(string mapName, ExportListType mapType, ClassIDType[] typeFilter, Regex[] nameFilter, Regex[] containerFilter)
        {
            var matches = new HashSet<string>();

            switch (mapType)
            {
                case ExportListType.MessagePack:
                    {
                        using var stream = File.OpenRead(mapName);
                        var assetMap = MessagePackSerializer.Deserialize<AssetMap>(stream, MessagePackSerializerOptions.Standard.WithCompression(MessagePackCompression.Lz4BlockArray));
                        foreach(var entry in assetMap.AssetEntries)
                        {
                            var isNameMatch = nameFilter.Length == 0 || nameFilter.Any(x => x.IsMatch(entry.Name));
                            var isContainerMatch = containerFilter.Length == 0 || containerFilter.Any(x => x.IsMatch(entry.Container));
                            var isTypeMatch = typeFilter.Length == 0 || typeFilter.Any(x => x == entry.Type);
                            if (isNameMatch && isContainerMatch && isTypeMatch)
                            {
                                matches.Add(entry.Source);
                            }
                        }
                    }

                    break;
                case ExportListType.XML:
                    {
                        using var stream = File.OpenRead(mapName);
                        using var reader = XmlReader.Create(stream);
                        reader.ReadToFollowing("Assets");
                        reader.ReadToFollowing("Asset");
                        do
                        {
                            reader.ReadToFollowing("Name");
                            var name = reader.ReadInnerXml();

                            var isNameMatch = nameFilter.Length == 0 || nameFilter.Any(x => x.IsMatch(name));

                            reader.ReadToFollowing("Container");
                            var container = reader.ReadInnerXml();

                            var isContainerMatch = containerFilter.Length == 0 || containerFilter.Any(x => x.IsMatch(container));

                            reader.ReadToFollowing("Type");
                            var type = reader.ReadInnerXml();

                            var isTypeMatch = typeFilter.Length == 0 || typeFilter.Any(x => x.ToString().Equals(type, StringComparison.OrdinalIgnoreCase));

                            reader.ReadToFollowing("PathID");
                            var pathID = reader.ReadInnerXml();

                            reader.ReadToFollowing("Source");
                            var source = reader.ReadInnerXml();

                            if (isNameMatch && isContainerMatch && isTypeMatch)
                            {
                                matches.Add(source);
                            }

                            reader.ReadEndElement();
                        } while (reader.ReadToNextSibling("Asset"));
                    }

                    break;
                case ExportListType.JSON:
                    {
                        using var stream = File.OpenRead(mapName);
                        using var file = new StreamReader(stream);
                        using var reader = new JsonTextReader(file);

                        var serializer = new JsonSerializer() { Formatting = Newtonsoft.Json.Formatting.Indented };
                        serializer.Converters.Add(new StringEnumConverter());

                        var entries = serializer.Deserialize<List<AssetEntry>>(reader);
                        foreach (var entry in entries)
                        {
                            var isNameMatch = nameFilter.Length == 0 || nameFilter.Any(x => x.IsMatch(entry.Name));
                            var isContainerMatch = containerFilter.Length == 0 || containerFilter.Any(x => x.IsMatch(entry.Container));
                            var isTypeMatch = typeFilter.Length == 0 || typeFilter.Any(x => x == entry.Type);
                            if (isNameMatch && isContainerMatch && isTypeMatch)
                            {
                                matches.Add(entry.Source);
                            }
                        }
                    }

                    break;
            }

            return matches.ToArray();
        }

        private static void UpdateContainers(List<AssetEntry> assets, Game game)
        {
            if (game.Type.IsGISubGroup() && assets.Count > 0)
            {
                Logger.Info("Updating Containers...");
                foreach (var asset in assets)
                {
                    if (int.TryParse(asset.Container, out var value))
                    {
                        var last = unchecked((uint)value);
                        var name = Path.GetFileNameWithoutExtension(asset.Source);
                        if (uint.TryParse(name, out var id))
                        {
                            var path = ResourceIndex.GetContainer(id, last);
                            if (!string.IsNullOrEmpty(path))
                            {
                                asset.Container = path;
                                if (asset.Type == ClassIDType.MiHoYoBinData)
                                {
                                    asset.Name = Path.GetFileNameWithoutExtension(path);
                                }
                            }
                        }
                    }
                }
                Logger.Info("Updated !!");
            }
        }

        private static Task ExportAssetsMap(List<AssetEntry> toExportAssets, Game game, string name, string savePath, ExportListType exportListType)
        {
            return Task.Run(() =>
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo("en-US");
                Progress.Reset();
                WriteAtomically(CreateAssetMapOutputs(toExportAssets, game, name, savePath, exportListType));
                Logger.Info($"Finished buidling AssetMap with {toExportAssets.Count} assets.");
            });
        }

        private static List<(string Final, Action<string> Write)> CreateAssetMapOutputs(List<AssetEntry> toExportAssets, Game game, string name, string savePath, ExportListType exportListType)
        {
            if (exportListType.Equals(ExportListType.None))
                throw new InvalidOperationException("An AssetMap output type is required.");

            var outputRoot = GetSafeOutputRoot(savePath);
            var safeName = ValidateMapName(name);
            var outputs = new List<(string Final, Action<string> Write)>();
                if (exportListType.HasFlag(ExportListType.XML))
                {
                    var final = CombineOutput(outputRoot, $"{safeName}.xml");
                    outputs.Add((final, temporary =>
                    {
                        var xmlSettings = new XmlWriterSettings() { Indent = true };
                        using var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        using var writer = XmlWriter.Create(stream, xmlSettings);
                        writer.WriteStartDocument();
                        writer.WriteStartElement("Assets");
                        writer.WriteAttributeString("filename", Path.GetFileName(final));
                        writer.WriteAttributeString("createdAt", DateTime.UtcNow.ToString("s"));
                        foreach (var asset in toExportAssets)
                        {
                            writer.WriteStartElement("Asset");
                            writer.WriteElementString("Name", asset.Name);
                            writer.WriteElementString("Container", asset.Container);
                            writer.WriteStartElement("Type");
                            writer.WriteAttributeString("id", ((int)asset.Type).ToString());
                            writer.WriteValue(asset.Type.ToString());
                            writer.WriteEndElement();
                            writer.WriteElementString("PathID", asset.PathID.ToString());
                            writer.WriteElementString("Source", asset.Source);
                            writer.WriteEndElement();
                        }
                        writer.WriteEndElement();
                        writer.WriteEndDocument();
                        writer.Flush();
                        stream.Flush(true);
                    }));
                }
                if (exportListType.HasFlag(ExportListType.JSON))
                {
                    outputs.Add((CombineOutput(outputRoot, $"{safeName}.json"), temporary =>
                    {
                        using var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        using var file = new StreamWriter(stream, new UTF8Encoding(false), 1024, true);
                        var serializer = new JsonSerializer() { Formatting = Newtonsoft.Json.Formatting.Indented };
                        serializer.Converters.Add(new StringEnumConverter());
                        serializer.Serialize(file, toExportAssets);
                        file.Flush();
                        stream.Flush(true);
                    }));
                }
                if (exportListType.HasFlag(ExportListType.MessagePack))
                {
                    outputs.Add((CombineOutput(outputRoot, $"{safeName}.map"), temporary =>
                    {
                        using var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        var assetMap = new AssetMap
                        {
                            GameType = game.Type,
                            AssetEntries = toExportAssets
                        };
                        MessagePackSerializer.Serialize(file, assetMap, MessagePackSerializerOptions.Standard.WithCompression(MessagePackCompression.Lz4BlockArray));
                        file.Flush(true);
                    }));
                }

            return outputs;
        }

        internal static void WriteAtomically(List<(string Final, Action<string> Write)> outputs, Action<string, string> move = null)
        {
            if (outputs == null || outputs.Count == 0)
                throw new InvalidOperationException("At least one output is required.");
            if (outputs.Select(output => output.Final).Distinct(StringComparer.OrdinalIgnoreCase).Count() != outputs.Count)
                throw new InvalidOperationException("Atomic output targets must be unique.");
            if (outputs.Any(output => File.Exists(output.Final) || Directory.Exists(output.Final)))
                throw new IOException("AssetMap output already exists.");

            var temporary = new List<string>();
            var committed = new List<string>();
            try
            {
                foreach (var output in outputs)
                {
                    var temp = Path.Combine(Path.GetDirectoryName(output.Final), $".{Path.GetFileName(output.Final)}.{Guid.NewGuid():N}.tmp");
                    temporary.Add(temp);
                    output.Write(temp);
                }
                foreach (var output in outputs)
                {
                    var temp = temporary[outputs.IndexOf(output)];
                    (move ?? File.Move)(temp, output.Final);
                    committed.Add(output.Final);
                }
            }
            catch
            {
                foreach (var final in committed)
                    if (File.Exists(final)) File.Delete(final);
                throw;
            }
            finally
            {
                foreach (var temp in temporary)
                    if (File.Exists(temp)) File.Delete(temp);
            }
        }

        private static (string Final, Action<string> Write) CreateCabMapOutput(string mapName)
        {
            var root = GetSafeOutputRoot(MapName);
            var final = CombineOutput(root, $"{ValidateMapName(mapName)}.bin");
            var ordered = CABMap.OrderBy(pair => pair.Key).ToArray();
            return (final, temporary =>
            {
                using var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
                writer.Write(BaseFolder);
                writer.Write(ordered.Length);
                foreach (var kv in ordered)
                {
                    writer.Write(kv.Key);
                    writer.Write(kv.Value.Path);
                    writer.Write(kv.Value.Offset);
                    writer.Write(kv.Value.Dependencies.Count);
                    foreach (var cab in kv.Value.Dependencies)
                        writer.Write(cab);
                }
                writer.Flush();
                stream.Flush(true);
            });
        }

        public static string ValidateMapName(string mapName)
        {
            if (string.IsNullOrWhiteSpace(mapName) || mapName is "." or ".." || Path.IsPathRooted(mapName)
                || mapName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || mapName.Contains(Path.DirectorySeparatorChar) || mapName.Contains(Path.AltDirectorySeparatorChar)
                || !string.Equals(mapName, Path.GetFileName(mapName), StringComparison.Ordinal))
                throw new ArgumentException("Map name must be a single safe file name.", nameof(mapName));
            return mapName;
        }

        private static string GetSafeOutputRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root))
                throw new ArgumentException("Output root is required.", nameof(root));
            var full = Path.GetFullPath(root);
            Directory.CreateDirectory(full);
            return full;
        }

        private static string CombineOutput(string root, string fileName)
        {
            var candidate = Path.GetFullPath(Path.Combine(root, fileName));
            var prefix = root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? root : root + Path.DirectorySeparatorChar;
            if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Map output escapes its configured root.");
            return candidate;
        }

        public static async Task<AssetMapBuildResult> BuildBoth(string[] files, string mapName, string baseFolder, Game game, string savePath, ExportListType exportListType, ClassIDType[] typeFilters = null, Regex[] nameFilters = null, Regex[] containerFilters = null)
        {
            Logger.Info($"Building Both...");
            CABMap.Clear();
            Progress.Reset();
            var collision = 0;
            BaseFolder = baseFolder;
            assetsManager.Game = game;
            var assets = new List<AssetEntry>();
            var statistics = LoadFiles(files, file =>
            {
                BuildCABMap(file, ref collision);
                BuildAssetMap(file, assets, typeFilters, nameFilters, containerFilters);
            });

            UpdateContainers(assets, game);
            var outputs = CreateAssetMapOutputs(assets, game, mapName, savePath, exportListType);
            outputs.Add(CreateCabMapOutput(mapName));
            await Task.Run(() => WriteAtomically(outputs));
            Logger.Info($"Map build successfully !! {collision} collisions found");
            return new AssetMapBuildResult(statistics, assets.Count);
        }
    }
}
