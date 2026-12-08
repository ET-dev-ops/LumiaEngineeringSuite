using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using Microsoft.Win32;

namespace LesSetup;

/// <summary>Names and paths shared with scripts\install.ps1, so both install the same way.</summary>
internal static class Product
{
    public const string Name = "Lumia Engineering Suite";
    public const string Folder = "LumiaEngineeringSuite";
    /// <summary>App data stays in the pre-rebrand folder so existing databases and workspaces survive.</summary>
    public const string DataFolder = "Windows11MobileBuildEngine";
    public const string Exe = "WMBE.exe";
    public const string ProcessName = "WMBE";
    public const string UninstallerName = "Uninstall LES.exe";
    public const string LegacyName = "Windows 11 Mobile Build Engine";
    public const string ArpKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\LumiaEngineeringSuite";

    public static string Version
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static string DefaultDir => Path.Combine(LocalAppData, "Programs", Folder);
    public static string DataDir => Path.Combine(LocalAppData, DataFolder);
    public static string DesktopLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Name + ".lnk");
    public static string StartMenuDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Name);
}

internal sealed record SetupResult(bool Ok, string Message);

/// <summary>Installs and uninstalls LES for the current user. No administrator rights needed.</summary>
internal static class Setup
{
    public static bool PayloadPresent()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip");
        return s is not null;
    }

    /// <summary>True while LES is running (it locks its files). Setup never closes it.</summary>
    public static bool LesRunning()
    {
        var procs = Process.GetProcessesByName(Product.ProcessName);
        foreach (var p in procs) p.Dispose();
        return procs.Length > 0;
    }

    public static SetupResult Install(string dir, bool desktopShortcut, IProgress<(int Percent, string Text)>? progress)
    {
        try
        {
            if (LesRunning())
                return new(false, "Lumia Engineering Suite is running. Close it, then run Setup again.");
            using var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip");
            if (payload is null) return new(false, "This Setup was built without the application files.");

            dir = Path.GetFullPath(dir);
            // Only an empty folder or an earlier LES install may be replaced.
            if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any() &&
                !File.Exists(Path.Combine(dir, Product.Exe)))
                return new(false, $"{dir} already has other files in it. Choose an empty folder or the existing LES folder.");
            if (Path.GetPathRoot(dir) == dir) return new(false, "Choose a folder, not the root of a drive.");
            var staging = dir + ".new";
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);

            // 1. Unpack into a staging folder next to the target.
            using (var zip = new ZipArchive(payload, ZipArchiveMode.Read))
            {
                var root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
                int done = 0, total = zip.Entries.Count;
                foreach (var e in zip.Entries)
                {
                    var target = Path.GetFullPath(Path.Combine(staging, e.FullName));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Unsafe path in the package: {e.FullName}");
                    if (e.FullName.EndsWith('/')) { Directory.CreateDirectory(target); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    e.ExtractToFile(target, overwrite: true);
                    done++;
                    progress?.Report((5 + 75 * done / Math.Max(1, total), "Copying " + e.FullName));
                }
            }
            if (!File.Exists(Path.Combine(staging, Product.Exe)))
                throw new InvalidDataException("The package doesn't contain " + Product.Exe + ".");

            // 2. Keep a copy of Setup as the uninstaller.
            var self = Environment.ProcessPath;
            if (self is not null) File.Copy(self, Path.Combine(staging, Product.UninstallerName), overwrite: true);

            // 3. Swap the staging folder in. The old version is removed only after the new one is in place.
            progress?.Report((82, "Replacing the previous version"));
            if (Directory.Exists(dir))
            {
                var old = dir + ".old";
                if (Directory.Exists(old)) Directory.Delete(old, true);
                Directory.Move(dir, old);
                try { Directory.Move(staging, dir); }
                catch { Directory.Move(old, dir); throw; }
                try { Directory.Delete(old, true); } catch { /* removed next time */ }
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
                Directory.Move(staging, dir);
            }
            var exe = Path.Combine(dir, Product.Exe);

            // 4. App data and workspace (never touched if they exist).
            progress?.Report((88, "Preparing app data"));
            Directory.CreateDirectory(Path.Combine(Product.DataDir, "config"));
            Directory.CreateDirectory(Path.Combine(Product.DataDir, "logs"));
            Directory.CreateDirectory(Path.Combine(Product.DataDir, "Workspace"));
            File.WriteAllText(Path.Combine(Product.DataDir, "install.json"), JsonSerializer.Serialize(new
            {
                Product = Product.Name, Version = Product.Version, InstallDir = dir, DataDir = Product.DataDir,
                Workspace = Path.Combine(Product.DataDir, "Workspace"), InstalledAt = DateTime.Now.ToString("o"), Installer = "LesSetup"
            }, new JsonSerializerOptions { WriteIndented = true }));

            // 5. Shortcuts.
            progress?.Report((92, "Creating shortcuts"));
            TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Product.LegacyName + ".lnk"));
            TryDeleteDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Product.LegacyName));
            Directory.CreateDirectory(Product.StartMenuDir);
            Shortcut(Path.Combine(Product.StartMenuDir, Product.Name + ".lnk"), exe, dir, Product.Name);
            if (desktopShortcut) Shortcut(Product.DesktopLink, exe, dir, Product.Name);

            // 6. Apps & features entry.
            progress?.Report((97, "Registering"));
            Register(dir, exe);

            progress?.Report((100, "Done"));
            return new(true, $"Installed {Product.Name} {Product.Version} in {dir}.");
        }
        catch (Exception ex)
        {
            return new(false, "Setup failed: " + ex.Message);
        }
    }

    private static void Register(string dir, string exe)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Product.ArpKey);
        var uninstaller = Path.Combine(dir, Product.UninstallerName);
        k.SetValue("DisplayName", Product.Name);
        k.SetValue("DisplayVersion", Product.Version);
        k.SetValue("Publisher", "ET-dev-ops");
        k.SetValue("InstallLocation", dir);
        k.SetValue("DisplayIcon", exe);
        k.SetValue("UninstallString", $"\"{uninstaller}\" /uninstall");
        k.SetValue("QuietUninstallString", $"\"{uninstaller}\" /uninstall /quiet");
        k.SetValue("URLInfoAbout", "https://github.com/ET-dev-ops/LumiaEngineeringSuite");
        k.SetValue("NoModify", 1, RegistryValueKind.DWord);
        k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        long bytes = new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        k.SetValue("EstimatedSize", (int)(bytes / 1024), RegistryValueKind.DWord);
    }

    /// <summary>The install folder recorded in Apps &amp; features, if LES was installed by Setup.</summary>
    public static string? RegisteredDir()
    {
        using var k = Registry.CurrentUser.OpenSubKey(Product.ArpKey);
        return k?.GetValue("InstallLocation") as string;
    }

    /// <summary>
    /// Removes the program files, shortcuts and Apps &amp; features entry. App data (database, logs,
    /// workspace, backups, downloaded drivers) is kept.
    /// </summary>
    public static SetupResult Uninstall(string dir)
    {
        try
        {
            if (LesRunning()) return new(false, "Lumia Engineering Suite is running. Close it, then uninstall again.");
            dir = Path.GetFullPath(dir);
            if (!File.Exists(Path.Combine(dir, Product.Exe)) && !File.Exists(Path.Combine(dir, Product.UninstallerName)))
                return new(false, $"{dir} doesn't look like an LES install; nothing was removed.");

            TryDelete(Product.DesktopLink);
            TryDeleteDir(Product.StartMenuDir);
            Registry.CurrentUser.DeleteSubKeyTree(Product.ArpKey, throwOnMissingSubKey: false);

            // The uninstaller itself may still be closing: retry for a few seconds.
            Exception? last = null;
            for (int i = 0; i < 20; i++)
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); last = null; break; }
                catch (Exception ex) { last = ex; Thread.Sleep(300); }
            }
            if (last is not null) return new(false, $"Removed the shortcuts, but couldn't delete {dir}: {last.Message}");
            return new(true, $"{Product.Name} was removed. Your data was kept in {Product.DataDir}.");
        }
        catch (Exception ex)
        {
            return new(false, "Uninstall failed: " + ex.Message);
        }
    }

    private static void Shortcut(string link, string target, string workDir, string description)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell isn't available.");
        dynamic shell = Activator.CreateInstance(type)!;
        dynamic sc = shell.CreateShortcut(link);
        sc.TargetPath = target;
        sc.WorkingDirectory = workDir;
        sc.Description = description;
        sc.IconLocation = target + ",0";
        sc.Save();
    }

    private static void TryDelete(string file) { try { if (File.Exists(file)) File.Delete(file); } catch { } }
    private static void TryDeleteDir(string d) { try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { } }
}
