namespace FreeLLMAPI.Launcher;

// JSON shapes shared with the React panels (ui/src/launcher.ts). Serialized camelCase.

internal sealed record StateDto(
    string Version,
    string? UpstreamVersion,
    string? LatestVersion,
    int UpdateBehind,
    DateTimeOffset? UpdateCheckedAt,
    string State,
    string Title,
    string Detail,
    bool Running,
    bool CanToggle,
    bool CanRestart,
    bool CanMaintain,
    bool CanReload,
    int Port,
    string Host,
    bool AllowLan,
    string ApiUrl,
    string AnthropicUrl,
    string DashboardUrl,
    string? LanUrl,
    int? ApiMs,
    bool? Internet,
    string? NodeVersion,
    string? NodePath,
    bool NodeSupported,
    string RepoPath,
    bool RepoOk,
    bool LogVisible,
    string? BusyTitle,
    int? CrashCode,
    bool ServiceInstalled,
    bool ServiceAvailable,
    string? ServiceOutdated,
    // The Code pane's OpenCode agent (Code/OpencodeHost.cs): stopped, starting, running or failed, and why it failed.
    string Agent,
    string? AgentError);

/// <summary>
/// Outcome of an action. <c>NeedsBuild</c> asks the UI to offer "Install &amp; build";
/// <c>ServiceApply</c> to apply saved settings to the Windows service.
/// </summary>
internal sealed record OpResult(bool Ok, string? Error = null, bool NeedsBuild = false, bool RestartSuggested = false, string? Message = null, bool ServiceApply = false)
{
    public static readonly OpResult Success = new(true);
    public static OpResult Fail(string error) => new(false, error);
}

internal sealed record SettingsDto(string RepoPath, string NodePath, int Port, bool AllowLan, bool AutoStartServer, bool RunAtLogin);

internal sealed record NodeInfoDto(bool Found, string? Path, string? Version, bool Supported);

/// <summary><c>Current</c> is the release the checkout is at, <c>Latest</c> the one upstream's branch is at (e.g. "v0.16.28").</summary>
internal sealed record UpdateCheckDto(bool Ok, string? Error, int Behind, string[] Commits, string? Current = null, string? Latest = null);

internal sealed record PathResult(string? Path);

/// <summary>The unified API key, or why it could not be read. Never part of StateDto: that is broadcast to every pane.</summary>
internal sealed record KeyResult(string? Key, string? Error);

internal sealed record SectionState(string Title, bool Open);

internal sealed record InstallRequest(bool StartAfter);

internal sealed record VisibleRequest(bool Visible);

internal sealed record BrowseRequest(string? Initial);

/// <summary>A choice for how long a dashboard sign-in lasts in the window (the Sign-in section).</summary>
internal sealed record SessionChoice(int Hours, string Label);

internal sealed record DashboardSessionDto(int Hours, SessionChoice[] Choices, string PasswordHint);

internal sealed record SessionRequest(int Hours);

internal sealed record HintRequest(string? Hint);
