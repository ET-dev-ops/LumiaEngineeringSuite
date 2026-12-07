using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

public enum WoaItemStatus { Pending, Downloading, Extracting, Downloaded, UpToDate, Failed }

public sealed class WoaItemResult
{
    public WoaFetchItem Item { get; init; } = null!;
    public WoaItemStatus Status { get; set; } = WoaItemStatus.Pending;
    public long? Size { get; set; }
    public string? Error { get; set; }
    public string Name => Item.FolderName;
    public string StatusText => Status switch
    {
        WoaItemStatus.Pending => "waiting",
        WoaItemStatus.Downloading => "downloading…",
        WoaItemStatus.Extracting => "extracting…",
        WoaItemStatus.Downloaded => "downloaded",
        WoaItemStatus.UpToDate => "already up to date",
        WoaItemStatus.Failed => "failed: " + Error,
        _ => ""
    };
}

public sealed class WoaDownloadProgress
{
    public double Percent { get; init; }
    public string Message { get; init; } = "";
    public WoaItemResult? Item { get; init; }
}

public sealed class WoaDownloadResult
{
    public bool Succeeded { get; set; }
    public string Summary { get; set; } = "";
    public string Folder { get; set; } = "";
    public string ScriptSource { get; set; } = "";
    public List<WoaItemResult> Items { get; } = new();
    public LumiaWoaPackage? Package { get; set; }
}

/// <summary>
/// Downloads the Lumia WOA packages (UEFI, BootShim, drivers) into LES's own folder, the way WOA Deployer
/// does: the per-model deployment script lists GitHub release assets (WOA-Project/Lumia-Drivers,
/// WOA-Project/Lumia950XLPkg) and one Azure DevOps build artifact (the BootShim). Each package is
/// extracted into a folder named after it, so the result has the same layout as WOA Deployer's
/// "Downloaded" folder. Packages whose release asset hasn't changed since the last download are skipped.
/// It never touches any other folder (WOA Deployer's own files stay as they are).
/// </summary>
public sealed class WoaDownloadEngine
{
    private const string UserAgent = "LumiaEngineeringSuite";
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private readonly IActivityLog _log;
    private readonly HttpClient _http;

    public WoaDownloadEngine(IActivityLog log, HttpMessageHandler? handler = null)
    {
        _log = log;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
    }

    /// <summary>LES's own download folder for WOA packages.</summary>
    public static string DefaultFolder => Path.Combine(AppPaths.LocalAppData, "Downloads", "WOA");

    public async Task<WoaDownloadResult> DownloadAsync(LumiaModelDescriptor model, bool dualSim, string folder,
        string? developerMenuSource, IProgress<WoaDownloadProgress>? progress, CancellationToken ct)
    {
        var result = new WoaDownloadResult { Folder = folder };
        Directory.CreateDirectory(folder);
        var partial = Path.Combine(folder, ".partial");
        var metaDir = Path.Combine(folder, "Metadata");
        Directory.CreateDirectory(partial);
        Directory.CreateDirectory(metaDir);

        // 1. What to download: the WOA script for this model, topped up from LES's own list if it lacks anything.
        progress?.Report(new WoaDownloadProgress { Message = "Reading the WOA deployment script…" });
        var items = await LoadItemsAsync(model, dualSim, result, ct).ConfigureAwait(false);
        foreach (var it in items) result.Items.Add(new WoaItemResult { Item = it });

        // 2. Resolve every item to a download URL + identity (release asset id / build id).
        var resolved = new List<(WoaItemResult Res, RemoteFile? File)>();
        var releaseCache = new Dictionary<string, GhRelease?>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in result.Items)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var file = await ResolveAsync(r.Item, releaseCache, ct).ConfigureAwait(false);
                r.Size = file.Size;
                resolved.Add((r, file));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                r.Status = WoaItemStatus.Failed;
                r.Error = ex.Message;
                resolved.Add((r, null));
                _log.Warn("Drivers", $"{r.Name}: {ex.Message}");
            }
        }

        long total = Math.Max(1, resolved.Where(x => x.File is not null).Sum(x => x.File!.Size ?? 1));
        long done = 0;

        // 3. Download what changed.
        foreach (var (r, file) in resolved)
        {
            ct.ThrowIfCancellationRequested();
            if (file is null) continue;
            var target = Path.Combine(folder, r.Item.FolderName);
            var metaPath = Path.Combine(metaDir, r.Item.FolderName + ".les.json");
            if (Directory.Exists(target) && ReadMeta(metaPath) is { } meta && meta.Identity == file.Identity)
            {
                r.Status = WoaItemStatus.UpToDate;
                done += file.Size ?? 1;
                progress?.Report(new WoaDownloadProgress { Percent = done * 100.0 / total, Message = $"{r.Name} is up to date.", Item = r });
                continue;
            }

            try
            {
                r.Status = WoaItemStatus.Downloading;
                var zip = Path.Combine(partial, r.Item.FolderName + ".zip");
                long before = done;
                await DownloadFileAsync(file, zip, b =>
                    progress?.Report(new WoaDownloadProgress
                    {
                        Percent = (before + b) * 100.0 / total,
                        Message = $"Downloading {r.Name} — {b / 1048576.0:N1} of {(file.Size ?? 0) / 1048576.0:N1} MB",
                        Item = r
                    }), ct).ConfigureAwait(false);

                r.Status = WoaItemStatus.Extracting;
                progress?.Report(new WoaDownloadProgress { Percent = (before + (file.Size ?? 1)) * 100.0 / total, Message = $"Extracting {r.Name}…", Item = r });
                await Task.Run(() => ExtractInto(zip, partial, target, r.Item.FolderName), ct).ConfigureAwait(false);
                File.Delete(zip);
                WriteMeta(metaPath, new LocalMeta { Identity = file.Identity, Source = r.Item.SourceText, Size = file.Size, DownloadedOn = DateTimeOffset.Now });
                r.Status = WoaItemStatus.Downloaded;
                _log.Info("Drivers", $"Downloaded {r.Name} from {r.Item.SourceText}.");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                r.Status = WoaItemStatus.Failed;
                r.Error = ex.Message;
                _log.Warn("Drivers", $"{r.Name}: {ex.Message}");
            }
            done += file.Size ?? 1;
            progress?.Report(new WoaDownloadProgress { Percent = done * 100.0 / total, Message = r.StatusText, Item = r });
        }

        TryDeleteDirectory(partial);

        // 4. Developer Menu isn't downloadable (it ships inside WOA Deployer); copy it if we know where it is.
        CopyDeveloperMenu(developerMenuSource, folder);

        // 5. Check the folder the same way the deployment will.
        result.Package = LumiaWoaPackageValidator.Validate(folder, model);
        int failed = result.Items.Count(i => i.Status == WoaItemStatus.Failed);
        int fresh = result.Items.Count(i => i.Status == WoaItemStatus.Downloaded);
        int same = result.Items.Count(i => i.Status == WoaItemStatus.UpToDate);
        result.Succeeded = failed == 0 && result.Package.Ok;
        result.Summary = result.Succeeded
            ? $"Ready: {fresh} package(s) downloaded, {same} already up to date. {result.Package.Summary}"
            : failed > 0
                ? $"{failed} package(s) failed to download ({fresh} downloaded, {same} up to date). Try again; packages that finished are kept."
                : $"Downloads finished, but the folder still isn't complete: {result.Package.Summary}";
        return result;
    }

    // ------------------------------------------------------------------------------------------------
    // Script

    private async Task<List<WoaFetchItem>> LoadItemsAsync(LumiaModelDescriptor model, bool dualSim, WoaDownloadResult result, CancellationToken ct)
    {
        var builtIn = WoaScript.BuiltIn(model);
        try
        {
            var url = WoaScript.ScriptRawUrl(model, dualSim);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            var text = await _http.GetStringAsync(url, cts.Token).ConfigureAwait(false);
            var parsed = WoaScript.Parse(text);
            if (parsed.Count == 0) throw new InvalidDataException("the script lists no downloads");
            var missing = WoaScript.MissingFor(model, parsed);
            if (missing.Count > 0)
            {
                parsed.AddRange(builtIn.Where(b => missing.Contains(b.FolderName, StringComparer.OrdinalIgnoreCase)));
                result.ScriptSource = $"WOA-Project/Deployment-Scripts ({WoaScript.ScriptPath(model, dualSim)}), plus {missing.Count} package(s) LES needs that it doesn't list";
            }
            else result.ScriptSource = $"WOA-Project/Deployment-Scripts ({WoaScript.ScriptPath(model, dualSim)})";
            return parsed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _log.Warn("Drivers", $"Couldn't read the WOA deployment script ({ex.Message}); using LES's built-in package list.");
            result.ScriptSource = "LES's built-in package list (the WOA script couldn't be fetched)";
            return builtIn;
        }
    }

    // ------------------------------------------------------------------------------------------------
    // Resolution

    private sealed record RemoteFile(string Url, long? Size, string Identity);

    private sealed class GhAsset
    {
        [JsonPropertyName("id")] public long Id { get; set; }
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("size")] public long Size { get; set; }
        [JsonPropertyName("updated_at")] public DateTimeOffset UpdatedAt { get; set; }
        [JsonPropertyName("browser_download_url")] public string Url { get; set; } = "";
    }

    private sealed class GhRelease
    {
        [JsonPropertyName("tag_name")] public string Tag { get; set; } = "";
        [JsonPropertyName("assets")] public List<GhAsset> Assets { get; set; } = new();
    }

    private async Task<RemoteFile> ResolveAsync(WoaFetchItem item, Dictionary<string, GhRelease?> cache, CancellationToken ct)
    {
        if (item.Kind == WoaSourceKind.GitHubReleaseAsset)
        {
            var key = item.Owner + "/" + item.Repo;
            if (!cache.TryGetValue(key, out var rel))
            {
                rel = await GetJsonAsync<GhRelease>($"https://api.github.com/repos/{key}/releases/latest", ct).ConfigureAwait(false);
                cache[key] = rel;
            }
            if (rel is null) throw new InvalidDataException($"github.com/{key} returned no release.");
            var asset = rel.Assets.FirstOrDefault(a => a.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidDataException($"The latest {key} release ({rel.Tag}) has no {item.Name}.");
            RequireHttps(asset.Url, "github.com");
            return new RemoteFile(asset.Url, asset.Size, $"gh:{asset.Id}:{asset.Size}:{asset.UpdatedAt:O}");
        }

        // Azure DevOps: latest successful build of the definition, then its named artifact.
        var org = Uri.EscapeDataString(item.Owner);
        var project = Uri.EscapeDataString(item.AzureProject ?? "");
        var builds = await GetJsonAsync<JsonElement>(
            $"https://dev.azure.com/{org}/{project}/_apis/build/builds?definitions={item.AzureDefinition}"
            + "&statusFilter=completed&resultFilter=succeeded&queryOrder=finishTimeDescending&$top=1&api-version=5.0", ct).ConfigureAwait(false);
        if (!builds.TryGetProperty("value", out var list) || list.GetArrayLength() == 0)
            throw new InvalidDataException($"dev.azure.com/{item.Owner}/{item.AzureProject} has no successful build of definition {item.AzureDefinition}.");
        var buildId = list[0].GetProperty("id").GetInt64();
        var artifact = await GetJsonAsync<JsonElement>(
            $"https://dev.azure.com/{org}/{project}/_apis/build/builds/{buildId}/artifacts?artifactName={Uri.EscapeDataString(item.Name)}&api-version=5.0", ct)
            .ConfigureAwait(false);
        var url = artifact.GetProperty("resource").GetProperty("downloadUrl").GetString()
                  ?? throw new InvalidDataException("The build artifact has no download URL.");
        RequireHttps(url, "dev.azure.com", "visualstudio.com");
        return new RemoteFile(url, null, $"ado:{buildId}:{item.Name}");
    }

    private static void RequireHttps(string url, params string[] hosts)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps
            || !hosts.Any(h => u.Host.Equals(h, StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"Refusing an unexpected download location: {url}");
    }

    private async Task<T?> GetJsonAsync<T>(string url, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Forbidden && resp.Headers.TryGetValues("X-RateLimit-Remaining", out var rl) && rl.FirstOrDefault() == "0")
            throw new InvalidOperationException("GitHub's hourly limit for anonymous downloads is used up; try again in an hour.");
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"{new Uri(url).Host} answered {(int)resp.StatusCode} {resp.ReasonPhrase}.");
        await using var s = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(s, cancellationToken: cts.Token).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------------
    // Download + extract

    private async Task DownloadFileAsync(RemoteFile file, string dest, Action<long> onBytes, CancellationToken ct)
    {
        if (File.Exists(dest)) File.Delete(dest);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);
        using var resp = await _http.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Download answered {(int)resp.StatusCode} {resp.ReasonPhrase}.");
        long expected = file.Size ?? resp.Content.Headers.ContentLength ?? -1;

        long got = 0;
        try
        {
            await using (var src = await resp.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false))
            await using (var dst = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                var buf = new byte[1 << 16];
                var lastReport = DateTime.MinValue;
                int n;
                while ((n = await src.ReadAsync(buf, stall.Token).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), stall.Token).ConfigureAwait(false);
                    got += n;
                    stall.CancelAfter(StallTimeout);
                    if ((DateTime.UtcNow - lastReport).TotalMilliseconds > 250) { onBytes(got); lastReport = DateTime.UtcNow; }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryDelete(dest);
            throw new TimeoutException("The download stalled for 60 seconds.");
        }
        catch
        {
            TryDelete(dest);
            throw;
        }
        onBytes(got);
        if (expected >= 0 && got != expected)
        {
            TryDelete(dest);
            throw new InvalidDataException($"Downloaded {got:N0} bytes, expected {expected:N0}.");
        }
    }

    /// <summary>
    /// Extracts a package zip and moves it into place as <paramref name="target"/>. A single top-level folder
    /// with the package's own name is unwrapped (BootShim artifacts and some release zips have one).
    /// Rejects entries that would land outside the staging folder.
    /// </summary>
    public static void ExtractInto(string zipPath, string stagingRoot, string target, string folderName)
    {
        var staging = Path.Combine(stagingRoot, folderName + ".extract");
        TryDeleteDirectory(staging);
        Directory.CreateDirectory(staging);
        var stagingFull = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;

        using (var zip = ZipFile.OpenRead(zipPath))
        {
            foreach (var e in zip.Entries)
            {
                var dest = Path.GetFullPath(Path.Combine(staging, e.FullName));
                if (!dest.StartsWith(stagingFull, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The archive contains an unsafe path: {e.FullName}");
                if (string.IsNullOrEmpty(e.Name)) { Directory.CreateDirectory(dest); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                e.ExtractToFile(dest, overwrite: true);
            }
        }

        var root = staging;
        var dirs = Directory.GetDirectories(staging);
        if (Directory.GetFiles(staging).Length == 0 && dirs.Length == 1
            && Path.GetFileName(dirs[0]).Equals(folderName, StringComparison.OrdinalIgnoreCase))
            root = dirs[0];

        if (!Directory.EnumerateFileSystemEntries(root).Any())
            throw new InvalidDataException("The archive is empty.");

        TryDeleteDirectory(target);
        Directory.Move(root, target);
        TryDeleteDirectory(staging);
    }

    private void CopyDeveloperMenu(string? source, string folder)
    {
        var dest = Path.Combine(folder, "Developer Menu");
        if (File.Exists(Path.Combine(dest, "developermenu.efi"))) return;
        if (string.IsNullOrWhiteSpace(source) || !File.Exists(Path.Combine(source, "developermenu.efi"))) return;
        try
        {
            foreach (var f in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(source, f);
                var to = Path.Combine(dest, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(f, to, overwrite: false);
            }
            _log.Info("Drivers", $"Copied the Developer Menu from {source} (the original is unchanged).");
        }
        catch (Exception ex) { _log.Warn("Drivers", "Couldn't copy the Developer Menu: " + ex.Message); }
    }

    // ------------------------------------------------------------------------------------------------
    // Metadata

    private sealed class LocalMeta
    {
        public string Identity { get; set; } = "";
        public string Source { get; set; } = "";
        public long? Size { get; set; }
        public DateTimeOffset DownloadedOn { get; set; }
    }

    private static LocalMeta? ReadMeta(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<LocalMeta>(File.ReadAllText(path)) : null; }
        catch { return null; }
    }

    private static void WriteMeta(string path, LocalMeta meta) =>
        File.WriteAllText(path, JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));

    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }

    private static void TryDeleteDirectory(string path) { try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { } }
}
