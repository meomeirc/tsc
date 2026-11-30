using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

namespace TSC.Updater;

internal static class UpdaterEntry
{
    public static void Run(string[] args)
    {
        try
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var options = UpdateOptions.Parse(args);
            Application.Run(new UpdateForm(options));
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "TSC Updater", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Environment.ExitCode = 1;
        }
        finally
        {
            // Clean the temporary updater host copy after this process exits, including
            // the case where a user closes an update-error dialog.
            try { UpdateRunnerLauncher.ScheduleCleanupAfterExit(); } catch { }
        }
    }
}

internal sealed class UpdateForm : Form
{
    private readonly UpdateOptions _options;
    private readonly Label _status;
    private readonly ProgressBar _progress;
    private readonly TextBox _detail;
    private bool _finished;

    public UpdateForm(UpdateOptions options)
    {
        _options = options;
        Text = "TSC Updater";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new System.Drawing.Size(720, 260);
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;

        _status = new Label
        {
            Left = 18, Top = 15, Width = 684, Height = 24,
            Text = "Preparing update…", AutoEllipsis = true
        };
        _progress = new ProgressBar
        {
            Left = 18, Top = 45, Width = 684, Height = 20,
            Minimum = 0, Maximum = 100, Value = 0, Style = ProgressBarStyle.Continuous
        };
        _detail = new TextBox
        {
            Left = 18, Top = 76, Width = 684, Height = 138,
            Text = "Please keep this window open.",
            Multiline = true,
            ReadOnly = true,
            WordWrap = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.FixedSingle,
            TabStop = true
        };
        Controls.AddRange([_status, _progress, _detail]);
        Shown += async (_, _) => await RunUpdateAsync();
        FormClosing += (_, e) =>
        {
            if (!_finished) e.Cancel = true;
        };
    }

    private async Task RunUpdateAsync()
    {
        try
        {
            var engine = new UpdateEngine(_options, ReportProgress);
            await engine.RunAsync();
            ReportProgress("Update installed. Restarting TSC…", 100, "The updater will close and start the game.");
            await Task.Delay(500);
            _finished = true;
            Close();
        }
        catch (Exception ex)
        {
            ReportProgress("Update failed", _progress.Value, ex.ToString());
            _detail.Text = ex.ToString();
            _detail.SelectionStart = 0;
            _detail.SelectionLength = 0;
            _finished = true;

            var copy = new Button { Text = "Copy details", Width = 110, Height = 28, Left = 470, Top = 222 };
            copy.Click += (_, _) =>
            {
                try
                {
                    Clipboard.SetText(_detail.Text);
                    copy.Text = "Copied";
                }
                catch
                {
                    copy.Text = "Copy failed";
                }
            };
            var close = new Button { Text = "Close", Width = 82, Height = 28, Left = 620, Top = 222, DialogResult = DialogResult.OK };
            close.Click += (_, _) => Close();
            Controls.AddRange([copy, close]);
            AcceptButton = close;
            CancelButton = close;
            Environment.ExitCode = 1;
        }
    }

    private void ReportProgress(string status, int percent, string? detail = null)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(new Action(() => ReportProgress(status, percent, detail)));
            return;
        }

        _status.Text = status;
        _progress.Value = Math.Clamp(percent, _progress.Minimum, _progress.Maximum);
        if (detail is not null) _detail.Text = detail;
    }
}

internal sealed class UpdateEngine
{
    private const string StateFileName = ".tsc-update-state.json";
    private const string SkinStateFileName = ".tsc-skin-state.json";
    private const string PackageManifestName = ".tsc-package-manifest.json";
    private const string PatchManifestName = "patch-manifest.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    private static readonly HttpClient Client = CreateClient();
    private readonly UpdateOptions _options;
    private readonly Action<string, int, string?> _progress;
    private readonly string _root;
    private readonly string _work;
    private bool _restartScheduled;

    public UpdateEngine(UpdateOptions options, Action<string, int, string?> progress)
    {
        _options = options;
        _progress = progress;
        _root = Path.GetFullPath(options.InstallDirectory);
        _work = Path.Combine(Path.GetTempPath(), "TSC-update-" + Guid.NewGuid().ToString("N"));
    }

    public async Task RunAsync()
    {
        Directory.CreateDirectory(_work);
        try
        {
            Report("Waiting for TSC to close…", 1);
            await WaitForGameAsync(_options.WaitPid).ConfigureAwait(true);

            Report("Checking GitHub releases…", 4, _options.Repository);
            var releases = await FetchReleasesAsync().ConfigureAwait(true);
            var current = UpdateCheckServiceCompat.ParseVersion(_options.CurrentVersion)
                ?? throw new InvalidDataException($"The installed version '{_options.CurrentVersion}' is not a valid numeric version.");
            var sourceDescription = $"stable GitHub releases from {_options.Repository}";
            var latest = releases.Where(r => !r.IsDraft && !r.IsPrerelease && r.Version is not null)
                .OrderByDescending(r => r.Version)
                .FirstOrDefault(r => r.Version! > current)
                ?? throw new InvalidOperationException($"No newer stable update was found in {sourceDescription}. Check that the release files exist and use a numeric version.");

            var versionText = latest.Version!.ToString();
            var fullAsset = FindAsset(latest, $"TSC-win-x64-{versionText}.zip");
            // Updates have exactly two delivery paths: a verified patch chain when it
            // is smaller, otherwise a complete full-package download.
            var fallback = fullAsset;
            const string fallbackKind = "full";
            var fallbackManifestAsset = FindAsset(latest, GetReleaseManifestAssetName(versionText));
            long fallbackCost = long.MaxValue;
            if (fallback is not null)
            {
                var packageAndMetadataSize = (decimal)Math.Max(0L, fallback.Size)
                    + (decimal)Math.Max(0L, fallbackManifestAsset?.Size ?? 0L);
                fallbackCost = (long)Math.Min((decimal)long.MaxValue, packageAndMetadataSize);
            }

            // When no complete package is published, don't cap the patch chain by a
            // nonexistent fallback package. The chain is still fully verified below.
            var patchChain = await FindPatchChainAsync(releases, current, latest, fallbackCost).ConfigureAwait(true);
            PatchResult? preparedPatch = null;
            string? patchChainFailure = null;
            if (patchChain.Count > 0)
            {
                try
                {
                    // Validate every available external patch manifest before downloading
                    // any patch ZIP. A schema or ownership-policy change can therefore
                    // trigger the full-package fallback without first downloading a chain
                    // of payload archives that will never be applied.
                    var patchManifests = await DownloadAndPreflightPatchManifestsAsync(patchChain, current, latest).ConfigureAwait(true);

                    Report("Downloading update patches…", 16, $"{patchChain.Count} patch file(s)");
                    var patchArchives = new List<string>();
                    var totalPatchBytes = patchChain.Sum(p => (double)Math.Max(0L, p.Asset.Size));
                    double completedBytes = 0;
                    for (var i = 0; i < patchChain.Count; i++)
                    {
                        var patch = patchChain[i];
                        var archivePath = Path.Combine(_work, $"patch-{i + 1}.zip");
                        var baseCompleted = completedBytes;
                        await DownloadAssetAsync(patch.Asset, archivePath, (received, _) =>
                        {
                            var overall = totalPatchBytes <= 0 ? 1 : (baseCompleted + received) / totalPatchBytes;
                            Report($"Downloading patch {i + 1} of {patchChain.Count}…", 16 + (int)(overall * 40), patch.Asset.Name);
                        }).ConfigureAwait(true);
                        completedBytes += Math.Max(0L, patch.Asset.Size);
                        patchArchives.Add(archivePath);
                    }

                    // Embedded manifests from older releases can only be inspected after
                    // their ZIP is downloaded. All external manifests have already passed
                    // preflight at this point.
                    preparedPatch = await PreparePatchChainAsync(patchChain, patchArchives, patchManifests, current, latest, 60).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    // A patch chain is an optimization, never a reason to leave the game partially updated.
                    patchChainFailure = ex.Message;
                    Report(fallback is not null
                        ? "Patch chain unavailable; downloading the full package…"
                        : "Patch chain unavailable; checking available fallback…", 5, ex.Message);
                    foreach (var path in Directory.EnumerateFiles(_work, "patch-*.zip"))
                    {
                        try { File.Delete(path); } catch { }
                    }
                    foreach (var path in Directory.EnumerateFiles(_work, "patch-*-manifest.json"))
                    {
                        try { File.Delete(path); } catch { }
                    }
                }
            }

            if (preparedPatch is not null)
            {
                Report("Installing update…", 80);
                await ApplyPatchResultAsync(preparedPatch).ConfigureAwait(true);
                return;
            }

            // If the release has no complete package, a patch chain is the only
            // safe route. Never try to install a partial ZIP as though it were full.
            if (fallback is null)
            {
                var patchAsset = FindAsset(latest, $"TSC-win-x64-{versionText}-patch.zip");
                if (patchAsset is null)
                {
                    throw new InvalidDataException(
                        $"Release {latest.TagName} contains neither a full game ZIP nor a patch ZIP. " +
                        "Publish a full package, or publish a valid patch with its combined manifest.");
                }

                var reason = string.IsNullOrWhiteSpace(patchChainFailure)
                    ? "No complete patch chain was found from the installed version. The installed version may not match the patch's fromVersion, or one of the required patch ZIPs/manifests may be missing."
                    : $"Patch validation failed: {patchChainFailure}";
                var newline = Environment.NewLine;
                throw new InvalidDataException(
                    $"Release {latest.TagName} contains a patch ZIP but no full fallback package.{newline}{newline}" +
                    $"Installed version: {current}{newline}Target version: {latest.Version}{newline}{newline}" +
                    $"Reason: {reason}{newline}{newline}" +
                    "Check that the combined manifest's patch.fromVersion matches the installed version, patch.toVersion matches the target version, " +
                    "and every required patch ZIP plus its combined manifest exists on the GitHub releases. Add the full ZIP if you want a fallback.");
            }

            const string flavor = "Full";
            Report($"Downloading {flavor} game…", 6, fallback.Name);
            var packagePath = Path.Combine(_work, "game-package.zip");
            await DownloadAssetAsync(fallback, packagePath, (received, total) =>
            {
                var ratio = total > 0 ? (double)received / total : 0;
                Report($"Downloading {flavor} game…", 6 + (int)(ratio * 58), FormatBytes(received) + (total > 0 ? $" / {FormatBytes(total)}" : string.Empty));
            }).ConfigureAwait(true);

            PackageManifest? externalManifest = null;
            if (fallbackManifestAsset is not null)
            {
                var manifestPath = Path.Combine(_work, "package-manifest.json");
                Report("Downloading package manifest…", 65, fallbackManifestAsset.Name);
                await DownloadAssetAsync(fallbackManifestAsset, manifestPath, null).ConfigureAwait(true);
                externalManifest = await ReadPackageManifestAssetAsync(manifestPath, fallbackManifestAsset.Name, versionText, fallbackKind).ConfigureAwait(true);
            }

            Report("Verifying package…", 66);
            var packageStage = Path.Combine(_work, "package");
            Directory.CreateDirectory(packageStage);
            var package = await ExtractPackageAsync(packagePath, packageStage, versionText, fallbackKind, externalManifest).ConfigureAwait(true);

            Report("Installing game files…", 80);
            var oldState = await ReadStateAsync(GetUpdaterStatePath(StateFileName)).ConfigureAwait(true);
            var deletePaths = await FindObsoleteManagedPathsAsync(oldState, package.Manifest).ConfigureAwait(true);
            var installPlan = await BuildPackageInstallPlanAsync(package, oldState).ConfigureAwait(true);
            await ApplyTransactionAsync(installPlan.Writes, deletePaths, 82, 95).ConfigureAwait(true);

            var newState = new ManagedState
            {
                Version = versionText,
                Kind = package.Manifest.Kind,
                Files = installPlan.ManagedFiles
            };

            await SaveSkinStateFromPackageAsync(installPlan.ManagedFiles, versionText).ConfigureAwait(true);

            await WriteUpdaterStateAsync(StateFileName, JsonSerializer.Serialize(newState, JsonOptions)).ConfigureAwait(true);
            await ScheduleRestartAsync(latest).ConfigureAwait(true);
        }
        catch
        {
            if (!_restartScheduled)
            {
                try { if (Directory.Exists(_work)) Directory.Delete(_work, true); } catch { }
            }
            throw;
        }
    }

    private async Task WaitForGameAsync(int? pid)
    {
        if (pid is null) return;
        await Task.Run(() =>
        {
            try
            {
                using var process = Process.GetProcessById(pid.Value);
                process.WaitForExit();
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }).ConfigureAwait(true);
    }

    private async Task<List<ReleaseInfo>> FetchReleasesAsync()
    {
        var url = $"https://api.github.com/repos/{_options.Repository}/releases?per_page=100";
        using var response = await Client.GetAsync(url).ConfigureAwait(true);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(true);
        using var document = await JsonDocument.ParseAsync(stream).ConfigureAwait(true);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("GitHub returned an unexpected release list.");

        var result = new List<ReleaseInfo>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var tag = GetString(item, "tag_name");
            if (string.IsNullOrWhiteSpace(tag)) continue;
            var version = UpdateCheckServiceCompat.ParseVersion(tag);
            var assets = new List<ReleaseAsset>();
            if (item.TryGetProperty("assets", out var assetArray) && assetArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetArray.EnumerateArray())
                {
                    var name = GetString(asset, "name");
                    var downloadUrl = GetString(asset, "browser_download_url");
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(downloadUrl)) continue;
                    var size = asset.TryGetProperty("size", out var sizeValue) && sizeValue.TryGetInt64(out var n) ? n : -1;
                    assets.Add(new ReleaseAsset(name, downloadUrl, size, GetString(asset, "digest")));
                }
            }
            result.Add(new ReleaseInfo(
                tag,
                version,
                item.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True,
                item.TryGetProperty("prerelease", out var prerelease) && prerelease.ValueKind == JsonValueKind.True,
                assets));
        }
        return result.Where(r => r.Version is not null).OrderBy(r => r.Version).ToList();
    }

    private async Task<List<PatchRelease>> FindPatchChainAsync(List<ReleaseInfo> releases, Version current, ReleaseInfo latest, long fallbackSize)
    {
        var target = latest.Version;
        if (target is not null && target > current)
        {
            var directPatch = FindAsset(latest, $"TSC-win-x64-{target}-patch.zip");
            var directManifest = FindAsset(latest, GetPatchManifestAssetName(target.ToString()))
                ?? FindAsset(latest, GetReleaseManifestAssetName(target.ToString()));
            if (directPatch is not null && directManifest is not null && directPatch.Size >= 0 && directManifest.Size >= 0)
            {
                var directSize = (decimal)directPatch.Size + directManifest.Size;
                if (directSize <= fallbackSize)
                {
                    var manifestPath = Path.Combine(_work, "direct-target-patch-manifest.json");
                    try
                    {
                        await DownloadAssetAsync(directManifest, manifestPath, null).ConfigureAwait(true);
                        var metadata = await ReadPatchManifestAssetAsync(manifestPath, directManifest.Name, target.ToString()).ConfigureAwait(true);
                        if (metadata is not null &&
                            string.Equals(metadata.FromVersion, current.ToString(), StringComparison.Ordinal) &&
                            string.Equals(metadata.ToVersion, target.ToString(), StringComparison.Ordinal) &&
                            metadata.TargetManifest is not null &&
                            string.Equals(metadata.TargetManifest.Version, target.ToString(), StringComparison.Ordinal))
                        {
                            // Prefer the exact patch built from this installed version.
                            // This allows version jumps even when other releases are also
                            // present locally or on GitHub and their patches are unrelated.
                            return [new PatchRelease(current, target, latest, directPatch, directManifest, manifestPath)];
                        }
                    }
                    catch
                    {
                        // Fall through to the regular chain. The actual patch attempt
                        // below will capture and display the complete validation error.
                    }
                }
            }
        }

        return FindPatchChain(releases, current, target ?? current, fallbackSize);
    }

    private static List<PatchRelease> FindPatchChain(List<ReleaseInfo> releases, Version current, Version target, long fallbackSize)
    {
        // A patch-only GitHub release may contain just the target patch and its
        // combined manifest. The installed version does not need to have its own
        // release assets present: each patch manifest verifies its exact fromVersion.
        var chainReleases = releases
            .Where(r => r.Version is not null && r.Version.CompareTo(current) > 0 &&
                        r.Version.CompareTo(target) <= 0 && !r.IsDraft && !r.IsPrerelease)
            .OrderBy(r => r.Version)
            .ToList();
        if (chainReleases.Count == 0 || chainReleases[^1].Version is null || chainReleases[^1].Version!.CompareTo(target) != 0) return [];

        var chain = new List<PatchRelease>();
        var previousVersion = current;
        foreach (var release in chainReleases)
        {
            var version = release.Version!;
            var asset = FindAsset(release, $"TSC-win-x64-{version}-patch.zip");
            if (asset is null || asset.Size < 0) return [];
            // Prefer the old dedicated patch manifest when it exists. New releases
            // carry patch instructions inside their single combined release manifest.
            var manifestAsset = FindAsset(release, GetPatchManifestAssetName(version.ToString()))
                ?? FindAsset(release, GetReleaseManifestAssetName(version.ToString()));
            chain.Add(new PatchRelease(previousVersion, version, release, asset, manifestAsset));
            previousVersion = version;
        }
        var combinedSize = chain.Sum(p => (decimal)Math.Max(0L, p.Asset.Size) + (decimal)Math.Max(0L, p.ManifestAsset?.Size ?? 0L));
        return combinedSize <= fallbackSize ? chain : [];
    }

    private async Task<string> DownloadAssetAsync(ReleaseAsset asset, string outputPath, Action<long, long>? progress)
    {
        if (!Uri.TryCreate(asset.DownloadUrl, UriKind.Absolute, out var uri))
            throw new InvalidDataException($"The update source supplied an invalid asset location for {asset.Name}.");

        if (uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException($"Update asset '{asset.Name}' must be downloaded over HTTPS.");

        using var response = await Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(true);
        response.EnsureSuccessStatusCode();
        var inputStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(true);
        var total = response.Content.Headers.ContentLength ?? asset.Size;
        return await CopyAssetStreamAsync(inputStream, asset, outputPath, total, progress).ConfigureAwait(true);
    }

    private static async Task<string> CopyAssetStreamAsync(Stream input, ReleaseAsset asset, string outputPath, long total, Action<long, long>? progress)
    {
        await using var inputStream = input;
        await using var output = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long received = 0;
        int read;
        while ((read = await inputStream.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
            hash.AppendData(buffer, 0, read);
            received += read;
            progress?.Invoke(received, total);
        }
        await output.FlushAsync().ConfigureAwait(false);
        if (asset.Size >= 0 && received != asset.Size)
            throw new InvalidDataException($"Asset {asset.Name} has the wrong size (expected {asset.Size}, got {received}).");

        var digest = asset.Digest;
        if (!string.IsNullOrWhiteSpace(digest) && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            var actual = Convert.ToHexString(hash.GetHashAndReset());
            var expected = digest[7..];
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SHA-256 verification failed for {asset.Name}.");
        }
        progress?.Invoke(received, total);
        return outputPath;
    }

    private async Task<PreparedPackage> ExtractPackageAsync(string archivePath, string destination, string expectedVersion, string expectedKind, PackageManifest? externalManifest)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count > 50000) throw new InvalidDataException("Package has too many entries.");

        // Read embedded metadata before processing payloads so ownership is known even
        // when the manifest entry appears after files in the ZIP. Older packages may
        // still embed a schema-1 manifest; newer releases provide it as a separate asset.
        var manifest = externalManifest;
        if (manifest is null)
        {
            var embeddedManifest = archive.GetEntry(PackageManifestName)
                ?? throw new InvalidDataException("The package has no external or embedded manifest.");
            if (embeddedManifest.Length > 16 * 1024 * 1024)
                throw new InvalidDataException("Package manifest is unexpectedly large.");
            await using var manifestStream = embeddedManifest.Open();
            manifest = await JsonSerializer.DeserializeAsync<PackageManifest>(manifestStream, JsonOptions).ConfigureAwait(true);
        }

        ValidatePackageManifest(manifest, expectedVersion, expectedKind);

        var manifestFiles = new Dictionary<string, ManagedFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in manifest!.Files)
            manifestFiles.Add(spec.Path, spec);

        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        long totalExpanded = 0;
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var path = NormalizeArchivePath(entry.FullName);
            if (path.Equals(PackageManifestName, StringComparison.OrdinalIgnoreCase) ||
                path.Equals("version.txt", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("info.md", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!manifestFiles.ContainsKey(path))
            {
                // Legacy archives sometimes carried user-owned files that were not in
                // their manifest. Continue ignoring those paths, but reject unexpected
                // application payloads so the archive and manifest cannot drift apart.
                if (IsLegacyProtectedPath(path) || IsAlwaysProtectedPath(path)) continue;
                throw new InvalidDataException($"Package contains a file that is not listed in its manifest: {path}");
            }

            totalExpanded += entry.Length;
            if (totalExpanded > 8L * 1024 * 1024 * 1024)
                throw new InvalidDataException("Package expands beyond the allowed 8 GiB limit.");
            if (entry.Length > int.MaxValue) throw new InvalidDataException($"Package entry is too large: {path}");

            await using var input = entry.Open();
            using var memory = new MemoryStream((int)Math.Min(entry.Length, 16 * 1024 * 1024));
            await input.CopyToAsync(memory).ConfigureAwait(true);
            var bytes = memory.ToArray();
            if (!files.TryAdd(path, bytes))
                throw new InvalidDataException($"Package contains duplicate file path: {path}");

            var staged = ResolveSafePath(destination, path);
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            await File.WriteAllBytesAsync(staged, bytes).ConfigureAwait(true);
        }

        foreach (var pair in manifestFiles)
        {
            if (!files.TryGetValue(pair.Key, out var bytes))
                throw new InvalidDataException($"Package manifest entry is missing: {pair.Key}");
            if (bytes.LongLength != pair.Value.Size || !HashMatches(bytes, pair.Value.Sha256))
                throw new InvalidDataException($"Package file failed verification: {pair.Key}");
        }

        if (files.Count == 0) throw new InvalidDataException("Downloaded package contained no installable files.");
        return new PreparedPackage(manifest, files);
    }

    private async Task<List<PatchManifest?>> DownloadAndPreflightPatchManifestsAsync(List<PatchRelease> chain, Version current, ReleaseInfo latest)
    {
        var manifests = new List<PatchManifest?>(chain.Count);

        // Stage one: fetch all separate metadata assets. Do not start downloading patch
        // payload ZIPs until every available external manifest has been parsed.
        for (var i = 0; i < chain.Count; i++)
        {
            var patch = chain[i];
            var manifestAsset = patch.ManifestAsset;
            if (manifestAsset is null)
            {
                manifests.Add(null);
                continue;
            }

            var manifestPath = patch.ManifestPath;
            if (string.IsNullOrWhiteSpace(manifestPath))
            {
                manifestPath = Path.Combine(_work, $"patch-{i + 1}-manifest.json");
                Report($"Downloading patch metadata {i + 1} of {chain.Count}…", 6 + (int)(8.0 * (i + 1) / Math.Max(1, chain.Count)), manifestAsset.Name);
                await DownloadAssetAsync(manifestAsset, manifestPath, null).ConfigureAwait(true);
            }

            manifests.Add(await ReadPatchManifestAssetAsync(manifestPath, manifestAsset.Name, patch.Version.ToString()).ConfigureAwait(true));
        }

        // Stage two: validate the whole version chain and every external manifest's
        // structure, paths, target ownership, and patch-to-package metadata.
        var expectedFromVersion = current;
        for (var i = 0; i < chain.Count; i++)
        {
            var patch = chain[i];
            if (patch.FromVersion != expectedFromVersion)
            {
                throw new InvalidDataException(
                    $"Patch chain is incomplete before {patch.Release.TagName}: expected a patch from {expectedFromVersion}, " +
                    $"but the selected chain starts from {patch.FromVersion}.");
            }

            var manifest = manifests[i];
            if (manifest is not null)
                ValidatePatchManifestMetadata(manifest, patch, patch.FromVersion, patch.Version);

            expectedFromVersion = patch.Version;
        }

        if (latest.Version is null || expectedFromVersion != latest.Version)
            throw new InvalidDataException("The selected patch chain does not reach the latest release.");

        Report("Patch metadata verified…", 15, "Patch archives are safe to download.");
        return manifests;
    }

    private static void ValidatePatchManifestMetadata(PatchManifest manifest, PatchRelease patchRelease, Version expectedFromVersion, Version expectedToVersion)
    {
        if (manifest.SchemaVersion != 1 ||
            !string.Equals(manifest.FromVersion, expectedFromVersion.ToString(), StringComparison.Ordinal) ||
            !string.Equals(manifest.ToVersion, expectedToVersion.ToString(), StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Patch manifest {patchRelease.ManifestAsset?.Name ?? patchRelease.Asset.Name} has an unsupported structure " +
                "or does not match the selected incremental version chain.");
        }

        if (manifest.Files is null || manifest.DeletedFiles is null)
            throw new InvalidDataException($"Patch manifest for {patchRelease.Version} has an invalid file list.");

        ValidatePackageManifest(manifest.TargetManifest, manifest.ToVersion, "full");

        // The release API's asset size is available without downloading the ZIP, so
        // reject mismatched patch/manifest pairs during preflight where possible.
        if (manifest.AssetSize > 0 && patchRelease.Asset.Size >= 0 && manifest.AssetSize != patchRelease.Asset.Size)
        {
            throw new InvalidDataException(
                $"Patch ZIP {patchRelease.Asset.Name} does not match its combined manifest: " +
                $"expected {manifest.AssetSize} bytes, release metadata reports {patchRelease.Asset.Size}. " +
                "Rebuild the patch ZIP and manifest together, then replace both release assets.");
        }

        if (!string.IsNullOrWhiteSpace(manifest.AssetSha256) && !IsSha256Hex(manifest.AssetSha256))
            throw new InvalidDataException($"Patch manifest for {patchRelease.Version} contains an invalid patch SHA-256 value.");

        var releaseAssetDigest = patchRelease.Asset.Digest;
        if (!string.IsNullOrWhiteSpace(releaseAssetDigest) &&
            releaseAssetDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(manifest.AssetSha256) &&
            !releaseAssetDigest[7..].Equals(manifest.AssetSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Patch ZIP {patchRelease.Asset.Name} has a SHA-256 digest that disagrees with its combined manifest.");
        }

        var changedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            if (file is null || file.Size < 0 || !IsSha256Hex(file.Sha256) ||
                (!string.IsNullOrWhiteSpace(file.FromSha256) && !IsSha256Hex(file.FromSha256)))
            {
                throw new InvalidDataException($"Patch manifest for {patchRelease.Version} contains an invalid file entry.");
            }

            var path = NormalizeArchivePath(file.Path);
            file.Path = path;
            if (!changedPaths.Add(path))
                throw new InvalidDataException($"Patch manifest for {patchRelease.Version} contains duplicate path: {path}");

            var targetSpec = manifest.TargetManifest!.Files.FirstOrDefault(f =>
                string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
            if (targetSpec is null || !IsManagedFile(targetSpec))
                throw new InvalidDataException($"Patch attempts to change a path that is not application-managed by its target manifest: {path}");

            ValidateUpdatePolicy(targetSpec);
            if (targetSpec.Size != file.Size || !targetSpec.Sha256.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Patch metadata does not match the target manifest for: {path}");

            if (!string.IsNullOrWhiteSpace(file.Ownership) &&
                !file.Ownership.Equals(targetSpec.Ownership, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Patch ownership metadata does not match the target manifest for: {path}");
            }

            if (!string.IsNullOrWhiteSpace(file.UpdateMode) &&
                !file.UpdateMode.Equals(GetUpdateMode(targetSpec), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Patch update policy does not match the target manifest for: {path}");
            }
        }

        foreach (var deletion in manifest.DeletedFiles)
        {
            if (deletion is null ||
                (!string.IsNullOrWhiteSpace(deletion.FromSha256) && !IsSha256Hex(deletion.FromSha256)))
            {
                throw new InvalidDataException($"Patch manifest for {patchRelease.Version} contains an invalid deletion entry.");
            }

            var path = NormalizeArchivePath(deletion.Path);
            if (!changedPaths.Add(path))
                throw new InvalidDataException($"Patch manifest changes or deletes the same path more than once: {path}");
            if (!IsManagedPatchPath(path, deletion.Ownership, deletion.UpdateMode))
                throw new InvalidDataException($"Patch attempts to delete a path that is not application-managed: {path}");
            if (manifest.TargetManifest!.Files.Any(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Patch deletes a path that remains in its target manifest: {path}");
        }
    }

    private async Task<PatchResult> PreparePatchChainAsync(List<PatchRelease> chain, List<string> archives, List<PatchManifest?> preflightManifests, Version current, ReleaseInfo latest, int initialPercent)
    {
        var stateHashes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var finalWrites = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var finalDeletes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unmanagedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        PackageManifest? targetManifest = null;
        var previousVersion = current;

        for (var i = 0; i < chain.Count; i++)
        {
            var patchRelease = chain[i];
            Report($"Verifying patch {i + 1} of {chain.Count}…", initialPercent + (i * 5));
            using var archive = ZipFile.OpenRead(archives[i]);
            PatchManifest? manifest = i < preflightManifests.Count ? preflightManifests[i] : null;
            if (manifest is null)
            {
                // Backward compatibility for old releases that stored patch-manifest.json
                // inside the patch ZIP, or whose external asset was an older package-only manifest.
                var manifestEntry = archive.GetEntry(PatchManifestName) ?? throw new InvalidDataException($"Patch {patchRelease.Asset.Name} has no patch entry in its external release manifest or embedded {PatchManifestName}.");
                await using var stream = manifestEntry.Open();
                manifest = await JsonSerializer.DeserializeAsync<PatchManifest>(stream, JsonOptions).ConfigureAwait(true)
                    ?? throw new InvalidDataException("Patch manifest is empty.");
            }
            if (manifest.SchemaVersion != 1 || !string.Equals(manifest.FromVersion, previousVersion.ToString(), StringComparison.Ordinal) ||
                !string.Equals(manifest.ToVersion, patchRelease.Version.ToString(), StringComparison.Ordinal))
                throw new InvalidDataException($"Patch version chain mismatch in {patchRelease.Asset.Name}.");
            if (manifest.Files is null || manifest.DeletedFiles is null)
                throw new InvalidDataException("Patch manifest has an invalid file list.");
            ValidatePackageManifest(manifest.TargetManifest, manifest.ToVersion, "full");

            // New combined release manifests include the size and SHA-256 of the exact
            // patch ZIP they describe. This detects accidentally mixed release assets
            // before trying to apply individual files. Older manifests remain supported.
            var patchArchiveInfo = new FileInfo(archives[i]);
            if (manifest.AssetSize > 0 && patchArchiveInfo.Length != manifest.AssetSize)
                throw new InvalidDataException($"Patch ZIP {patchRelease.Asset.Name} does not match its combined manifest: expected {manifest.AssetSize} bytes, got {patchArchiveInfo.Length}. Rebuild the patch ZIP and manifest together, then replace both release assets.");
            if (!string.IsNullOrWhiteSpace(manifest.AssetSha256))
            {
                await using var patchHashStream = new FileStream(archives[i], FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
                var actualPatchHash = Convert.ToHexString(await SHA256.HashDataAsync(patchHashStream).ConfigureAwait(true));
                if (!actualPatchHash.Equals(manifest.AssetSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Patch ZIP {patchRelease.Asset.Name} does not match the SHA-256 in its combined manifest. Rebuild the patch ZIP and manifest together, then replace both release assets.");
            }

            // ZIP paths are conventionally separated with '/', but archives created by
            // some Windows tooling may expose '\' separators. The release builder's
            // validator normalizes both forms, so the updater must do the same or it can
            // falsely report that valid payloads such as files/data/TSC.dll are missing.
            var payloads = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                var entryPath = entry.FullName.Replace('\\', '/');
                if (!entryPath.StartsWith("files/", StringComparison.OrdinalIgnoreCase)) continue;

                var payloadPath = NormalizeArchivePath(entryPath["files/".Length..]);
                if (!payloads.TryAdd(payloadPath, entry))
                    throw new InvalidDataException($"Patch ZIP {patchRelease.Asset.Name} contains duplicate payload path 'files/{payloadPath}'.");
            }

            var patchPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in manifest.Files)
            {
                if (file is null || file.Size < 0 || !IsSha256Hex(file.Sha256) ||
                    (!string.IsNullOrWhiteSpace(file.FromSha256) && !IsSha256Hex(file.FromSha256)))
                    throw new InvalidDataException("Patch manifest contains an invalid file entry.");
                var path = NormalizeArchivePath(file.Path);
                if (!patchPaths.Add(path))
                    throw new InvalidDataException($"Patch manifest contains duplicate path: {path}");
                var targetSpec = manifest.TargetManifest!.Files.FirstOrDefault(f =>
                    string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
                if (targetSpec is null || !IsManagedFile(targetSpec))
                    throw new InvalidDataException($"Patch attempts to change a path that is not application-managed by its target manifest: {path}");
                ValidateUpdatePolicy(targetSpec);
                if (targetSpec.Size != file.Size || !targetSpec.Sha256.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Patch metadata does not match the target manifest for: {path}");
                if (!payloads.TryGetValue(path, out var payload))
                {
                    var matchingArchiveEntries = archive.Entries
                        .Where(e => !string.IsNullOrEmpty(e.Name))
                        .Select(e => e.FullName.Replace('\\', '/'))
                        .Where(name => name.Contains(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase))
                        .Take(8)
                        .ToArray();
                    var entryDetails = matchingArchiveEntries.Length == 0
                        ? "none"
                        : string.Join(", ", matchingArchiveEntries);
                    throw new InvalidDataException(
                        $"Patch ZIP/manifest mismatch: {patchRelease.Asset.Name} is missing the required payload 'files/{path}' listed by its combined manifest. " +
                        $"The ZIP contains {payloads.Count} recognized files/ payload(s); archive entries matching '{Path.GetFileName(path)}': {entryDetails}. " +
                        "Rebuild the patch ZIP and combined manifest together, then replace both release assets.");
                }
                if (payload.Length > int.MaxValue) throw new InvalidDataException($"Patch file is too large: {path}");
                await using var payloadStream = payload.Open();
                using var memory = new MemoryStream((int)Math.Min(payload.Length, 16 * 1024 * 1024));
                await payloadStream.CopyToAsync(memory).ConfigureAwait(true);
                var bytes = memory.ToArray();
                if (bytes.LongLength != file.Size || !HashMatches(bytes, file.Sha256))
                    throw new InvalidDataException($"Patch file failed verification: {path}");

                var currentHash = await GetCurrentHashAsync(path, stateHashes).ConfigureAwait(true);
                var updateMode = GetUpdateMode(targetSpec);
                if (currentHash is not null && currentHash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    // Already at this step's target state; tolerate interrupted/manual reuse.
                    stateHashes[path] = file.Sha256;
                    finalWrites.Remove(path);
                    finalDeletes.Remove(path);
                    continue;
                }

                if (updateMode == "install-if-missing" && currentHash is not null)
                {
                    unmanagedPaths.Add(path);
                    stateHashes[path] = currentHash;
                    continue;
                }

                if (updateMode == "replace-if-unmodified" && currentHash is not null &&
                    !string.Equals(currentHash, file.FromSha256, StringComparison.OrdinalIgnoreCase))
                {
                    // A user changed this file after it was installed. Keep it and stop
                    // claiming ownership so a later obsolete-file cleanup cannot remove it.
                    unmanagedPaths.Add(path);
                    stateHashes[path] = currentHash;
                    continue;
                }

                if (updateMode == "replace" && !string.IsNullOrWhiteSpace(file.FromSha256) &&
                    !string.Equals(currentHash, file.FromSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Installed file does not match the expected patch base: {path}");
                if (updateMode == "replace" && string.IsNullOrWhiteSpace(file.FromSha256) && currentHash is not null)
                    throw new InvalidDataException($"Patch expected new file {path}, but it already exists with different content.");

                stateHashes[path] = file.Sha256;
                finalWrites[path] = bytes;
                finalDeletes.Remove(path);
            }

            foreach (var deletion in manifest.DeletedFiles)
            {
                if (deletion is null || (!string.IsNullOrWhiteSpace(deletion.FromSha256) && !IsSha256Hex(deletion.FromSha256)))
                    throw new InvalidDataException("Patch manifest contains an invalid deletion entry.");
                var path = NormalizeArchivePath(deletion.Path);
                if (!patchPaths.Add(path))
                    throw new InvalidDataException($"Patch manifest changes or deletes the same path more than once: {path}");
                if (!IsManagedPatchPath(path, deletion.Ownership, deletion.UpdateMode))
                    throw new InvalidDataException($"Patch attempts to delete a path that is not application-managed: {path}");
                var currentHash = await GetCurrentHashAsync(path, stateHashes).ConfigureAwait(true);
                if (currentHash is not null &&
                    (string.IsNullOrWhiteSpace(deletion.FromSha256) ||
                     !currentHash.Equals(deletion.FromSha256, StringComparison.OrdinalIgnoreCase)))
                {
                    // Never remove a file without a known base hash or one that no
                    // longer matches the updater's last installed copy; it may contain
                    // user edits or may not have been owned by the updater at all.
                    unmanagedPaths.Add(path);
                    stateHashes[path] = currentHash;
                    continue;
                }
                stateHashes[path] = null;
                finalWrites.Remove(path);
                finalDeletes.Add(path);
            }

            targetManifest = manifest.TargetManifest;
            previousVersion = patchRelease.Version;
        }

        if (targetManifest is null || latest.Version is null || previousVersion.CompareTo(latest.Version) != 0)
            throw new InvalidDataException("The patch chain does not reach the latest release.");

        var managedFiles = new List<ManagedFile>();
        foreach (var spec in targetManifest!.Files)
        {
            if (unmanagedPaths.Contains(spec.Path)) continue;
            var currentHash = await GetCurrentHashAsync(spec.Path, stateHashes).ConfigureAwait(true);
            if (currentHash is null)
                throw new InvalidDataException($"Patch cannot restore a missing unchanged file without a full package: {spec.Path}");
            if (currentHash.Equals(spec.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                managedFiles.Add(spec);
                continue;
            }

            if (GetUpdateMode(spec) == "replace")
                throw new InvalidDataException($"Patch does not contain the payload needed to restore a modified application file: {spec.Path}");

            // User-modifiable files that were not part of this patch may have local
            // edits. Preserve them, and do not claim ownership until they match again.
            unmanagedPaths.Add(spec.Path);
        }

        var workOutput = Path.Combine(_work, "patch-output");
        Directory.CreateDirectory(workOutput);
        foreach (var pair in finalWrites)
        {
            var output = ResolveSafePath(workOutput, pair.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            await File.WriteAllBytesAsync(output, pair.Value).ConfigureAwait(true);
        }
        return new PatchResult(targetManifest, finalDeletes, finalWrites, managedFiles);
    }

    private async Task<string?> GetCurrentHashAsync(string path, Dictionary<string, string?> stateHashes)
    {
        if (stateHashes.TryGetValue(path, out var value)) return value;
        var localPath = ResolveSafePath(_root, path);
        if (!File.Exists(localPath))
        {
            stateHashes[path] = null;
            return null;
        }
        await using var stream = File.OpenRead(localPath);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream).ConfigureAwait(true));
        stateHashes[path] = hash;
        return hash;
    }

    private async Task ApplyPatchResultAsync(PatchResult result)
    {
        Report("Applying patch files…", 82);
        var writes = new Dictionary<string, byte[]>(result.FinalWrites, StringComparer.OrdinalIgnoreCase);
        var deletes = result.Deletions.ToHashSet(StringComparer.OrdinalIgnoreCase);
        await ApplyTransactionAsync(writes, deletes, 83, 94).ConfigureAwait(true);
        var newState = new ManagedState
        {
            Version = result.Manifest.Version,
            Kind = "patch",
            Files = result.ManagedFiles
        };
        await WriteUpdaterStateAsync(StateFileName, JsonSerializer.Serialize(newState, JsonOptions)).ConfigureAwait(true);
        var skinFiles = newState.Files.Where(f => IsBundledSkinPath(f.Path)).ToList();
        await WriteUpdaterStateAsync(SkinStateFileName, JsonSerializer.Serialize(new SkinState
        {
            Version = result.Manifest.Version,
            Commit = null,
            Files = skinFiles.Select(f => f.Path).ToList()
        }, JsonOptions)).ConfigureAwait(true);
        var targetRelease = new ReleaseInfo(result.Manifest.Version, UpdateCheckServiceCompat.ParseVersion(result.Manifest.Version), false, false, []);
        await ScheduleRestartAsync(targetRelease).ConfigureAwait(true);
    }

    private async Task ApplyTransactionAsync(Dictionary<string, byte[]> writes, HashSet<string> deletions, int startPercent, int endPercent)
    {
        var actualWrites = writes.Where(p => !IsAlwaysProtectedPath(p.Key) &&
            !p.Key.Equals(StateFileName, StringComparison.OrdinalIgnoreCase) && !p.Key.Equals(SkinStateFileName, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(p => NormalizeArchivePath(p.Key), p => p.Value, StringComparer.OrdinalIgnoreCase);
        var actualDeletes = deletions.Where(p => !IsAlwaysProtectedPath(p) &&
            !p.Equals(StateFileName, StringComparison.OrdinalIgnoreCase) && !p.Equals(SkinStateFileName, StringComparison.OrdinalIgnoreCase))
            .Select(NormalizeArchivePath).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var backup = Path.Combine(_work, "rollback");
        Directory.CreateDirectory(backup);
        var touched = new List<(string Destination, string? Backup, bool Existed)>();
        var operations = actualWrites.Count + actualDeletes.Count;
        var done = 0;
        try
        {
            foreach (var pair in actualWrites)
            {
                var destination = ResolveSafePath(_root, pair.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                string? backupPath = null;
                var existed = File.Exists(destination);
                if (existed)
                {
                    backupPath = ResolveSafePath(backup, pair.Key);
                    Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
                    File.Copy(destination, backupPath, true);
                }
                touched.Add((destination, backupPath, existed));
                await File.WriteAllBytesAsync(destination, pair.Value).ConfigureAwait(true);
                done++;
                Report("Installing game files…", startPercent + (operations == 0 ? 0 : done * (endPercent - startPercent) / operations), pair.Key);
            }

            foreach (var relative in actualDeletes)
            {
                var destination = ResolveSafePath(_root, relative);
                var existed = File.Exists(destination);
                string? backupPath = null;
                if (existed)
                {
                    backupPath = ResolveSafePath(backup, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
                    File.Copy(destination, backupPath, true);
                    File.Delete(destination);
                }
                touched.Add((destination, backupPath, existed));
                done++;
                Report("Removing obsolete files…", startPercent + (operations == 0 ? 0 : done * (endPercent - startPercent) / operations), relative);
            }
        }
        catch
        {
            Report("Rolling back failed update…", startPercent);
            foreach (var item in touched.AsEnumerable().Reverse())
            {
                try
                {
                    if (item.Existed && item.Backup is not null && File.Exists(item.Backup))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
                        File.Copy(item.Backup, item.Destination, true);
                    }
                    else if (File.Exists(item.Destination)) File.Delete(item.Destination);
                }
                catch { }
            }
            throw;
        }
    }

    private async Task<PackageInstallPlan> BuildPackageInstallPlanAsync(PreparedPackage package, ManagedState? oldState)
    {
        var previousFiles = new Dictionary<string, ManagedFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var previousFile in oldState?.Files ?? [])
        {
            if (previousFile is null) continue;
            try { previousFiles[NormalizeArchivePath(previousFile.Path)] = previousFile; }
            catch (InvalidDataException) { /* Ignore corrupt legacy state entries; never use them to authorize a write. */ }
        }
        var writes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var managedFiles = new List<ManagedFile>();

        foreach (var spec in package.Manifest.Files)
        {
            if (!IsManagedFile(spec)) continue;
            ValidateUpdatePolicy(spec);
            if (!package.Files.TryGetValue(spec.Path, out var bytes))
                throw new InvalidDataException($"Verified package payload is missing: {spec.Path}");

            var mode = GetUpdateMode(spec);
            var destination = ResolveSafePath(_root, spec.Path);
            var exists = File.Exists(destination);
            var shouldWrite = mode == "replace" || !exists;
            var shouldManage = true;
            string? currentHash = null;
            if (exists && (mode != "replace" || IsLegacyProtectedPath(spec.Path)))
            {
                await using var stream = File.OpenRead(destination);
                currentHash = Convert.ToHexString(await SHA256.HashDataAsync(stream).ConfigureAwait(true));
            }

            if (mode == "replace" && exists && IsLegacyProtectedPath(spec.Path))
            {
                // A newly owned path inside a legacy user-data folder may collide
                // with a user's existing file. Only take it over when it already
                // matches the package or the old updater state proves TSC managed it.
                var wasManaged = previousFiles.TryGetValue(spec.Path, out var previous) && IsManagedFile(previous);
                var alreadyAtTarget = currentHash!.Equals(spec.Sha256, StringComparison.OrdinalIgnoreCase);
                shouldWrite = wasManaged && !alreadyAtTarget;
                shouldManage = wasManaged || alreadyAtTarget;
            }

            if (mode == "replace-if-unmodified" && exists)
            {
                shouldWrite = false;
                if (currentHash is not null && currentHash.Equals(spec.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    shouldManage = true;
                }
                else if (previousFiles.TryGetValue(spec.Path, out var previousPolicyFile) && IsManagedFile(previousPolicyFile) &&
                         !string.IsNullOrWhiteSpace(previousPolicyFile.Sha256) && currentHash is not null)
                {
                    shouldWrite = currentHash.Equals(previousPolicyFile.Sha256, StringComparison.OrdinalIgnoreCase);
                    shouldManage = shouldWrite;
                }
                else
                {
                    shouldManage = false;
                }
            }
            else if (mode == "install-if-missing" && exists)
            {
                shouldWrite = false;
                shouldManage = currentHash is not null && currentHash.Equals(spec.Sha256, StringComparison.OrdinalIgnoreCase);
            }

            if (shouldWrite)
                writes[spec.Path] = bytes;
            if (shouldManage)
                managedFiles.Add(spec);
            // A pre-existing user-modified file is intentionally not added to the
            // managed state. Future updates will leave it alone, including cleanup.
        }

        return new PackageInstallPlan(writes, managedFiles);
    }

    private async Task<HashSet<string>> FindObsoleteManagedPathsAsync(ManagedState? oldState, PackageManifest newManifest)
    {
        var newPaths = newManifest.Files.Where(IsManagedFile)
            .Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in oldState?.Files ?? [])
        {
            if (file is null || !IsManagedFile(file) || string.IsNullOrWhiteSpace(file.Sha256)) continue;
            string path;
            try { path = NormalizeArchivePath(file.Path); }
            catch (InvalidDataException) { continue; }
            if (newPaths.Contains(path)) continue;
            var localPath = ResolveSafePath(_root, path);
            if (!File.Exists(localPath)) continue;
            await using var stream = File.OpenRead(localPath);
            var currentHash = Convert.ToHexString(await SHA256.HashDataAsync(stream).ConfigureAwait(true));
            if (currentHash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                result.Add(path);
        }
        return result;
    }

    private async Task SaveSkinStateAsync(IEnumerable<string> currentPaths, string? commit, string version)
    {
        var state = new SkinState { Version = version, Commit = commit, Files = currentPaths.Where(IsBundledSkinPath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList() };
        await WriteUpdaterStateAsync(SkinStateFileName, JsonSerializer.Serialize(state, JsonOptions)).ConfigureAwait(true);
    }

    private async Task SaveSkinStateFromPackageAsync(IEnumerable<ManagedFile> files, string version)
    {
        await SaveSkinStateAsync(files.Where(f => IsManagedFile(f) && IsBundledSkinPath(f.Path)).Select(f => f.Path), null, version).ConfigureAwait(true);
    }

    private static string GetUpdaterStatePath(string fileName) =>
        Path.Combine(TSC.UserDataPaths.RootDirectory, "State", "Updater", fileName);

    private async Task WriteUpdaterStateAsync(string fileName, string contents)
    {
        var path = GetUpdaterStatePath(fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, contents).ConfigureAwait(true);
    }

    private static async Task<ManagedState?> ReadStateAsync(string path)
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<ManagedState>(await File.ReadAllTextAsync(path).ConfigureAwait(true), JsonOptions); }
        catch { return null; }
    }

    private async Task ScheduleRestartAsync(ReleaseInfo target)
    {
        // The updater runs from a temporary copy of the selected backend host, so its
        // application files are not locked when the root launcher restarts the game.
        var scriptPath = Path.Combine(_work, "finish-update.ps1");
        var script = "param([int]$UpdaterProcessId,[string]$InstallRoot,[string]$WorkRoot)\n" +
                     "$ErrorActionPreference = 'Stop'\n" +
                     "while (Get-Process -Id $UpdaterProcessId -ErrorAction SilentlyContinue) { Start-Sleep -Milliseconds 250 }\n" +
                     "$legacyUpdater = Join-Path $InstallRoot 'updater'\n" +
                     "if (Test-Path -LiteralPath $legacyUpdater) { Remove-Item -LiteralPath $legacyUpdater -Recurse -Force -ErrorAction SilentlyContinue }\n" +
                     "$nextUpdater = Join-Path $InstallRoot 'updater.next'\n" +
                     "$oldUpdater = Join-Path $InstallRoot 'updater.old'\n" +
                     "if (Test-Path -LiteralPath $nextUpdater) { Remove-Item -LiteralPath $nextUpdater -Recurse -Force -ErrorAction SilentlyContinue }\n" +
                     "if (Test-Path -LiteralPath $oldUpdater) { Remove-Item -LiteralPath $oldUpdater -Recurse -Force -ErrorAction SilentlyContinue }\n" +
                     "$game = Join-Path $InstallRoot 'TSC.exe'\n" +
                     "if (Test-Path -LiteralPath $game) { Start-Process -FilePath $game -WorkingDirectory $InstallRoot }\n" +
                     "Start-Sleep -Milliseconds 350\n" +
                     "Remove-Item -LiteralPath $WorkRoot -Recurse -Force -ErrorAction SilentlyContinue\n";
        await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).ConfigureAwait(true);

        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell)) powershell = "powershell.exe";
        var start = new ProcessStartInfo { FileName = powershell, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-ExecutionPolicy"); start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-File"); start.ArgumentList.Add(scriptPath);
        start.ArgumentList.Add("-UpdaterProcessId"); start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add("-InstallRoot"); start.ArgumentList.Add(_root);
        start.ArgumentList.Add("-WorkRoot"); start.ArgumentList.Add(_work);
        _ = Process.Start(start) ?? throw new InvalidOperationException("Could not start the update handoff process.");
        _restartScheduled = true;
        Report("Restarting TSC…", 99, $"Installed {target.TagName}");
    }

    private static ReleaseAsset? FindAsset(ReleaseInfo release, string name) => release.Assets.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
    private static string GetReleaseManifestAssetName(string version) => $"TSC-win-x64-{version}-manifest.json";
    private static string GetPatchManifestAssetName(string version) => $"TSC-win-x64-{version}-patch-manifest.json";

    private async Task<PackageManifest?> ReadPackageManifestAssetAsync(string path, string assetName, string expectedVersion, string expectedKind)
    {
        var info = new FileInfo(path);
        if (info.Length > 16 * 1024 * 1024) throw new InvalidDataException($"Manifest asset {assetName} is unexpectedly large.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        using var document = await JsonDocument.ParseAsync(stream).ConfigureAwait(true);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"Manifest asset {assetName} is not a JSON object.");
        if (root.TryGetProperty("full", out _))
        {
            var combined = root.Deserialize<ReleaseManifest>(JsonOptions)
                ?? throw new InvalidDataException($"Release manifest {assetName} is empty.");
            if (combined.SchemaVersion != 2 || !string.Equals(combined.Version, expectedVersion, StringComparison.Ordinal))
                throw new InvalidDataException($"Release manifest {assetName} has the wrong schema or version.");
            var selected = combined.Full;
            if (selected is null)
                throw new InvalidDataException($"Release manifest {assetName} does not describe the full package.");
            if (!string.Equals(selected.Version, expectedVersion, StringComparison.Ordinal) ||
                !string.Equals(selected.Kind, expectedKind, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Release manifest {assetName} contains invalid {expectedKind} package metadata.");
            return selected;
        }

        // Schema v1 package manifests were stored directly as separate release assets.
        var legacy = root.Deserialize<PackageManifest>(JsonOptions)
            ?? throw new InvalidDataException($"Package manifest {assetName} is empty.");
        return string.Equals(legacy.Version, expectedVersion, StringComparison.Ordinal) &&
               string.Equals(legacy.Kind, expectedKind, StringComparison.OrdinalIgnoreCase)
            ? legacy
            : null;
    }

    private static async Task<PatchManifest?> ReadPatchManifestAssetAsync(string path, string assetName, string expectedVersion)
    {
        var info = new FileInfo(path);
        if (info.Length > 16 * 1024 * 1024) throw new InvalidDataException($"Manifest asset {assetName} is unexpectedly large.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        using var document = await JsonDocument.ParseAsync(stream).ConfigureAwait(true);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"Manifest asset {assetName} is not a JSON object.");
        if (root.TryGetProperty("patch", out var patchElement))
        {
            if (!HasManifestSchemaVersion(root, 2) ||
                !root.TryGetProperty("version", out var combinedVersionElement) ||
                combinedVersionElement.ValueKind != JsonValueKind.String ||
                !string.Equals(combinedVersionElement.GetString(), expectedVersion, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Release manifest {assetName} has an unsupported schema or version.");
            }
            if (patchElement.ValueKind != JsonValueKind.Object || !HasManifestSchemaVersion(patchElement, 1))
                throw new InvalidDataException($"Release manifest {assetName} contains an unsupported patch manifest schema.");

            var hasCombinedTarget = root.TryGetProperty("full", out var fullElement) && fullElement.ValueKind == JsonValueKind.Object;
            if (hasCombinedTarget)
                ValidatePackageManifestJsonStructure(fullElement, $"full package section in {assetName}");
            ValidatePatchManifestJsonStructure(patchElement, assetName, hasCombinedTarget);

            var combined = root.Deserialize<ReleaseManifest>(JsonOptions)
                ?? throw new InvalidDataException($"Release manifest {assetName} is empty.");
            var patch = combined.Patch
                ?? throw new InvalidDataException($"Release manifest {assetName} does not contain patch instructions for the published patch ZIP.");
            patch.TargetManifest ??= combined.Full;
            return patch;
        }
        if (root.TryGetProperty("fromVersion", out _) && root.TryGetProperty("toVersion", out _))
        {
            if (!HasManifestSchemaVersion(root, 1))
                throw new InvalidDataException($"Patch manifest {assetName} has an unsupported or missing schema version.");
            ValidatePatchManifestJsonStructure(root, assetName, false);
            return root.Deserialize<PatchManifest>(JsonOptions)
                ?? throw new InvalidDataException($"Patch manifest {assetName} is empty.");
        }

        // Some legacy releases exposed only a package manifest as a separate asset,
        // while keeping the actual patch instructions inside the patch ZIP. Recognize
        // that exact legacy shape; do not silently treat an unknown/new manifest schema
        // as an embedded-manifest release, since that would postpone detecting a format
        // mismatch until after downloading the large patch payload.
        if (root.TryGetProperty("version", out _) &&
            root.TryGetProperty("kind", out _) &&
            root.TryGetProperty("files", out _))
        {
            ValidatePackageManifestJsonStructure(root, assetName);
            var legacyPackageManifest = root.Deserialize<PackageManifest>(JsonOptions)
                ?? throw new InvalidDataException($"Legacy package manifest {assetName} is empty.");
            var version = expectedVersion;
            if (!string.Equals(legacyPackageManifest.Kind, "full", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(legacyPackageManifest.Kind, "minimal", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Legacy package manifest {assetName} has an unsupported package kind.");
            }
            ValidatePackageManifest(legacyPackageManifest, version, legacyPackageManifest.Kind);
            return null;
        }

        throw new InvalidDataException($"Patch manifest {assetName} uses an unsupported or unrecognized structure.");
    }

    private static bool HasManifestSchemaVersion(JsonElement element, int expected) =>
        element.TryGetProperty("schemaVersion", out var version) &&
        version.ValueKind == JsonValueKind.Number &&
        version.TryGetInt32(out var actual) && actual == expected;

    private static void ValidatePackageManifestJsonStructure(JsonElement element, string description)
    {
        if (element.ValueKind != JsonValueKind.Object || !HasManifestSchemaVersion(element, 1) ||
            !HasStringProperty(element, "version") || !HasStringProperty(element, "kind") ||
            !HasArrayProperty(element, "files"))
        {
            throw new InvalidDataException($"Package manifest {description} is missing required fields or uses an unsupported schema.");
        }
    }

    private static void ValidatePatchManifestJsonStructure(JsonElement element, string description, bool hasSiblingTargetManifest)
    {
        if (element.ValueKind != JsonValueKind.Object || !HasManifestSchemaVersion(element, 1) ||
            !HasStringProperty(element, "fromVersion") || !HasStringProperty(element, "toVersion") ||
            !HasArrayProperty(element, "files") || !HasArrayProperty(element, "deletedFiles"))
        {
            throw new InvalidDataException($"Patch manifest {description} is missing required fields or uses an unsupported schema.");
        }

        if (element.TryGetProperty("targetManifest", out var targetManifest))
            ValidatePackageManifestJsonStructure(targetManifest, $"target package section in {description}");
        else if (!hasSiblingTargetManifest)
            throw new InvalidDataException($"Patch manifest {description} does not include its target package manifest.");
    }

    private static bool HasStringProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String;

    private static bool HasArrayProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array;

    private static async Task<T> ReadJsonAssetAsync<T>(string path, string assetName) where T : class
    {
        var info = new FileInfo(path);
        if (info.Length > 16 * 1024 * 1024) throw new InvalidDataException($"Manifest asset {assetName} is unexpectedly large.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions).ConfigureAwait(true)
            ?? throw new InvalidDataException($"Manifest asset {assetName} is empty or invalid.");
    }

    private void Report(string status, int percent, string? detail = null) => _progress(status, Math.Clamp(percent, 0, 100), detail);

    private static void ValidatePackageManifest(PackageManifest? manifest, string expectedVersion, string expectedKind)
    {
        if (manifest is null || manifest.SchemaVersion != 1 ||
            !string.Equals(manifest.Version, expectedVersion, StringComparison.Ordinal) ||
            !string.Equals(manifest.Kind, expectedKind, StringComparison.OrdinalIgnoreCase) ||
            manifest.Files is null)
            throw new InvalidDataException("The package manifest version, type, or structure is invalid.");

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            if (file is null) throw new InvalidDataException("Package manifest contains an empty file entry.");
            var path = NormalizeArchivePath(file.Path);
            file.Path = path;
            if (file.Size < 0 || !IsSha256Hex(file.Sha256))
                throw new InvalidDataException($"Package manifest contains invalid size or SHA-256 metadata for: {path}");
            if (!IsManagedFile(file))
                throw new InvalidDataException($"Package manifest includes a protected, user-data, or unsupported path: {path}");
            ValidateUpdatePolicy(file);
            if (!paths.Add(path))
                throw new InvalidDataException($"Package manifest contains duplicate path: {path}");
        }
    }

    private static bool IsManagedFile(ManagedFile file)
    {
        if (IsAlwaysProtectedPath(file.Path)) return false;
        if (string.IsNullOrWhiteSpace(file.Ownership))
            return !IsLegacyProtectedPath(file.Path);

        return file.Ownership.Equals("application", StringComparison.OrdinalIgnoreCase) ||
               file.Ownership.Equals("user-modifiable", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsManagedPatchPath(string path, string? ownership, string? updateMode)
    {
        if (IsAlwaysProtectedPath(path)) return false;
        if (string.IsNullOrWhiteSpace(ownership)) return !IsLegacyProtectedPath(path);
        if (ownership.Equals("application", StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrWhiteSpace(updateMode) || updateMode.Equals("replace", StringComparison.OrdinalIgnoreCase);
        if (ownership.Equals("user-modifiable", StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrWhiteSpace(updateMode) ||
                   updateMode.Equals("replace-if-unmodified", StringComparison.OrdinalIgnoreCase) ||
                   updateMode.Equals("install-if-missing", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    private static void ValidateUpdatePolicy(ManagedFile file)
    {
        if (string.IsNullOrWhiteSpace(file.Ownership)) return; // Legacy manifest.
        var ownership = file.Ownership.ToLowerInvariant();
        var updateMode = GetUpdateMode(file);
        if (ownership == "application" && updateMode != "replace")
            throw new InvalidDataException($"Application-owned file '{file.Path}' must use updateMode 'replace'.");
        if (ownership == "user-modifiable" && updateMode is not ("replace-if-unmodified" or "install-if-missing"))
            throw new InvalidDataException($"User-modifiable file '{file.Path}' has an unsupported update mode '{updateMode}'.");
        if (ownership is not ("application" or "user-modifiable"))
            throw new InvalidDataException($"File '{file.Path}' has unsupported ownership '{file.Ownership}'. User data and generated files must not be shipped as managed package files.");
    }

    private static string GetUpdateMode(ManagedFile file)
    {
        if (string.IsNullOrWhiteSpace(file.Ownership)) return "replace";
        if (!string.IsNullOrWhiteSpace(file.UpdateMode)) return file.UpdateMode.ToLowerInvariant();
        return file.Ownership.Equals("user-modifiable", StringComparison.OrdinalIgnoreCase)
            ? "replace-if-unmodified"
            : "replace";
    }

    private static bool IsAlwaysProtectedPath(string path)
    {
        var normalized = path.Replace('\\', '/');
        var parts = normalized.Split('/');
        if (parts.Length == 1)
        {
            string[] protectedFiles = ["gameconfig.json", "keybinds.json", "tsc_crash.log", "info.md", "version.txt", StateFileName, SkinStateFileName];
            if (protectedFiles.Contains(parts[0], StringComparer.OrdinalIgnoreCase)) return true;
        }
        if (parts.Length >= 3 && parts[0].Equals("skins", StringComparison.OrdinalIgnoreCase) &&
            parts[^1].Equals("skinSettings.json", StringComparison.OrdinalIgnoreCase)) return true;
        return parts.Length >= 2 &&
               parts[0].Equals("tools", StringComparison.OrdinalIgnoreCase) &&
               parts[^1].Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase);
    }

    // This is intentionally only a compatibility fallback for manifests created
    // before per-file ownership metadata existed. New manifests can manage files
    // anywhere except the reserved settings/state paths above.
    private static bool IsLegacyProtectedPath(string path)
    {
        var normalized = path.Replace('\\', '/');
        if (IsAlwaysProtectedPath(normalized)) return true;
        if (normalized.Equals("songs/README.txt", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = normalized.Split('/');
        if (parts.Length == 0) return true;
        if (parts[0].Equals("songs", StringComparison.OrdinalIgnoreCase) ||
            parts[0].Equals("save", StringComparison.OrdinalIgnoreCase) ||
            parts[0].Equals("logs", StringComparison.OrdinalIgnoreCase) ||
            parts[0].Equals("state", StringComparison.OrdinalIgnoreCase)) return true;
        if (parts[0].Equals("skins", StringComparison.OrdinalIgnoreCase) &&
            (parts.Length < 3 || !IsBundledSkinPath(normalized))) return true;
        return false;
    }

    private static bool IsBundledSkinPath(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.StartsWith("Skins/Default/", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("Skins/Neo-Classic/", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeArchivePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("Archive contains an empty file path.");
        var normalized = path.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':')) throw new InvalidDataException($"Unsafe archive path: {path}");
        var parts = normalized.Split('/');
        if (parts.Any(part => part.Length == 0 || part == "." || part == "..")) throw new InvalidDataException($"Unsafe archive path: {path}");
        return string.Join('/', parts);
    }

    private static string ResolveSafePath(string root, string relative)
    {
        var clean = NormalizeArchivePath(relative);
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, clean.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"Path escapes target directory: {relative}");
        return full;
    }

    private static bool IsSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool HashMatches(byte[] bytes, string expected) => Sha256(bytes).Equals(expected, StringComparison.OrdinalIgnoreCase);
    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.0} {units[unit]}";
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TSC", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private sealed record ReleaseInfo(string TagName, Version? Version, bool IsDraft, bool IsPrerelease, List<ReleaseAsset> Assets);
    private sealed record ReleaseAsset(string Name, string DownloadUrl, long Size, string? Digest);
    private sealed record PatchRelease(Version FromVersion, Version Version, ReleaseInfo Release, ReleaseAsset Asset, ReleaseAsset? ManifestAsset, string? ManifestPath = null);
    private sealed record PreparedPackage(PackageManifest Manifest, Dictionary<string, byte[]> Files);
    private sealed record PatchResult(PackageManifest Manifest, HashSet<string> Deletions, Dictionary<string, byte[]> FinalWrites, List<ManagedFile> ManagedFiles);
    private sealed record PackageInstallPlan(Dictionary<string, byte[]> Writes, List<ManagedFile> ManagedFiles);

    private sealed class PackageManifest { public int SchemaVersion { get; set; } = 1; public string Version { get; set; } = ""; public string Kind { get; set; } = "full"; public List<ManagedFile> Files { get; set; } = []; }
    private sealed class ReleaseManifest { public int SchemaVersion { get; set; } = 2; public string Version { get; set; } = ""; public PackageManifest? Full { get; set; } public PatchManifest? Patch { get; set; } }
    private sealed class ManagedFile { public string Path { get; set; } = ""; public long Size { get; set; } public string Sha256 { get; set; } = ""; public string? Ownership { get; set; } public string? UpdateMode { get; set; } }
    private sealed class PatchManifest { public int SchemaVersion { get; set; } = 1; public string FromVersion { get; set; } = ""; public string ToVersion { get; set; } = ""; public List<PatchFile> Files { get; set; } = []; public List<PatchDeletion> DeletedFiles { get; set; } = []; public PackageManifest? TargetManifest { get; set; } public long AssetSize { get; set; } public string AssetSha256 { get; set; } = ""; }
    private sealed class PatchFile { public string Path { get; set; } = ""; public string? FromSha256 { get; set; } public long Size { get; set; } public string Sha256 { get; set; } = ""; public string? Ownership { get; set; } public string? UpdateMode { get; set; } }
    private sealed class PatchDeletion { public string Path { get; set; } = ""; public string? FromSha256 { get; set; } public string? Ownership { get; set; } public string? UpdateMode { get; set; } }
    private sealed class ManagedState { public string Version { get; set; } = ""; public string Kind { get; set; } = "full"; public List<ManagedFile> Files { get; set; } = []; }
    private sealed class SkinState { public string Version { get; set; } = ""; public string? Commit { get; set; } public List<string> Files { get; set; } = []; }
}

internal sealed record UpdateOptions(string Repository, string InstallDirectory, string CurrentVersion, int? WaitPid)
{
    public static UpdateOptions Parse(string[] args)
    {
        string? repository = null, install = null, currentVersion = null;
        int? waitPid = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--repository" when i + 1 < args.Length: repository = args[++i]; break;
                case "--install-dir" when i + 1 < args.Length: install = args[++i]; break;
                case "--current-version" when i + 1 < args.Length: currentVersion = args[++i]; break;
                case "--wait-pid" when i + 1 < args.Length && int.TryParse(args[++i], out var pid): waitPid = pid; break;
                default: throw new ArgumentException("Usage: TSC.exe --updater --repository owner/repo --install-dir <folder> --current-version <version> [--wait-pid <pid>]");
            }
        }
        if (string.IsNullOrWhiteSpace(repository) || repository.Split('/').Length != 2 || repository.Contains(".."))
            throw new ArgumentException("--repository must be in owner/repo format.");
        if (string.IsNullOrWhiteSpace(install)) throw new ArgumentException("--install-dir is required.");
        if (string.IsNullOrWhiteSpace(currentVersion)) throw new ArgumentException("--current-version is required.");
        return new UpdateOptions(repository, install, currentVersion, waitPid);
    }
}

internal static class UpdateCheckServiceCompat
{
    public static Version? ParseVersion(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var normalized = input.Trim();
        if (normalized.StartsWith('v') || normalized.StartsWith('V')) normalized = normalized[1..];
        var match = System.Text.RegularExpressions.Regex.Match(normalized, @"^\d+(?:\.\d+){1,3}");
        return Version.TryParse(match.Value, out var version) ? version : null;
    }
}
