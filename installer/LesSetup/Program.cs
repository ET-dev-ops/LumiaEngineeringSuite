using System.Diagnostics;

namespace LesSetup;

/// <summary>
/// LesSetup.exe                 install with a window
/// LesSetup.exe /quiet [/dir=X] [/nodesktop]   install without a window (exit code 0 = installed)
/// LesSetup.exe /uninstall [/quiet] [/dir=X]   remove the program (app data is kept)
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        bool Has(string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
        string? Value(string key) => args.FirstOrDefault(a => a.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))?[(key.Length + 1)..].Trim('"');

        bool quiet = Has("/quiet");
        var dir = Value("/dir");

        if (Has("/uninstall"))
        {
            dir ??= Setup.RegisteredDir() ?? Path.GetDirectoryName(Environment.ProcessPath) ?? Product.DefaultDir;
            if (!quiet && MessageBox.Show($"Remove {Product.Name} from {dir}?\n\nYour data, workspace, backups and downloaded drivers in {Product.DataDir} are kept.",
                    Product.Name + " Setup", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
                return 2;

            // An uninstaller running from inside the folder can't delete it: continue from a temp copy.
            var self = Environment.ProcessPath;
            if (self is not null && !Has("/fromtemp") &&
                Path.GetFullPath(self).StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                var temp = Path.Combine(Path.GetTempPath(), "LesUninstall-" + Guid.NewGuid().ToString("N")[..8] + ".exe");
                File.Copy(self, temp, true);
                Process.Start(new ProcessStartInfo(temp, $"/uninstall /fromtemp /dir=\"{dir}\"" + (quiet ? " /quiet" : ""))
                    { UseShellExecute = false });
                return 0;
            }

            var r = Setup.Uninstall(dir);
            if (!quiet) MessageBox.Show(r.Message, Product.Name + " Setup", MessageBoxButtons.OK,
                r.Ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            return r.Ok ? 0 : 1;
        }

        if (quiet)
        {
            var r = Setup.Install(dir ?? Product.DefaultDir, desktopShortcut: !Has("/nodesktop"), progress: null);
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "les-setup-result.txt"), r.Message); } catch { }
            return r.Ok ? 0 : 1;
        }

        Application.Run(new SetupForm(dir ?? Setup.RegisteredDir() ?? Product.DefaultDir));
        return 0;
    }
}
