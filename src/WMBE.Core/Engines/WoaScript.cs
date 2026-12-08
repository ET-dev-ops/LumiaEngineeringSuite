using System.Text.RegularExpressions;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>Where one WOA package comes from.</summary>
public enum WoaSourceKind { GitHubReleaseAsset, AzureDevOpsArtifact }

/// <summary>One package to download: a GitHub release asset or an Azure DevOps build artifact.</summary>
public sealed record WoaFetchItem(WoaSourceKind Kind, string Owner, string Repo, string Name,
                                  string? AzureProject = null, int AzureDefinition = 0)
{
    /// <summary>Folder the package lands in under the download folder (asset name without ".zip").</summary>
    public string FolderName => Kind == WoaSourceKind.GitHubReleaseAsset && Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
        ? Name[..^4] : Name;

    public string SourceText => Kind == WoaSourceKind.GitHubReleaseAsset
        ? $"github.com/{Owner}/{Repo} (latest release)"
        : $"dev.azure.com/{Owner}/{AzureProject} (build definition {AzureDefinition})";
}

/// <summary>
/// Reads WOA Deployer's deployment scripts (github.com/WOA-Project/Deployment-Scripts,
/// <c>Lumia/&lt;Talkman|Cityman&gt;/&lt;SingleSim|DualSim&gt;.txt</c>). LES only takes the download lines
/// from them; it does its own deployment. A built-in list matching the 2026-12 scripts is used when the
/// scripts can't be fetched.
/// </summary>
public static class WoaScript
{
    public const string ScriptsOwner = "WOA-Project";
    public const string ScriptsRepo = "Deployment-Scripts";
    public const string ScriptsBranch = "master";

    private static readonly Regex GitHubRx = new(
        @"^\s*FetchGitHubLatestReleaseAsset\s+""https://github\.com/([^/""]+)/([^/""]+)/?""\s+""([^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AzureRx = new(
        @"^\s*FetchAzureDevOpsArtifact\s+""([^;""]+);([^;""]+);(\d+);([^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Repository-relative path of the script for a model and SIM variant.</summary>
    public static string ScriptPath(LumiaModelDescriptor model, bool dualSim) =>
        $"Lumia/{model.Codename}/{(dualSim ? "DualSim" : "SingleSim")}.txt";

    public static string ScriptRawUrl(LumiaModelDescriptor model, bool dualSim) =>
        $"https://raw.githubusercontent.com/{ScriptsOwner}/{ScriptsRepo}/{ScriptsBranch}/{ScriptPath(model, dualSim)}";

    /// <summary>
    /// Extracts the download items from a script. The changelog asset is skipped (LES doesn't display it).
    /// Unknown lines are ignored.
    /// </summary>
    public static List<WoaFetchItem> Parse(string? script)
    {
        var items = new List<WoaFetchItem>();
        if (string.IsNullOrEmpty(script)) return items;
        foreach (var raw in script.Split('\n'))
        {
            var line = raw.Trim().TrimStart('﻿');
            var g = GitHubRx.Match(line);
            if (g.Success)
            {
                var name = g.Groups[3].Value;
                if (name.Equals("Changelog.zip", StringComparison.OrdinalIgnoreCase)) continue;
                items.Add(new WoaFetchItem(WoaSourceKind.GitHubReleaseAsset, g.Groups[1].Value, g.Groups[2].Value, name));
                continue;
            }
            var a = AzureRx.Match(line);
            if (a.Success)
                items.Add(new WoaFetchItem(WoaSourceKind.AzureDevOpsArtifact, a.Groups[1].Value, "",
                    a.Groups[4].Value.Trim(), a.Groups[2].Value, int.Parse(a.Groups[3].Value)));
        }
        return items.DistinctBy(i => (i.Kind, i.Owner, i.Repo, i.Name)).ToList();
    }

    /// <summary>The same download list as the 2026-12 WOA scripts, built from LES's own package catalogue.</summary>
    public static List<WoaFetchItem> BuiltIn(LumiaModelDescriptor model)
    {
        var items = new List<WoaFetchItem>
        {
            new(WoaSourceKind.AzureDevOpsArtifact, "LumiaWOA", "", "UEFI Loader for 8992 and 8994", "Boot Shim", 3),
            new(WoaSourceKind.GitHubReleaseAsset, "WOA-Project", "Lumia950XLPkg", model.UefiPackage + ".zip"),
        };
        items.AddRange(LumiaWoaPackageValidator.DriverPackagesFor(model)
            .Select(p => new WoaFetchItem(WoaSourceKind.GitHubReleaseAsset, "WOA-Project", "Lumia-Drivers", p + ".zip")));
        return items;
    }

    /// <summary>
    /// Checks a parsed script covers what LES needs for this model (its UEFI, the BootShim and every driver
    /// package the deployment injects). Returns the missing folder names.
    /// </summary>
    public static List<string> MissingFor(LumiaModelDescriptor model, IEnumerable<WoaFetchItem> items)
    {
        var have = new HashSet<string>(items.Select(i => i.FolderName), StringComparer.OrdinalIgnoreCase);
        var need = new List<string> { model.UefiPackage, "UEFI Loader for 8992 and 8994" };
        need.AddRange(LumiaWoaPackageValidator.DriverPackagesFor(model));
        return need.Where(n => !have.Contains(n)).ToList();
    }
}
