using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LiveCamHost.Models;

namespace LiveCamHost.Services;

/// <summary>
/// Conflict-free multi-device RL training sync over Git / public GitHub.
/// Each device writes only its own append/upsert shard (shared-rl/episodes/&lt;nodeId&gt;.jsonl),
/// merges all contributors' shards deterministically into local policy.json,
/// and supports automatic read-only HTTPS fallback when git.exe is unavailable.
/// </summary>
public sealed class GitRlSyncService
{
    private static readonly Regex GitHubRepoRegex = new(
        @"github\.com[:/](?<owner>[A-Za-z0-9_.-]+)/(?<repo>[A-Za-z0-9_.-]+?)(?:\.git)?/?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly SelfLearningRlEngine _rlEngine;
    private readonly string _configPath;
    private readonly string _syncRepoDir;
    private readonly string _defaultSeedConfigPath;
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    public GitSyncConfig Config { get; private set; }
    public string SyncRepoDirectory => _syncRepoDir;

    public event Action<string>? LogMessage;

    public GitRlSyncService(
        SelfLearningRlEngine rlEngine,
        string? syncRepoDir = null,
        string? configPath = null,
        string? defaultSeedConfigPath = null)
    {
        _rlEngine = rlEngine;
        _configPath = configPath ?? Path.Combine(rlEngine.StorageDirectory, "git-sync-config.json");
        _syncRepoDir = syncRepoDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PRPWA",
            "git-sync");
        _defaultSeedConfigPath = defaultSeedConfigPath ?? Path.Combine(
            AppContext.BaseDirectory,
            "shared-rl",
            "git-sync-config.json");

        Config = LoadOrCreateConfig();
        _rlEngine.SetLocalNodeId(Config.NodeId);
    }

    public void UpdateConfig(string repoUrl, string branch, bool autoSyncOnStartup, string? nodeId = null)
    {
        Config.RepoUrl = (repoUrl ?? string.Empty).Trim();
        Config.Branch = string.IsNullOrWhiteSpace(branch) ? "main" : branch.Trim();
        Config.AutoSyncOnStartup = autoSyncOnStartup;
        if (!string.IsNullOrWhiteSpace(nodeId))
        {
            Config.NodeId = SelfLearningRlEngine.SanitizeNodeId(nodeId);
            _rlEngine.SetLocalNodeId(Config.NodeId);
        }
        SaveConfig();
    }

    public async Task<GitSyncResult> SyncNowAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(Config.RepoUrl))
        {
            return new GitSyncResult(
                Ok: false,
                Pulled: false,
                Pushed: false,
                TotalRemoteEpisodes: 0,
                NewEpisodesMerged: 0,
                FeedbackUpdatesMerged: 0,
                ContributorCount: 0,
                StatusMessage: "Enter your public GitHub repo URL first (e.g. https://github.com/user/PRPWA.git).");
        }

        await _syncGate.WaitAsync(ct);
        try
        {
            string? gitExe = FindGitExecutable();
            if (gitExe is not null)
            {
                return await SyncViaGitCliAsync(gitExe, ct);
            }

            return await PullViaGitHubHttpsFallbackAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            string msg = $"Git sync failed: {ex.Message}";
            LogMessage?.Invoke($"[Git Sync] {msg}");
            return new GitSyncResult(false, false, false, 0, 0, 0, 0, msg);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task<GitSyncResult> SyncViaGitCliAsync(string gitExe, CancellationToken ct)
    {
        string repoUrl = Config.RepoUrl.Trim();
        string branch = string.IsNullOrWhiteSpace(Config.Branch) ? "main" : Config.Branch.Trim();
        string nodeId = SelfLearningRlEngine.SanitizeNodeId(Config.NodeId);
        Config.NodeId = nodeId;
        SaveConfig();

        bool pulled = false;
        bool pushed = false;

        bool repoReady = await EnsureLocalGitRepoAsync(gitExe, repoUrl, branch, ct);
        if (!repoReady)
        {
            return new GitSyncResult(false, false, false, 0, 0, 0, 0,
                $"Could not connect to Git repo '{repoUrl}'. Verify the URL and internet access.");
        }

        // Fetch and hard-reset to remote branch so pulls never hit stale dirty-tree conflicts
        (int fetchRc, _, string fetchErr) = await RunGitAsync(gitExe, _syncRepoDir,
            $"fetch --depth=1 origin \"{branch}\"", ct);

        if (fetchRc == 0)
        {
            (int chkRc, _, _) = await RunGitAsync(gitExe, _syncRepoDir,
                $"checkout -B \"{branch}\" FETCH_HEAD", ct);
            pulled = chkRc == 0;
        }
        else if (fetchErr.Contains("couldn't find remote ref", StringComparison.OrdinalIgnoreCase) ||
                 fetchErr.Contains("no such ref", StringComparison.OrdinalIgnoreCase))
        {
            pulled = true; // Fresh empty branch allowed for initial contributor push
        }
        else
        {
            return new GitSyncResult(false, false, false, 0, 0, 0, 0,
                $"Git pull failed: {FirstNonEmptyLine(fetchErr)}");
        }

        // 1) Merge all contributor shards pulled from remote
        string episodesDir = Path.Combine(_syncRepoDir, "shared-rl", "episodes");
        Directory.CreateDirectory(episodesDir);
        var remoteEpisodes = new List<SortEpisodeRecord>();
        int contributorFiles = 0;

        foreach (string file in Directory.EnumerateFiles(episodesDir, "*.jsonl").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            contributorFiles++;
            ReadJsonlFile(file, remoteEpisodes);
        }

        RlMergeResult merge = _rlEngine.MergeSharedEpisodes(remoteEpisodes, contributorFiles);

        // 2) Write ONLY this device's shard (<nodeId>.jsonl) -> zero multi-device conflicts
        IReadOnlyList<SortEpisodeRecord> localOwned = _rlEngine.ExportNodeShardEpisodes();
        string myShardPath = Path.Combine(episodesDir, $"{nodeId}.jsonl");
        string pushNote = string.Empty;

        if (localOwned.Count > 0)
        {
            WriteJsonlFile(myShardPath, localOwned);
            string relShard = $"shared-rl/episodes/{nodeId}.jsonl";
            (int stRc, string stOut, _) = await RunGitAsync(gitExe, _syncRepoDir,
                $"status --porcelain -- \"{relShard}\"", ct);

            if (stRc == 0 && !string.IsNullOrWhiteSpace(stOut))
            {
                await RunGitAsync(gitExe, _syncRepoDir, $"add -- \"{relShard}\"", ct);
                (int cmRc, _, string cmErr) = await RunGitAsync(gitExe, _syncRepoDir,
                    $"-c user.name=\"{nodeId}\" -c user.email=\"prpwa-sync@users.noreply.github.com\" commit -m \"rl-sync({nodeId}): {localOwned.Count} episodes\"", ct);

                if (cmRc == 0)
                {
                    (int pRc, _, string pErr) = await RunGitAsync(gitExe, _syncRepoDir,
                        $"push origin HEAD:\"{branch}\"", ct);
                    if (pRc == 0)
                    {
                        pushed = true;
                        contributorFiles = Directory.EnumerateFiles(episodesDir, "*.jsonl").Count();
                    }
                    else
                    {
                        pushNote = $" • Push skipped (sign in to Git to upload): {FirstNonEmptyLine(pErr)}";
                    }
                }
                else
                {
                    pushNote = $" • Local commit skipped: {FirstNonEmptyLine(cmErr)}";
                }
            }
            else
            {
                pushNote = " • Local shard already up to date";
            }
        }
        else
        {
            pushNote = " • No new local episodes to push";
        }

        string summary =
            $"Synced ({contributorFiles} contributor shard{(contributorFiles == 1 ? "" : "s")}, {merge.TotalPulled} ep pulled, +{merge.NewEpisodesApplied} new, {merge.FeedbackUpdatesApplied} updates)" +
            (pushed ? $" • Pushed {nodeId}.jsonl" : pushNote);
        LogMessage?.Invoke($"[Git Sync] {summary}");
        return new GitSyncResult(true, pulled, pushed, merge.TotalPulled, merge.NewEpisodesApplied, merge.FeedbackUpdatesApplied, contributorFiles, summary);
    }

    private async Task<bool> EnsureLocalGitRepoAsync(string gitExe, string repoUrl, string branch, CancellationToken ct)
    {
        string gitMeta = Path.Combine(_syncRepoDir, ".git");
        if (Directory.Exists(gitMeta))
        {
            (int rRc, string curUrl, _) = await RunGitAsync(gitExe, _syncRepoDir, "remote get-url origin", ct);
            if (rRc == 0 && string.Equals(curUrl.Trim(), repoUrl, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            // Origin URL changed -> clean sync directory cleanly
            try { Directory.Delete(_syncRepoDir, recursive: true); } catch { }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_syncRepoDir)!);

        // Try sparse shallow clone first so we only pull shared-rl (~1 MB) instead of the entire source repo
        (int spRc, _, _) = await RunGitAsync(gitExe, Path.GetDirectoryName(_syncRepoDir)!,
            $"clone --depth 1 --filter=blob:none --sparse -b \"{branch}\" \"{repoUrl}\" \"{_syncRepoDir}\"", ct);
        if (spRc == 0)
        {
            await RunGitAsync(gitExe, _syncRepoDir, "sparse-checkout set shared-rl", ct);
            return true;
        }

        if (Directory.Exists(_syncRepoDir))
        {
            try { Directory.Delete(_syncRepoDir, recursive: true); } catch { }
        }

        // Standard shallow clone fallback (works cleanly for local bare test repos and older servers)
        (int clRc, _, _) = await RunGitAsync(gitExe, Path.GetDirectoryName(_syncRepoDir)!,
            $"clone --depth 1 -b \"{branch}\" \"{repoUrl}\" \"{_syncRepoDir}\"", ct);
        if (clRc == 0) return true;

        if (Directory.Exists(_syncRepoDir))
        {
            try { Directory.Delete(_syncRepoDir, recursive: true); } catch { }
        }

        // Last resort clone without specifying branch (for newly initialized repos)
        (int rawRc, _, _) = await RunGitAsync(gitExe, Path.GetDirectoryName(_syncRepoDir)!,
            $"clone \"{repoUrl}\" \"{_syncRepoDir}\"", ct);
        return rawRc == 0;
    }

    private async Task<GitSyncResult> PullViaGitHubHttpsFallbackAsync(CancellationToken ct)
    {
        Match m = GitHubRepoRegex.Match(Config.RepoUrl);
        if (!m.Success)
        {
            return new GitSyncResult(false, false, false, 0, 0, 0, 0,
                "Git is not installed and URL is not a GitHub repository. Install Git to enable sync.");
        }

        string owner = m.Groups["owner"].Value;
        string repo = m.Groups["repo"].Value;
        string branch = string.IsNullOrWhiteSpace(Config.Branch) ? "main" : Config.Branch.Trim();
        string apiUrl = $"https://api.github.com/repos/{owner}/{repo}/contents/shared-rl/episodes?ref={Uri.EscapeDataString(branch)}";

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LiveCamHost-PRPWA/1.0");
        using HttpResponseMessage resp = await http.GetAsync(apiUrl, ct);
        if (!resp.IsSuccessStatusCode)
        {
            return new GitSyncResult(false, false, false, 0, 0, 0, 0,
                $"GitHub HTTPS pull failed ({(int)resp.StatusCode} {resp.ReasonPhrase}).");
        }

        string json = await resp.Content.ReadAsStringAsync(ct);
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return new GitSyncResult(false, false, false, 0, 0, 0, 0, "Unexpected GitHub directory listing response.");
        }

        var pulledEpisodes = new List<SortEpisodeRecord>();
        int fileCount = 0;

        foreach (JsonElement item in doc.RootElement.EnumerateArray())
        {
            string? name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
            string? dlUrl = item.TryGetProperty("download_url", out var dEl) ? dEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || !name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(dlUrl))
            {
                continue;
            }

            string content = await http.GetStringAsync(dlUrl, ct);
            fileCount++;
            foreach (string line in content.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    SortEpisodeRecord? ep = JsonSerializer.Deserialize<SortEpisodeRecord>(line);
                    if (ep is not null) pulledEpisodes.Add(ep);
                }
                catch { }
            }
        }

        RlMergeResult merge = _rlEngine.MergeSharedEpisodes(pulledEpisodes, fileCount);
        string summary = $"Pulled {merge.TotalPulled} ep (+{merge.NewEpisodesApplied} new) via HTTPS ({fileCount} shards) • Install Git to also push.";
        LogMessage?.Invoke($"[Git Sync] {summary}");
        return new GitSyncResult(true, true, false, merge.TotalPulled, merge.NewEpisodesApplied, merge.FeedbackUpdatesApplied, fileCount, summary);
    }

    private GitSyncConfig LoadOrCreateConfig()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                GitSyncConfig? loaded = JsonSerializer.Deserialize<GitSyncConfig>(File.ReadAllText(_configPath, Encoding.UTF8));
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.NodeId))
                    {
                        loaded.NodeId = GenerateDefaultNodeId();
                        SaveConfig(loaded);
                    }
                    return loaded;
                }
            }

            if (File.Exists(_defaultSeedConfigPath))
            {
                GitSyncConfig? seeded = JsonSerializer.Deserialize<GitSyncConfig>(File.ReadAllText(_defaultSeedConfigPath, Encoding.UTF8));
                if (seeded is not null)
                {
                    seeded.NodeId = string.IsNullOrWhiteSpace(seeded.NodeId)
                        ? GenerateDefaultNodeId()
                        : SelfLearningRlEngine.SanitizeNodeId(seeded.NodeId);
                    SaveConfig(seeded);
                    return seeded;
                }
            }
        }
        catch { }

        var fresh = new GitSyncConfig
        {
            NodeId = GenerateDefaultNodeId()
        };
        SaveConfig(fresh);
        return fresh;
    }

    private void SaveConfig(GitSyncConfig? cfgOverride = null)
    {
        try
        {
            GitSyncConfig cfg = cfgOverride ?? Config;
            string? dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(
                _configPath,
                JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch { }
    }

    private static string GenerateDefaultNodeId()
    {
        string shortTag = Guid.NewGuid().ToString("N")[..4];
        return SelfLearningRlEngine.SanitizeNodeId($"{Environment.MachineName}-{shortTag}");
    }

    public static string? FindGitExecutable()
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                string candidate = Path.Combine(dir.Trim(), "git.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }

        string[] common =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git", "cmd", "git.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "cmd", "git.exe"),
        ];
        return common.FirstOrDefault(File.Exists);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunGitAsync(
        string gitExe,
        string workingDir,
        string arguments,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = gitExe,
            Arguments = $"-c core.longpaths=true {arguments}",
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GCM_INTERACTIVE"] = "never";

        using var proc = new Process { StartInfo = psi };
        proc.Start();

        Task<string> outTask = proc.StandardOutput.ReadToEndAsync(ct);
        Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, string.Empty, "Git operation timed out after 45s.");
        }

        return (proc.ExitCode, await outTask, await errTask);
    }

    private static void ReadJsonlFile(string path, List<SortEpisodeRecord> target)
    {
        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                SortEpisodeRecord? ep = JsonSerializer.Deserialize<SortEpisodeRecord>(line);
                if (ep is not null) target.Add(ep);
            }
            catch { }
        }
    }

    private static void WriteJsonlFile(string path, IEnumerable<SortEpisodeRecord> episodes)
    {
        var sb = new StringBuilder();
        foreach (SortEpisodeRecord ep in episodes)
        {
            sb.AppendLine(JsonSerializer.Serialize(ep));
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static string FirstNonEmptyLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Unknown error";
        foreach (string line in text.Split('\n'))
        {
            string t = line.Trim();
            if (!string.IsNullOrEmpty(t)) return t;
        }
        return text.Trim();
    }
}
