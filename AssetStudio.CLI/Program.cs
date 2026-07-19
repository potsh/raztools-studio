using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AssetStudio.CLI.Properties;
using Newtonsoft.Json;
using static AssetStudio.CLI.Studio;

namespace AssetStudio.CLI 
{
    public class Program
    {
        public static Task<int> Main(string[] args) => CommandLine.Init(args);

        public static async Task<int> Run(Options o)
        {
            try
            {
                if (!IsSupportedMapOperation(o.MapOp))
                    throw new ArgumentException("Unsupported or conflicting --map_op combination.");
                if (o.CanonicalMap && o.MapOp != MapOpType.AssetMap)
                    throw new ArgumentException("--canonical_map requires --map_op AssetMap.");
                AssetsHelper.ValidateMapName(o.MapName);
                var writesMap = o.MapOp is MapOpType.AssetMap or MapOpType.Both or MapOpType.All;
                var canonicalRoot = o.CanonicalMap ? AssetsHelper.ResolveCanonicalGameDataRoot(o.Input.FullName) : null;
                if (writesMap && o.Completion == null)
                    throw new ArgumentException("--completion is required when building an AssetMap.");
                if (writesMap && (File.Exists(o.Completion.FullName) || Directory.Exists(o.Completion.FullName)))
                    throw new IOException("Completion output already exists.");
                if (o.CanonicalMap)
                {
                    EnsureOutsideCanonicalInput(canonicalRoot, o.Output.FullName, nameof(o.Output));
                    EnsureOutsideCanonicalInput(canonicalRoot, o.Completion.FullName, nameof(o.Completion));
                }

                var game = GameManager.GetGame(o.GameName);

                if (game == null)
                {
                    Console.WriteLine("Invalid Game !!");
                    Console.WriteLine(GameManager.SupportedGames());
                    return 2;
                }

                if (game.Type.IsUnityCN())
                {
                    if (!UnityCNManager.TryGetEntry(o.KeyIndex, out var unityCN))
                    {
                        Console.WriteLine("Invalid key index !!");
                        Console.WriteLine($"Available Options: \n{UnityCNManager.ToString()}");
                        return 2;
                    }

                    UnityCN.SetKey(unityCN);
                    Logger.Info($"[UnityCN] Selected Key is {unityCN}");
                }

                Studio.Game = game;
                Logger.Default = new ConsoleLogger();
                Logger.Flags = o.LoggerFlags.Aggregate((e, x) => e |= x);
                Logger.FileLogging = Settings.Default.enableFileLogging;
                AssetsHelper.Minimal = Settings.Default.minimalAssetMap;
                AssetsHelper.SetUnityVersion(o.UnityVersion);

                TypeFlags.SetTypes(JsonConvert.DeserializeObject<Dictionary<ClassIDType, (bool, bool)>>(Settings.Default.types));

                var classTypeFilter = Array.Empty<ClassIDType>();
                if (!o.TypeFilter.IsNullOrEmpty())
                {
                    var classTypeFilterList = new List<ClassIDType>();
                    for (int i = 0; i < o.TypeFilter.Length; i++)
                    {
                        var typeStr = o.TypeFilter[i];
                        var type = ClassIDType.UnknownType;
                        var flag = TypeFlag.Both;
                    
                        try
                        {
                            if (typeStr.Contains(':'))
                            {
                                var param = typeStr.Split(':');
                    
                                flag = (TypeFlag)Enum.Parse(typeof(TypeFlag), param[1]);
                    
                                typeStr = param[0];
                            }
                    
                            type = (ClassIDType)Enum.Parse(typeof(ClassIDType), typeStr);
                    
                            TypeFlags.SetType(type, flag.HasFlag(TypeFlag.Parse), flag.HasFlag(TypeFlag.Export));
                    
                            classTypeFilterList.Add(type);
                        }
                        catch(Exception e)
                        {
                            throw new ArgumentException($"{typeStr} has invalid format.", e);
                        }
                    }

                    classTypeFilter = classTypeFilterList.ToArray();

                    if (ClassIDType.GameObject.CanExport() || ClassIDType.Animator.CanExport())
                    {
                        TypeFlags.SetType(ClassIDType.Texture2D, true, false);
                        if (Settings.Default.exportMaterials)
                        {
                            TypeFlags.SetType(ClassIDType.Material, true, false);
                        }
                        if (ClassIDType.GameObject.CanExport())
                        {
                            TypeFlags.SetType(ClassIDType.Animator, true, false);
                        }
                        else if(ClassIDType.Animator.CanExport())
                        {
                            TypeFlags.SetType(ClassIDType.GameObject, true, false);
                        }
                    }
                }

                if (o.GroupAssetsType == AssetGroupOption.ByContainer)
                {
                    TypeFlags.SetType(ClassIDType.AssetBundle, true, false);
                }

                assetsManager.Silent = o.Silent;
                assetsManager.ThrowOnError = writesMap;
                assetsManager.Game = game;
                assetsManager.SpecifyUnityVersion = o.UnityVersion;
                o.Output.Create();

                if (o.Key != default)
                {
                    MiHoYoBinData.Encrypted = true;
                    MiHoYoBinData.Key = o.Key;
                }

                if (o.AIFile != null && game.Type.IsGISubGroup())
                {
                    ResourceIndex.FromFile(o.AIFile.FullName);
                }

                if (o.DummyDllFolder != null)
                {
                    assemblyLoader.Load(o.DummyDllFolder.FullName);
                }

                Logger.Info("Scanning for files...");
                var files = o.CanonicalMap
                    ? AssetsHelper.EnumerateCanonicalInputFiles(o.Input.FullName)
                    : o.Input.Attributes.HasFlag(FileAttributes.Directory) ? Directory.GetFiles(o.Input.FullName, "*.*", SearchOption.AllDirectories).OrderBy(x => x.Length).ToArray() : new string[] { o.Input.FullName };
                Logger.Info($"Found {files.Length} files");

                AssetsHelper.AssetMapBuildResult mapResult = null;

                if (o.MapOp.HasFlag(MapOpType.CABMap))
                {
                    if (o.MapOp.HasFlag(MapOpType.Load))
                    {
                        AssetsHelper.BuildCABMap(files, o.MapName, o.Input.FullName, game);
                    }
                    else
                    {
                        if (!AssetsHelper.LoadCABMapInternal(o.MapName))
                            throw new InvalidDataException("Unable to load CABMap.");
                        assetsManager.ResolveDependencies = true;
                    }
                }
                if (o.MapOp.HasFlag(MapOpType.AssetMap))
                {
                    if (o.MapOp.HasFlag(MapOpType.Load))
                    {
                        files = AssetsHelper.ParseAssetMap(o.MapName, o.MapType, classTypeFilter, o.NameFilter, o.ContainerFilter);
                    }
                    else
                    {
                        mapResult = o.CanonicalMap
                            ? await AssetsHelper.BuildCanonicalAssetMap(files, o.MapName, canonicalRoot, game, o.Output.FullName)
                            : await AssetsHelper.BuildAssetMap(files, o.MapName, game, o.Output.FullName, o.MapType, classTypeFilter, o.NameFilter, o.ContainerFilter);
                    }
                }
                if (o.MapOp.HasFlag(MapOpType.Both))
                {
                    mapResult = await AssetsHelper.BuildBoth(files, o.MapName, o.Input.FullName, game, o.Output.FullName, o.MapType, classTypeFilter, o.NameFilter, o.ContainerFilter);
                }
                if (o.MapOp.Equals(MapOpType.None) || o.MapOp.HasFlag(MapOpType.Load))
                {
                    var i = 0;

                    var path = Path.GetDirectoryName(Path.GetFullPath(files[0]));
                    ImportHelper.MergeSplitAssets(path);
                    var toReadFile = ImportHelper.ProcessingSplitFiles(files.ToList());

                    var fileList = new List<string>(toReadFile);
                    foreach (var file in fileList)
                    {
                        assetsManager.LoadFiles(file);
                        if (assetsManager.assetsFileList.Count > 0)
                        {
                            BuildAssetData(classTypeFilter, o.NameFilter, o.ContainerFilter, ref i);
                            ExportAssets(o.Output.FullName, exportableAssets, o.GroupAssetsType, o.AssetExportType, writesMap);
                        }
                        exportableAssets.Clear();
                        assetsManager.Clear();
                    }
                }
                if (writesMap)
                    await AssetMapCompletion.WriteAsync(o.Completion.FullName, GetCompletionOperation(o.MapOp, o.CanonicalMap), mapResult);
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                return 1;
            }
            return 0;
        }

        private static bool IsSupportedMapOperation(MapOpType mapOp) => mapOp is MapOpType.None or MapOpType.Load or MapOpType.CABMap or (MapOpType.CABMap | MapOpType.Load) or MapOpType.AssetMap or (MapOpType.AssetMap | MapOpType.Load) or MapOpType.Both or MapOpType.All;

        internal static void EnsureOutsideCanonicalInput(string canonicalRoot, string candidate, string parameterName)
        {
            var root = Path.GetFullPath(canonicalRoot);
            var full = Path.GetFullPath(candidate);
            var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase) || full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Canonical outputs must be outside RimWorldWin64_Data.", parameterName);
            var existing = full;
            while (!File.Exists(existing) && !Directory.Exists(existing))
            {
                existing = Path.GetDirectoryName(existing);
                if (existing == null)
                    throw new ArgumentException("Canonical output has no existing filesystem ancestor.", parameterName);
            }
            FileSystemInfo current = File.Exists(existing) ? new FileInfo(existing) : new DirectoryInfo(existing);
            while (current != null)
            {
                if (current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Canonical output paths cannot traverse a reparse point.");
                current = current is FileInfo file ? file.Directory : ((DirectoryInfo)current).Parent;
            }
        }

        internal static string GetCompletionOperation(MapOpType mapOp, bool canonicalMap = false) => (mapOp, canonicalMap) switch
        {
            (MapOpType.AssetMap, true) => "canonical-map",
            (MapOpType.AssetMap, false) => "asset-map",
            (MapOpType.Both, false) => "both",
            (MapOpType.All, false) => "all",
            _ => throw new ArgumentOutOfRangeException(nameof(mapOp), mapOp, "Map operation does not produce this completion record.")
        };
    }
}
