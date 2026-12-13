using System.Diagnostics;
using System.IO.Compression;
using Avalonia;
using Avalonia.Svg.Skia;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Exceptions;
using Serilog.Formatting.Json;
using ShinRyuModManager.Config;
using ShinRyuModManager.Config.Models;
using ShinRyuModManager.Extensions;
using ShinRyuModManager.Helpers;
using ShinRyuModManager.ModLoadOrder;
using ShinRyuModManager.ModLoadOrder.Mods;
using ShinRyuModManager.ModLoadOrder.Mods.Serialization;
using ShinRyuModManager.Sinks;
using ShinRyuModManager.UserInterface;
using Utils;
using Constants = Utils.Constants;

namespace ShinRyuModManager;

public static class Program
{
    private static bool _cpkRepackingEnabled = true;
    private static bool _isSilent;
    
    // Mod List file information
    public static byte CurrentModListVersion => 2;
    
    public static Profile ActiveProfile { get; set; } = Profile.Profile1;
    
    public static bool IsRebuildMloSupported { get; private set; } = true;
    public static LoggingLevelSwitch LogLevelSwitch { get; private set; } = new();
    public static List<LibMeta> LibraryMetaCache { get; set; } = [];
    
    [STAThread]
    private static void Main(string[] args)
    {
        Directory.CreateDirectory(Constants.LOGS_BASE_PATH);
        
        var defaultLogsPath = Path.Combine(Constants.LOGS_BASE_PATH, "srmm_logs.log");
        var errorLogsPath = Path.Combine(Constants.LOGS_BASE_PATH, "srmm_errors.log");
        
        // Create global logger
        var loggerConfig = new LoggerConfiguration()
                           .MinimumLevel.ControlledBy(LogLevelSwitch)
                           .Enrich.WithExceptionDetails()
                           // Log to SRMM logs file
                           .WriteTo.Logger(l => l
                                                .Filter.ByIncludingOnly(e => e.Exception == null)
                                                .WriteTo.Async(a => a.File(defaultLogsPath, rollingInterval: RollingInterval.Day))
                                                .WriteTo.Async(a => a.Console()))
                           // Log exceptions separately
                           .WriteTo.Logger(l => l
                                                .Filter.ByIncludingOnly(e => e.Exception != null)
                                                .WriteTo.Async(a => a.File(new JsonFormatter(renderMessage: true), errorLogsPath, rollingInterval: RollingInterval.Day)));
        
        // Don't log to memory for CLI mode
        if (args.Length == 0)
        {
            // Log in memory for built-in console
            loggerConfig.WriteTo.Async(a => a.Sink(InMemoryLogSink.Instance));
        }
        
        Log.Logger = loggerConfig.CreateLogger();
        
        ConfigManager.Load();
        
        ApplyConfig(ConfigManager.Current);
        
        ConfigManager.Changed += ApplyConfig;
        
#if LINUX_SLIM || DEBUG
        // Slim versions of Linux need to have .NET 10 installed to run, and Proton/Wine makes that
        // annoying to find to get this working. Temporarily disabled.
        ConfigManager.Update(x => x.Overrides.RebuildMlo = false);
        
        IsRebuildMloSupported = false;
#endif
        
        HandleLoader();
        
        // Check if there are any args, if so, run in CLI mode
        // Unfortunately, no one way to detect left Ctrl while being cross-platform
        if (args.Length == 0)
        {
            Log.Information("Shin Ryu Mod Manager GUI Application Start");
            
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        else
        {
            Log.Information("Shin Ryu Mod Manager CLI Mode Start");
            
            MainCli(args).GetAwaiter().GetResult();
        }
    }
    
    private static AppBuilder BuildAvaloniaApp()
    {
        GC.KeepAlive(typeof(SvgImageExtension).Assembly);
        GC.KeepAlive(typeof(Svg.Skia.SKSvg).Assembly);
        
        return AppBuilder.Configure<App>()
                         .UsePlatformDetect()
                         .WithInterFont()
                         .LogToTrace();
    }
    
    private static async Task MainCli(string[] args)
    {
        Log.Information("Shin Ryu Mod Manager v{Version}", AssemblyVersion.GetVersion());
        
        HandleLoader();
        
        // Parse arguments
        var list = new List<string>(args);
        
        if (list.Contains("-h") || list.Contains("--help"))
        {
            Log.Information("""
                            Usage: run without arguments to generate mod load order.
                              -s, --silent     removes prompts.
                              -h, --help       show this message and exit.
                              -r, --run        run the game after the program finishes.
                              --list-mods      list mods in load order (lowest priority first) and exit.
                              --order <mods>   set load order, lowest priority first, as a
                                               pipe-separated list: --order "Base Mod|Head Pack".
                                               Mods not named keep their relative order after
                                               the named mods. Saved to ModList.ml.
                              --priority <mod> move one mod to highest priority. Saved to ModList.ml.
                              --no-generate    save/list only; do not generate the MLO.
                            """);
            
            return;
        }
        
        if (list.Contains("-s") || list.Contains("--silent"))
        {
            _isSilent = true;
        }
        
        var mods = PreRun();
        var orderChanged = false;
        
        if (TryGetOptionValue(list, "--order", out var orderValue))
        {
            if (!TryApplyOrder(mods, orderValue))
            {
                await Log.CloseAndFlushAsync();
                return;
            }
            
            orderChanged = true;
        }
        
        if (TryGetOptionValue(list, "--priority", out var priorityMod))
        {
            if (!TryMoveToHighestPriority(mods, priorityMod))
            {
                await Log.CloseAndFlushAsync();
                return;
            }
            
            orderChanged = true;
        }
        
        if (orderChanged)
        {
            SaveModList(mods);
            Log.Information("Saved mod load order to {ModList}.", Constants.MOD_LIST);
        }
        
        if (list.Contains("--list-mods"))
        {
            PrintModOrder(mods);
            
            // --list-mods is an inspection command; combine it with
            // --order/--priority to save a new order without generating.
            await Log.CloseAndFlushAsync();
            return;
        }
        
        if (!list.Contains("--no-generate"))
        {
            RunGeneration(mods.Where(x => x.Enabled).ToList());
        }
        
        PostRun();
        
        await Log.CloseAndFlushAsync();
        
        if (list.Contains("-r") || list.Contains("--run"))
        {
            var gameLaunchPath = GamePath.GetGameLaunchPath();
            
            if (!string.IsNullOrEmpty(gameLaunchPath))
            {
                if (OperatingSystem.IsWindows())
                {
                    Process.Start(new ProcessStartInfo(gameLaunchPath)
                    {
                        UseShellExecute = true
                    });
                }
                else if (OperatingSystem.IsLinux())
                {
                    Process.Start("xdg-open", gameLaunchPath);
                }
            }
            else
            {
                Log.Error("The game can't be launched. Please launch manually.");
            }
        }
    }
    
    private static bool TryGetOptionValue(List<string> args, string option, out string value)
    {
        value = string.Empty;
        
        var index = args.IndexOf(option);
        
        if (index < 0)
            return false;
        
        if (index + 1 >= args.Count || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            Log.Error("Option {Option} requires a value.", option);
            value = null;
            return true;
        }
        
        value = args[index + 1];
        return true;
    }
    
    private static ModInfo FindMod(List<ModInfo> mods, string name)
    {
        return mods.FirstOrDefault(x =>
            string.Equals(x.Name, name, StringComparison.InvariantCultureIgnoreCase));
    }
    
    private static bool TryApplyOrder(List<ModInfo> mods, string orderValue)
    {
        if (string.IsNullOrWhiteSpace(orderValue))
            return false;
        
        var ordered = new List<ModInfo>();
        
        foreach (var name in orderValue.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var mod = FindMod(mods, name);
            
            if (mod == null)
            {
                Log.Error("Unknown mod in --order: {ModName}. Run --list-mods to see installed mods.", name);
                return false;
            }
            
            if (!ordered.Contains(mod))
                ordered.Add(mod);
        }
        
        // Mods the user did not name keep their relative order and are
        // appended after the named mods (higher priority).
        ordered.AddRange(mods.Where(x => !ordered.Contains(x)));
        
        mods.Clear();
        mods.AddRange(ordered);
        return true;
    }
    
    private static bool TryMoveToHighestPriority(List<ModInfo> mods, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        
        var mod = FindMod(mods, name);
        
        if (mod == null)
        {
            Log.Error("Unknown mod in --priority: {ModName}. Run --list-mods to see installed mods.", name);
            return false;
        }
        
        // The last mod in the list has the highest priority; Generator
        // processes the list in reverse so its files win shared paths.
        mods.Remove(mod);
        mods.Add(mod);
        return true;
    }
    
    private static void PrintModOrder(List<ModInfo> mods)
    {
        Log.Information("Mod load order (lowest priority first, highest priority last):");
        
        for (var i = 0; i < mods.Count; i++)
        {
            Log.Information("    {Index}. [{State}] {ModName}", i + 1,
                mods[i].Enabled ? "enabled" : "disabled", mods[i].Name);
        }
    }
    
    private static void ApplyConfig(ParlessConfig config)
    {
        if (config.ModManager.ShowWarnings)
        {
            // Deprecated
        }
        
        if (config.ModManager.Verbose)
        {
            LogLevelSwitch.MinimumLevel = LogEventLevel.Verbose;
        }
    }
    
    internal static List<ModInfo> PreRun(Profile? profile = null)
    {
        if (GamePath.CurrentGame != Game.Unsupported)
        {
            Directory.CreateDirectory(GamePath.MODS);
            Directory.CreateDirectory(GamePath.LIBRARIES);
        }
        
        Log.Information("Active Profile: {Profile}", profile?.GetDescription() ?? ActiveProfile.GetDescription());
        
        // Check if we should try importing the old load order file
        if (GamePath.CurrentGame is Game.Judgment or Game.LostJudgment or Game.LikeADragonPirates
            && ConfigManager.Current.Overrides.RebuildMlo)
        {
            // Disable RebuildMLO when using an external mod manager
            Log.Warning("Game specific patch: Disabling RebuildMLO for some games when using an external mod manager...");
            
            ConfigManager.Update(x => x.Overrides.RebuildMlo = false);
        }
        
        var mods = new List<ModInfo>();
        
        if (ShouldBeExternalOnly())
        {
            // Only load the files inside the external mods path, and ignore the load order in the txt
            mods.Add(new ModInfo(Constants.EXTERNAL_MODS, 0));
        }
        else
        {
            if (File.Exists(Constants.TXT_OLD))
            {
                mods.AddRange(ModListSerializer.Read(Constants.TXT_OLD, profile));
                
                File.Move(Constants.TXT_OLD, $"{Constants.TXT_OLD}.bak", true);
            }
            else if (File.Exists(Constants.TXT))
            {
                mods.AddRange(ModListSerializer.Read(Constants.TXT, profile));
                
                File.Move(Constants.TXT, $"{Constants.TXT}.bak", true);
            }
            else if (File.Exists(Constants.MOD_LIST))
            {
                mods.AddRange(ModListSerializer.Read(Constants.MOD_LIST, profile));
            }
            else
            {
                Log.Information("{ModList} was not found. Will load all existing mods.\n", Constants.MOD_LIST);
            }
            
            if (Directory.Exists(GamePath.ModsPath))
            {
                // Add all scanned mods that have not been added to the load order yet
                Log.Information("Scanning for mods...");
                
                foreach (var newMod in ScanMods().Where(newMod => !mods.Contains(newMod)))
                {
                    mods.Add(newMod);
                }
                
                Log.Information("Found {ModsCount} mods.", mods.Count);
            }
            
            Log.Information("Enabled Mods:");
            
            foreach (var mod in mods.Where(x => x.Enabled))
            {
                Log.Information("    {ModName}", mod.Name);
            }
        }
        
        if (!GamePath.IsXbox(Path.Combine(GamePath.FullGamePath)) || !ConfigManager.Current.Overrides.RebuildMlo)
            return mods;
        
        Log.Warning("Game specific patch: Disabling RebuildMLO for Xbox games...");
        
        ConfigManager.Update(x => x.Overrides.RebuildMlo = false);
        
        return mods;
    }
    
    internal static void RunGeneration(List<ModInfo> mods)
    {
        if (File.Exists(Constants.MLO))
        {
            Log.Information("Removing old MLO...");
            
            // Remove existing MLO file to avoid it being used if a new MLO won't be generated
            File.Delete(Constants.MLO);
        }
        
        // Remove previously repacked pars, to avoid unwanted side effects
        ParRepacker.RemoveOldRepackedPars();
        
        if (GamePath.CurrentGame == Game.Unsupported)
        {
            Log.Warning("Aborting: No supported game was found in this directory");
            
            return;
        }
        
        var looseFilesEnabled = ConfigManager.Current.Overrides.LooseFilesEnabled;
        
        if (!mods.IsNullOrEmpty() || looseFilesEnabled)
        {
            // Create Parless mod as highest priority
            var parlessEntry = mods.FirstOrDefault(x => string.Equals(x.Name, "Parless", StringComparison.InvariantCultureIgnoreCase));
            
            if (parlessEntry != null)
            {
                mods.Remove(parlessEntry);
                mods.Insert(0, parlessEntry);
            }
            else
            {
                mods.Insert(0, new ModInfo("Parless", 0));
            }
            
            Directory.CreateDirectory(Constants.PARLESS_MODS_PATH);
            
            Log.Information("Generating MLO...");
            
            var sw = Stopwatch.StartNew();
            
            var result = Generator.GenerateModLoadOrder(mods, looseFilesEnabled, _cpkRepackingEnabled);
            
            if (GameModel.SupportsUBIK(GamePath.CurrentGame))
            {
                GameModel.DoUBIKProcedure(result);
            }
            
            switch (GamePath.CurrentGame)
            {
                case Game.Yakuza5:
                    GameModel.DoY5HActProcedure(result);
                    
                    break;
                
                case Game.Yakuza0:
                case Game.YakuzaKiwami:
                    GameModel.DoOEHActProcedure(result);
                    
                    break;
                
                case Game.Yakuza0_DC:
                case Game.YakuzaKiwami_R:
                    GameModel.DoOEHActProcedure(result);
                    GameModel.DoY0DCLegacyModsUpgrade(result);
                    
                    break;
                
                case Game.YakuzaKiwami2:
                    GameModel.DoDEHActProcedure(result, "lexus2");
                    
                    break;
                
                case Game.YakuzaKiwami2_R:
                    GameModel.DoDEHActProcedure(result, "lexus2");
                    GameModel.DoYK2RemasterLegacyDBUpgrade(result);
                    
                    break;
                
                case Game.Judgment:
                    GameModel.DoDEHActProcedure(result, "judge");
                    
                    break;
                
                case Game.YakuzaLikeADragon:
                    GameModel.DoDEHActProcedure(result, "yazawa");
                    
                    break;
                
                case Game.LikeADragonGaiden:
                    GameModel.DoDEHActProcedure(result, "aston");
                    
                    break;
                
                case Game.LostJudgment:
                    GameModel.DoDEHActProcedure(result, "coyote");
                    
                    break;
                
                case Game.LikeADragon8:
                    GameModel.DoDEHActProcedure(result, "elvis");
                    
                    break;
                
                case Game.LikeADragonPirates:
                    GameModel.DoDEHActProcedure(result, "spr");
                    
                    break;
                
                case Game.YakuzaKiwami3:
                    GameModel.DoYK3HActProcedure(result, "bis");
                    GameModel.DoTalkProcedureYK3(result, "bis");
                    
                    break;
            }
            
            sw.Stop();
            Log.Information("MLO Generation took: {ElapsedTotalSeconds} seconds", sw.Elapsed.TotalSeconds);
        }
    }
    
    private static void PostRun()
    {
        // Check if the ASI loader is not in the directory (possibly due to incorrect zip extraction)
        if (MissingDll())
        {
            Log.Warning("Warning: Neither \"{VersionDll}\", \"{DinputDll}\" or \"{WinmmDll}\" is present in this directory. Shin Ryu Mod Manager will NOT function properly without these files.",
                Constants.VERSIONDLL, Constants.DINPUT8DLL, Constants.WINMMDLL);
        }
        
        // Check if the ASI is not in the directory
        if (MissingAsi())
        {
            Log.Warning("Warning: \"{Asi}\" is missing from this directory. Shin Ryu Mod Manager will NOT function properly without this file", Constants.ASI);
        }
        
        if (!_isSilent)
        {
            Log.Information("Program finished. Press any key to exit...");
            Console.ReadKey();
        }
    }
    
    internal static bool ShouldBeExternalOnly()
    {
        return ConfigManager.Current.ModManager.LoadExternalModsOnly
            && Directory.Exists(GamePath.ExternalModsPath);
    }
    
    private static void HandleLoader()
    {
        if (!File.Exists(Constants.VERSIONDLL))
            return;
        
        if (GamePath.CurrentGame > Game.Yakuza6)
            return;
        
        if (!File.Exists(Constants.DINPUT8DLL))
            File.Move(Constants.VERSIONDLL, Constants.DINPUT8DLL);
    }
    
    private static List<ModInfo> ScanMods(ProfileMask activeProfiles = ProfileMask.All)
    {
        var mods = new List<ModInfo>();
        
        // Sort explicitly: directory enumeration order is filesystem
        // dependent, and list position decides priority for mods that
        // have not been saved to ModList.ml yet.
        foreach (var dir in Directory.EnumerateDirectories(GamePath.ModsPath)
                     .OrderBy(x => Path.GetFileName(x.TrimEnd(Path.DirectorySeparatorChar)),
                         StringComparer.InvariantCultureIgnoreCase))
        {
            var modPath = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar));
            
            if (string.Equals(modPath, "Parless") || string.Equals(modPath, Constants.EXTERNAL_MODS))
                continue;
            
            var entry = new ModInfo(modPath, activeProfiles);
            
            if (mods.Contains(entry))
                continue;
            
            mods.Add(entry);
        }
        
        return mods;
    }
    
    internal static bool MissingDll()
    {
        return !File.Exists(Constants.VERSIONDLL) && !File.Exists(Constants.DINPUT8DLL) && !File.Exists(Constants.WINMMDLL);
    }
    
    internal static bool MissingAsi()
    {
        return !File.Exists(Constants.ASI);
    }
    
    internal static void SaveModList(List<ModInfo> mods)
    {
        ModListSerializer.Write(Constants.MOD_LIST, mods);
    }
    
    public static string[] GetModDependencies(string mod)
    {
        var modDir = GamePath.GetModDirectory(mod);
        var metaFile = Path.Combine(modDir, "mod-meta.yaml");
        
        if (!Directory.Exists(modDir) || !File.Exists(metaFile))
            return [];
        
        var meta = YamlHelpers.DeserializeYamlFromPath<ModMeta>(metaFile);
        
        if (meta == null || string.IsNullOrEmpty(meta.Dependencies))
            return [];
        
        return meta.Dependencies.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
    
    //Read cached data at startup if it exists
    public static void ReadCachedLocalLibraryData()
    {
        var path = GamePath.LocalLibrariesPath;
        
        if (!File.Exists(path))
            return;
        
        LibMeta.ReadLibMetaManifest(File.ReadAllText(path));
    }
    
    public static LibMeta GetLibMeta(string guid)
    {
        return LibraryMetaCache.FirstOrDefault(x => x.GUID.ToString() == guid);
    }
    
    public static bool DoesLibraryExist(string guid)
    {
        var libDir = GamePath.GetLibraryPath(guid);
        
        return Directory.Exists(libDir);
    }
    
    public static bool IsLibraryEnabled(string guid)
    {
        if (!DoesLibraryExist(guid))
            return false;
        
        return !File.Exists(Path.Combine(GamePath.GetLibraryPath(guid), ".disabled"));
    }
    
    public static string GetLibraryName(string guid)
    {
        var metaData = GetLibMeta(guid);
        
        if (metaData != null)
            return metaData.Name;
        
        var path = Path.Combine(GamePath.GetLibraryPath(guid), Constants.LIBRARIES_LIBMETA_FILE_NAME);
        
        if (!File.Exists(path))
            return guid;
        
        var yamlString = File.ReadAllText(path);
        var meta = LibMeta.ReadLibMeta(yamlString);
        
        return meta.Name;
    }
    
    public static async Task InstallLibraryAsync(string guid)
    {
        var metaFile = GetLibMeta(guid);
        
        if (metaFile == null || string.IsNullOrEmpty(metaFile.Download))
            return;
        
        var packagePath = await DownloadLibraryPackageAsync($"{guid}.zip", metaFile);
        
        var destDir = Path.Combine(GamePath.LibrariesPath, metaFile.GUID.ToString());
        
        if (Directory.Exists(destDir))
            Directory.Delete(destDir, true);
        
        Directory.CreateDirectory(destDir);
        
        await ZipFile.ExtractToDirectoryAsync(packagePath, destDir, true);
    }
    
    private static async Task<string> DownloadLibraryPackageAsync(string fileName, LibMeta meta)
    {
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Constants.TEMP_DIRECTORY_NAME));
        
        try
        {
            var path = Path.Combine(Path.GetTempPath(), Constants.TEMP_DIRECTORY_NAME, fileName);
            
            await using var stream = await Utils.Client.GetStreamAsync(meta.Download);
            await using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
            
            await stream.CopyToAsync(fs);
            await fs.FlushAsync();
            
            return path;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to download library!");
            
            return string.Empty;
        }
    }
    
    public static async Task InstallAllModDependenciesAsync(IEnumerable<ModInfo> mods)
    {
        try
        {
            await LibMeta.FetchAsync();
        }
        catch
        {
            // ignored
        }
        
        foreach (var mod in mods.Where(x => x.Enabled))
        {
            await InstallModDependenciesAsync(mod.Name);
        }
    }
    
    public static async Task InstallModDependenciesAsync(string mod)
    {
        var modDir = GamePath.GetModDirectory(mod);
        var metaFile = Path.Combine(modDir, "mod-meta.yaml");
        
        if (!Directory.Exists(modDir) || !File.Exists(metaFile))
            return;
        
        var meta = await YamlHelpers.DeserializeYamlFromPathAsync<ModMeta>(metaFile);
        
        if (string.IsNullOrEmpty(meta.Dependencies))
            return;
        
        foreach (var dep in meta.Dependencies.Split(';').Where(x => !DoesLibraryExist(x)))
        {
            await InstallLibraryAsync(dep);
        }
    }
}
