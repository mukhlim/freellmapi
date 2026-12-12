namespace FreeLLMAPI.Launcher;

// Update availability: a quiet `git fetch` once an hour (the first a minute after start), then
// how far upstream's branch is ahead. The result is part of the state every pane shows; a new
// upstream release is announced once with a tray balloon and a log line. Nothing is pulled:
// updating stays the user's click (Check update → Update now).
internal sealed partial class MainForm
{
    private static readonly TimeSpan UpdateCheckEvery = TimeSpan.FromHours(1);
    private static readonly TimeSpan FirstUpdateCheckAfter = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan UpdateRetryAfter = TimeSpan.FromMinutes(10);
    /// <summary>Dark amber; readable on the light status bar (the panels use --color-warn).</summary>
    private static readonly Color UpdateColor = Color.FromArgb(0xA8, 0x4B, 0x00);

    // Ticks every minute and checks when one is due, so a wake from sleep catches up at once.
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 60_000 };
    private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;
    private DateTimeOffset _nextUpdateCheck;
    private DateTimeOffset? _updateCheckedAt;   // Last successful fetch, by either check.
    private Task<bool>? _backgroundFetch;
    private int _behind;                        // Commits upstream's branch has that the checkout lacks.
    private string? _latestVersion;             // The release upstream's branch is at, while behind.
    private string? _announcedVersion;          // The latest one already announced (or seen in Check update).

    private async Task StartUpdateChecksAsync()
    {
        _nextUpdateCheck = _startedAt + FirstUpdateCheckAfter;
        // What the last fetch (any earlier run, or a manual git fetch) already knows; announced
        // only when a fetch finds something newer, so a launch at login stays quiet.
        await ReadUpdateStatusAsync(announce: false);
        _tray.BalloonTipClicked += (_, _) => ShowWindow();
        _updateTimer.Tick += async (_, _) => await CheckForUpdatesInBackgroundAsync();
        _updateTimer.Start();
    }

    private async Task CheckForUpdatesInBackgroundAsync()
    {
        if (_backgroundFetch != null || Busy || _exiting || DateTimeOffset.Now < _nextUpdateCheck) return;
        string repo = _settings.RepoPath;
        if (!Locator.IsRepo(repo) || !Directory.Exists(Path.Combine(repo, ".git"))) return;

        _backgroundFetch = Task.Run(() => Locator.Git(repo, "fetch --quiet", timeoutMs: 120_000).Code == 0);
        bool fetched;
        try { fetched = await _backgroundFetch; }
        finally { _backgroundFetch = null; }

        // Offline or GitHub down: try again sooner than an hour, without filling the log.
        _nextUpdateCheck = DateTimeOffset.Now + (fetched ? UpdateCheckEvery : UpdateRetryAfter);
        if (!fetched || _exiting) return;
        _updateCheckedAt = DateTimeOffset.Now;
        await ReadUpdateStatusAsync(announce: true);
    }

    /// <summary>Waits for a background fetch, so an update's git pull never races it for the repo's locks.</summary>
    private async Task WaitForBackgroundFetchAsync()
    {
        if (_backgroundFetch is { } fetch) await fetch;
    }

    /// <summary>Reads how far upstream is ahead from the last fetch (local git only, no network).</summary>
    private async Task ReadUpdateStatusAsync(bool announce)
    {
        string repo = _settings.RepoPath;
        if (!Locator.IsRepo(repo) || !Directory.Exists(Path.Combine(repo, ".git")))
        {
            ApplyUpdateStatus(0, null, announce: false);
            return;
        }
        var (behind, latest) = await Task.Run(() =>
        {
            int count = Locator.CommitsBehind(repo) ?? 0;
            return (count, count > 0 ? Locator.UpstreamVersion(repo, "@{u}") : null);
        });
        ApplyUpdateStatus(behind, latest, announce);
    }

    private void ApplyUpdateStatus(int behind, string? latest, bool announce)
    {
        _behind = behind;
        _latestVersion = behind > 0 ? latest : null;
        string target = _latestVersion ?? $"{behind} commit baru";
        if (behind > 0 && target != _announcedVersion)
        {
            _announcedVersion = target;
            if (announce)
            {
                Log($"Update tersedia: FreeLLMAPI {_upstreamVersion ?? "?"} → {target} ({behind} commit). Klik Check update di tab FreeLLMAPI.");
                _tray.ShowBalloonTip(10_000, "Update FreeLLMAPI tersedia",
                    $"{_upstreamVersion ?? "?"} → {target} ({behind} commit baru). Klik Check update di tab FreeLLMAPI.", ToolTipIcon.Info);
            }
        }
        _ = RefreshStateAsync();
    }

    private void ShowUpdateStatus()
    {
        _upstreamInfo.Text = _behind > 0
            ? $"FreeLLMAPI {_upstreamVersion ?? "?"} → {_latestVersion ?? $"+{_behind}"}"
            : $"FreeLLMAPI {_upstreamVersion}";
        _upstreamInfo.ForeColor = _behind > 0 ? UpdateColor : _bindInfo.ForeColor;
        _upstreamInfo.Font = _behind > 0 ? _statusText.Font : _bindInfo.Font;
        _upstreamInfo.Visible = _upstreamVersion != null || _behind > 0;
    }
}
