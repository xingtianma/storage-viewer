using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace StorageViewer.Core;

/// <summary>
/// Finds installed games and apps. Launcher-specific sources run first because they know the
/// real install folders (Windows' own "Installed apps" list often has no folder or size for them).
/// </summary>
public static class Discovery
{
    private sealed class RegEntry
    {
        public required string KeyName;
        public string? DisplayName, Publisher, InstallLocation, UninstallString, DisplayIcon, ParentKeyName, ReleaseType;
        public long EstimatedKB;
        public bool SystemComponent;
        public bool Consumed;
    }

    public static List<InstalledItem> DiscoverAll(out List<InstalledItem> unlocated)
    {
        var reg = ReadUninstallRegistry();
        var items = new List<InstalledItem>();
        var byPath = new Dictionary<string, InstalledItem>(StringComparer.OrdinalIgnoreCase);

        void Add(InstalledItem item)
        {
            if (item.MainPath == null || byPath.ContainsKey(item.MainPath)) return;
            byPath[item.MainPath] = item;
            items.Add(item);
        }

        Try(() => Steam(reg, Add));
        Try(() => Riot(reg, Add));
        Try(() => Epic(Add));
        Try(() => Gog(reg, Add));
        Try(() => Ubisoft(reg, Add));
        Try(() => HoYoPlay(reg, Add));

        unlocated = new List<InstalledItem>();
        var unlocatedRef = unlocated;
        Try(() => RegistryApps(reg, byPath, Add, unlocatedRef));
        return items;
    }

    private static void Try(Action a)
    {
        try { a(); } catch { /* one broken launcher shouldn't stop the rest */ }
    }

    // ---------------------------------------------------------------- Steam

    private static void Steam(List<RegEntry> reg, Action<InstalledItem> add)
    {
        string? steam = Norm(ReadReg(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Valve\Steam", "SteamPath"))
                        ?? Norm(ReadReg(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Valve\Steam", "InstallPath"));
        if (steam == null || !Directory.Exists(steam)) return;

        var libraries = new List<string> { steam };
        var vdfPath = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdfPath) && Vdf.Parse(File.ReadAllText(vdfPath)).TryGetValue("libraryfolders", out var lfObj)
            && lfObj is Dictionary<string, object> lf)
        {
            foreach (var v in lf.Values)
                if (v is Dictionary<string, object> lib && lib.TryGetValue("path", out var p) && Norm(p as string) is { } lp
                    && Directory.Exists(lp) && !libraries.Contains(lp, StringComparer.OrdinalIgnoreCase))
                    libraries.Add(lp);
        }

        // Games first so they claim their folders; the client and library folders keep what's left
        // (downloads in progress, shader caches of uninstalled games, etc).
        foreach (var lib in libraries)
        {
            var steamapps = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(steamapps)) continue;
            foreach (var acf in Directory.EnumerateFiles(steamapps, "appmanifest_*.acf"))
            {
                try
                {
                    if (!Vdf.Parse(File.ReadAllText(acf)).TryGetValue("AppState", out var stObj) ||
                        stObj is not Dictionary<string, object> st) continue;
                    string? appId = st.GetValueOrDefault("appid") as string;
                    string? name = st.GetValueOrDefault("name") as string;
                    string? dir = st.GetValueOrDefault("installdir") as string;
                    if (appId == null || dir == null) continue;
                    var path = Path.Combine(steamapps, "common", dir);
                    if (!Directory.Exists(path)) continue;

                    var item = new InstalledItem
                    {
                        Name = name ?? dir,
                        Source = "Steam",
                        Kind = (name ?? "").Contains("Redistributable", StringComparison.OrdinalIgnoreCase) ? ItemKind.App : ItemKind.Game,
                        Uninstall = new UninstallAction
                        {
                            Url = "steam://uninstall/" + appId,
                            Description = "Steam will open and ask you to confirm the uninstall.",
                        },
                    };
                    item.Paths.Add(path);
                    // Workshop mods and shader cache for this game also count toward its size.
                    item.Paths.Add(Path.Combine(steamapps, "workshop", "content", appId));
                    item.Paths.Add(Path.Combine(steamapps, "shadercache", appId));
                    if (long.TryParse(st.GetValueOrDefault("SizeOnDisk") as string, out var size)) item.ReportedBytes = size;
                    add(item);

                    foreach (var e in reg.Where(e => e.KeyName.Equals("Steam App " + appId, StringComparison.OrdinalIgnoreCase)))
                        e.Consumed = true;
                }
                catch { /* skip unreadable manifest */ }
            }
        }

        var client = new InstalledItem { Name = "Steam", Source = "Steam", Kind = ItemKind.App };
        client.Paths.Add(steam);
        add(client); // uninstaller gets merged in from the registry entry later

        foreach (var lib in libraries.Skip(1))
        {
            var library = new InstalledItem { Name = "Steam library folder", Source = "Steam", Kind = ItemKind.App };
            library.Paths.Add(lib);
            add(library);
        }
    }

    // ---------------------------------------------------------------- Riot

    private static readonly Dictionary<string, string> RiotNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["league_of_legends"] = "League of Legends",
        ["valorant"] = "VALORANT",
        ["bacon"] = "Legends of Runeterra",
        ["lion"] = "2XKO",
        ["teamfighttactics"] = "Teamfight Tactics",
    };

    private static void Riot(List<RegEntry> reg, Action<InstalledItem> add)
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var metadata = Path.Combine(programData, "Riot Games", "Metadata");
        if (!Directory.Exists(metadata)) return;

        string? riotClient = null;
        try
        {
            var json = Path.Combine(programData, "Riot Games", "RiotClientInstalls.json");
            if (File.Exists(json))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(json));
                if (doc.RootElement.TryGetProperty("rc_default", out var rc)) riotClient = Norm(rc.GetString());
            }
        }
        catch { }

        foreach (var dir in Directory.GetDirectories(metadata))
        {
            var id = Path.GetFileName(dir); // e.g. "valorant.live"
            var yaml = Path.Combine(dir, id + ".product_settings.yaml");
            if (!File.Exists(yaml)) continue;
            var m = Regex.Match(File.ReadAllText(yaml), @"product_install_full_path:\s*""([^""]+)""");
            if (!m.Success) continue;
            var path = Norm(m.Groups[1].Value);
            if (path == null || !Directory.Exists(path)) continue;

            int dot = id.IndexOf('.');
            string product = dot > 0 ? id[..dot] : id;
            string patchline = dot > 0 ? id[(dot + 1)..] : "live";

            var entry = reg.FirstOrDefault(e => !e.Consumed && e.KeyName.Equals("Riot Game " + id, StringComparison.OrdinalIgnoreCase));
            if (entry != null) entry.Consumed = true;

            string name = entry?.DisplayName
                          ?? (RiotNames.TryGetValue(product, out var n) ? n : product.Replace('_', ' '))
                             + (patchline.Equals("live", StringComparison.OrdinalIgnoreCase) ? "" : $" ({patchline.ToUpperInvariant()})");

            UninstallAction? uninstall = entry?.UninstallString != null
                ? FromCommand(entry.UninstallString, "This runs the Riot Client's uninstaller for this game.")
                : riotClient != null && File.Exists(riotClient)
                    ? new UninstallAction
                    {
                        FileName = riotClient,
                        Arguments = $"--uninstall-product={product} --uninstall-patchline={patchline}",
                        Description = "This runs the Riot Client's uninstaller for this game.",
                    }
                    : null;

            var item = new InstalledItem { Name = name, Source = "Riot", Kind = ItemKind.Game, Uninstall = uninstall, Publisher = "Riot Games" };
            item.Paths.Add(path);
            add(item);
        }
    }

    // ---------------------------------------------------------------- Epic

    private static void Epic(Action<InstalledItem> add)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(dir)) return;

        foreach (var file in Directory.EnumerateFiles(dir, "*.item"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var r = doc.RootElement;
                string? Str(string key) => r.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

                string? app = Str("AppName"), main = Str("MainGameAppName");
                if (app != null && main != null && !app.Equals(main, StringComparison.OrdinalIgnoreCase)) continue; // DLC shares the game's folder
                var path = Norm(Str("InstallLocation"));
                if (path == null || !Directory.Exists(path)) continue;

                var item = new InstalledItem
                {
                    Name = Str("DisplayName") ?? Path.GetFileName(path),
                    Source = "Epic Games",
                    Kind = ItemKind.Game,
                    Uninstall = new UninstallAction
                    {
                        Url = "com.epicgames.launcher://",
                        Description = "Epic doesn't let other apps uninstall its games directly, so this opens the Epic Games Launcher.",
                        AfterNote = "In the Epic Games Launcher, go to Library, click the â‹¯ on the game, then choose Uninstall.",
                    },
                };
                if (r.TryGetProperty("InstallSize", out var s) && s.TryGetInt64(out var size)) item.ReportedBytes = size;
                item.Paths.Add(path);
                add(item);
            }
            catch { }
        }
    }

    // ---------------------------------------------------------------- GOG

    private static void Gog(List<RegEntry> reg, Action<InstalledItem> add)
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using var games = hklm.OpenSubKey(@"SOFTWARE\GOG.com\Games");
        if (games == null) return;

        foreach (var id in games.GetSubKeyNames())
        {
            using var k = games.OpenSubKey(id);
            var path = Norm(k?.GetValue("path") as string);
            if (path == null || !Directory.Exists(path)) continue;

            var entry = reg.FirstOrDefault(e => !e.Consumed && e.KeyName.Equals(id + "_is1", StringComparison.OrdinalIgnoreCase));
            if (entry != null) entry.Consumed = true;

            UninstallAction? uninstall = entry?.UninstallString != null ? FromCommand(entry.UninstallString, "This runs the game's GOG uninstaller.") : null;
            var unins = Path.Combine(path, "unins000.exe");
            if (uninstall == null && File.Exists(unins))
                uninstall = new UninstallAction { FileName = unins, Description = "This runs the game's GOG uninstaller." };

            var item = new InstalledItem
            {
                Name = (k?.GetValue("gameName") as string) ?? entry?.DisplayName ?? Path.GetFileName(path),
                Source = "GOG",
                Kind = ItemKind.Game,
                Uninstall = uninstall,
            };
            item.Paths.Add(path);
            add(item);
        }
    }

    // ---------------------------------------------------------------- Ubisoft

    private static void Ubisoft(List<RegEntry> reg, Action<InstalledItem> add)
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using var installs = hklm.OpenSubKey(@"SOFTWARE\Ubisoft\Launcher\Installs");
        if (installs == null) return;

        foreach (var id in installs.GetSubKeyNames())
        {
            using var k = installs.OpenSubKey(id);
            var path = Norm(k?.GetValue("InstallDir") as string);
            if (path == null || !Directory.Exists(path)) continue;

            var entry = reg.FirstOrDefault(e => !e.Consumed && e.KeyName.Equals("Uplay Install " + id, StringComparison.OrdinalIgnoreCase));
            if (entry != null) entry.Consumed = true;

            var item = new InstalledItem
            {
                Name = entry?.DisplayName ?? Path.GetFileName(path),
                Source = "Ubisoft",
                Kind = ItemKind.Game,
                Uninstall = new UninstallAction
                {
                    Url = "uplay://uninstall/" + id,
                    Description = "Ubisoft Connect will open and ask you to confirm the uninstall.",
                },
            };
            item.Paths.Add(path);
            add(item);
        }
    }

    // ---------------------------------------------------------------- HoYoPlay

    private static readonly Dictionary<string, string> HoYoNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hkrpg"] = "Honkai: Star Rail",
        ["hk4e"] = "Genshin Impact",
        ["nap"] = "Zenless Zone Zero",
        ["bh3"] = "Honkai Impact 3rd",
    };

    private static void HoYoPlay(List<RegEntry> reg, Action<InstalledItem> add)
    {
        using var hyp = Registry.CurrentUser.OpenSubKey(@"Software\Cognosphere\HYP");
        if (hyp == null) return;

        // HYP\<launcher version>\<game id>\GameInstallPath. "standalone" holds copies installed by other stores (e.g. Steam).
        foreach (var version in hyp.GetSubKeyNames().Where(v => !v.Equals("standalone", StringComparison.OrdinalIgnoreCase)))
        {
            using var vk = hyp.OpenSubKey(version);
            if (vk == null) continue;
            foreach (var biz in vk.GetSubKeyNames())
            {
                using var gk = vk.OpenSubKey(biz);
                var path = Norm(gk?.GetValue("GameInstallPath") as string);
                if (path == null || !Directory.Exists(path)) continue;

                var entry = reg.FirstOrDefault(e => !e.Consumed && e.UninstallString != null &&
                    e.UninstallString.Contains("--uninstall_game=" + biz, StringComparison.OrdinalIgnoreCase));
                if (entry != null) entry.Consumed = true;

                var shortId = biz.Split('_')[0];
                var item = new InstalledItem
                {
                    Name = entry?.DisplayName ?? (HoYoNames.TryGetValue(shortId, out var n) ? n : biz),
                    Source = "HoYoPlay",
                    Kind = ItemKind.Game,
                    Uninstall = FromCommand(entry?.UninstallString, "This opens HoYoPlay's uninstaller for this game."),
                };
                item.Paths.Add(path);
                add(item);
            }
        }
    }

    // ---------------------------------------------------------------- Windows "Installed apps"

    private static readonly Regex GamePublishers = new(
        @"Electronic Arts|Blizzard|Activision|Ubisoft|Bethesda|Rockstar|2K Games|Bandai|CD PROJEKT|Mojang|Square Enix|SEGA|Capcom|HoYoverse|miHoYo|Cognosphere|Wargaming|Riot Games|Valve|Paradox|Embark",
        RegexOptions.IgnoreCase);
    private static readonly Regex NotAGame = new(
        @"Launcher|Client|Battle\.net|EA app|Anti-?Cheat|Vanguard|Redistributable|Runtime|Driver|Overlay|Helper|Updater|Ubisoft Connect|HoYoPlay",
        RegexOptions.IgnoreCase);

    private static void RegistryApps(List<RegEntry> reg, Dictionary<string, InstalledItem> byPath,
        Action<InstalledItem> add, List<InstalledItem> unlocated)
    {
        var candidates = reg.Where(e => !e.Consumed && !string.IsNullOrWhiteSpace(e.DisplayName) && !e.SystemComponent
                                        && e.ParentKeyName == null
                                        && e.ReleaseType is not ("Update" or "Hotfix" or "Security Update" or "Service Pack"))
                            .ToList();

        // Pass 1 trusts the registered InstallLocation; pass 2 guesses it from the uninstaller/icon path.
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var e in candidates)
            {
                if (e.Consumed) continue;
                var path = pass == 0 ? ValidDir(e.InstallLocation) : DerivePath(e);
                if (path == null) continue;
                e.Consumed = true;

                if (byPath.TryGetValue(path, out var existing))
                {
                    existing.Uninstall ??= FromCommand(e.UninstallString, $"This runs {e.DisplayName}'s own uninstaller.");
                    continue;
                }

                var item = new InstalledItem
                {
                    Name = e.DisplayName!,
                    Source = "Installed app",
                    Kind = LooksLikeGame(e) ? ItemKind.Game : ItemKind.App,
                    Uninstall = FromCommand(e.UninstallString, $"This runs {e.DisplayName}'s own uninstaller."),
                    ReportedBytes = e.EstimatedKB * 1024,
                    Publisher = e.Publisher,
                };
                item.Paths.Add(path);
                add(item);
            }
        }

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in candidates.Where(e => !e.Consumed))
        {
            if (!seenNames.Add(e.DisplayName!)) continue;
            unlocated.Add(new InstalledItem
            {
                Name = e.DisplayName!,
                Source = "Installed app",
                Kind = ItemKind.Unlocated,
                Uninstall = FromCommand(e.UninstallString, $"This runs {e.DisplayName}'s own uninstaller."),
                ReportedBytes = e.EstimatedKB * 1024,
                Publisher = e.Publisher,
            });
        }
    }

    private static bool LooksLikeGame(RegEntry e) =>
        e.Publisher != null && GamePublishers.IsMatch(e.Publisher) && !NotAGame.IsMatch(e.DisplayName ?? "");

    private static List<RegEntry> ReadUninstallRegistry()
    {
        var list = new List<RegEntry>();
        var views = new[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
            (RegistryHive.CurrentUser, RegistryView.Registry64),
        };
        foreach (var (hive, view) in views)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall == null) continue;
                foreach (var name in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var k = uninstall.OpenSubKey(name);
                        if (k == null) continue;
                        list.Add(new RegEntry
                        {
                            KeyName = name,
                            DisplayName = (k.GetValue("DisplayName") as string)?.Trim(),
                            Publisher = (k.GetValue("Publisher") as string)?.Trim(),
                            InstallLocation = k.GetValue("InstallLocation") as string,
                            UninstallString = k.GetValue("UninstallString") as string,
                            DisplayIcon = k.GetValue("DisplayIcon") as string,
                            ParentKeyName = k.GetValue("ParentKeyName") as string,
                            ReleaseType = k.GetValue("ReleaseType") as string,
                            SystemComponent = k.GetValue("SystemComponent") is int sc && sc == 1,
                            EstimatedKB = k.GetValue("EstimatedSize") is int kb ? (uint)kb : 0,
                        });
                    }
                    catch { }
                }
            }
            catch { }
        }
        return list;
    }

    // ---------------------------------------------------------------- helpers

    private static string? ReadReg(RegistryHive hive, RegistryView view, string key, string value)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var k = root.OpenSubKey(key);
            return k?.GetValue(value) as string;
        }
        catch { return null; }
    }

    /// <summary>Normalizes a path: forward slashes, quotes, env vars, trailing backslash.</summary>
    public static string? Norm(string? p)
    {
        if (string.IsNullOrWhiteSpace(p)) return null;
        try
        {
            p = Environment.ExpandEnvironmentVariables(p.Trim().Trim('"').Replace('/', '\\'));
            if (!Path.IsPathFullyQualified(p)) return null;
            p = Path.GetFullPath(p).TrimEnd('\\');
            if (p.Length == 2 && p[1] == ':') p += "\\";
            return p;
        }
        catch { return null; }
    }

    private static string? ValidDir(string? p)
    {
        var n = Norm(p);
        return n != null && !IsTooBroad(n) && Directory.Exists(n) ? n : null;
    }

    private static string? DerivePath(RegEntry e)
    {
        foreach (var candidate in new[] { ParseCommand(e.UninstallString).File, CleanIconPath(e.DisplayIcon) })
        {
            if (candidate == null) continue;
            var exe = Path.GetFileName(candidate).ToLowerInvariant();
            if (exe is "msiexec.exe" or "rundll32.exe" or "cmd.exe" or "explorer.exe" or "powershell.exe") continue;
            try
            {
                var dir = Path.GetDirectoryName(Norm(candidate));
                if (dir == null) continue;
                if (Regex.IsMatch(Path.GetFileName(dir), @"^_?(uninstall|uninst|uninstaller|uninstallers)$", RegexOptions.IgnoreCase))
                    dir = Path.GetDirectoryName(dir);
                var valid = ValidDir(dir);
                if (valid != null) return valid;
            }
            catch { }
        }
        return null;
    }

    internal static string? CleanIconPath(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon)) return null;
        icon = icon.Trim().Trim('"');
        int comma = icon.LastIndexOf(',');
        if (comma > icon.LastIndexOf('\\')) icon = icon[..comma];
        return icon.Trim('"');
    }

    private static HashSet<string>? _broad;
    private static string[]? _broadPrefixes;

    /// <summary>Folders that are shared by many apps, so they can't belong to a single one.</summary>
    internal static bool IsTooBroad(string path)
    {
        if (_broad == null)
        {
            string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f).TrimEnd('\\');
            var profile = F(Environment.SpecialFolder.UserProfile);
            var local = F(Environment.SpecialFolder.LocalApplicationData);
            var programData = F(Environment.SpecialFolder.CommonApplicationData);
            _broad = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                F(Environment.SpecialFolder.ProgramFiles), F(Environment.SpecialFolder.ProgramFilesX86),
                programData, profile, Path.GetDirectoryName(profile) ?? "",
                local, F(Environment.SpecialFolder.ApplicationData), Path.Combine(local, "Programs"),
                Path.Combine(profile, "AppData"), Path.Combine(profile, "Desktop"), Path.Combine(profile, "Documents"),
                Path.Combine(profile, "Downloads"),
            };
            _broadPrefixes = new[]
            {
                F(Environment.SpecialFolder.Windows),
                F(Environment.SpecialFolder.CommonProgramFiles), F(Environment.SpecialFolder.CommonProgramFilesX86),
                Path.Combine(programData, "Package Cache"), Path.Combine(programData, "Microsoft"),
                Path.Combine(local, "Temp"), Path.Combine(local, "Package Cache"),
                Path.Combine(F(Environment.SpecialFolder.ProgramFiles), "WindowsApps"),
            };
        }
        if (path.Length <= 3) return true; // drive root
        if (_broad.Contains(path)) return true;
        foreach (var p in _broadPrefixes!)
            if (path.Equals(p, StringComparison.OrdinalIgnoreCase) || path.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>Splits a command line into the program and its arguments.</summary>
    internal static (string? File, string Args) ParseCommand(string? cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return (null, "");
        cmd = Environment.ExpandEnvironmentVariables(cmd.Trim());
        if (cmd.StartsWith('"'))
        {
            int end = cmd.IndexOf('"', 1);
            if (end > 1) return (cmd[1..end], cmd[(end + 1)..].Trim());
        }
        int exe = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exe > 0) return (cmd[..(exe + 4)], cmd[(exe + 4)..].Trim());
        return (null, cmd);
    }

    internal static UninstallAction? FromCommand(string? cmd, string description)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return null;
        var (file, args) = ParseCommand(cmd);
        if (file == null)
            return new UninstallAction { FileName = "cmd.exe", Arguments = "/c " + cmd, Description = description };
        if (Path.GetFileName(file).Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase) ||
            file.Equals("msiexec", StringComparison.OrdinalIgnoreCase))
        {
            // Many MSI entries say /I (which opens a "modify/repair" screen); /X is the actual uninstall.
            args = Regex.Replace(args, @"/I\s*\{", "/X{", RegexOptions.IgnoreCase);
            return new UninstallAction { FileName = "msiexec.exe", Arguments = args, Description = description };
        }
        return new UninstallAction { FileName = file, Arguments = args, Description = description };
    }
}

/// <summary>Minimal parser for Valve's KeyValues format (libraryfolders.vdf, appmanifest_*.acf).</summary>
internal static class Vdf
{
    public static Dictionary<string, object> Parse(string text)
    {
        int i = 0;
        return ParseObject(text, ref i);
    }

    private static Dictionary<string, object> ParseObject(string s, ref int i)
    {
        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            var key = Next(s, ref i);
            if (key == null || key.Value.Brace == '}') return result;
            var value = Next(s, ref i);
            if (value == null) return result;
            if (value.Value.Brace == '{') result[key.Value.Text] = ParseObject(s, ref i);
            else result[key.Value.Text] = value.Value.Text;
        }
    }

    private static (string Text, char Brace)? Next(string s, ref int i)
    {
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/') { while (i < s.Length && s[i] != '\n') i++; continue; }
            if (c is '{' or '}') { i++; return (c.ToString(), c); }
            if (c == '"')
            {
                i++;
                var sb = new StringBuilder();
                while (i < s.Length && s[i] != '"')
                {
                    if (s[i] == '\\' && i + 1 < s.Length)
                    {
                        i++;
                        sb.Append(s[i] switch { 'n' => '\n', 't' => '\t', _ => s[i] });
                    }
                    else sb.Append(s[i]);
                    i++;
                }
                i++;
                return (sb.ToString(), '\0');
            }
            int start = i;
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] is not ('{' or '}' or '"')) i++;
            return (s[start..i], '\0');
        }
        return null;
    }
}
