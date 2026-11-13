using System.Security.Cryptography;
using System.Text;

namespace FreeLLMAPI.Launcher;

/// <summary>
/// How long a dashboard sign-in lasts in the window. FreeLLMAPI keeps every session for 30 days (server/src/services/auth.ts,
/// SESSION_TTL_MS): an opaque token in the dashboard's localStorage, stored hashed (SHA-256, hex) in the sessions table with
/// its expiry. The launcher can shorten that for the window: it reads when the session was made (expiry less 30 days) and signs
/// the window out once the chosen time has passed.
/// </summary>
internal static class DashboardSession
{
    public static readonly TimeSpan FreeLlmLifetime = TimeSpan.FromDays(30);

    /// <summary>Where the dashboard keeps its session token (client/src/lib/api.ts TOKEN_KEY).</summary>
    public const string TokenKey = "freellmapi_dashboard_token";

    /// <summary>The choices offered, in hours; 720 is FreeLLMAPI's own 30 days.</summary>
    public static readonly int[] ChoiceHours = [1, 4, 8, 24, 168, 720];

    public static string Label(int hours) => hours switch
    {
        1 => "1 hour",
        24 => "1 day",
        168 => "7 days",
        720 => "30 days (default)", // FreeLLMAPI's own lifetime
        _ => $"{hours} hours",
    };

    /// <summary>The chosen lifetime of one session, never longer than FreeLLMAPI's.</summary>
    public static TimeSpan Lifetime(int? hours) =>
        hours is > 0 && TimeSpan.FromHours(hours.Value) < FreeLlmLifetime ? TimeSpan.FromHours(hours.Value) : FreeLlmLifetime;

    /// <summary>When a session stops being valid for the window: its sign-in time (expiry less 30 days) plus the chosen lifetime.</summary>
    public static DateTimeOffset ExpiresAt(DateTimeOffset serverExpiry, int? hours)
    {
        var mine = serverExpiry - FreeLlmLifetime + Lifetime(hours);
        return mine < serverExpiry ? mine : serverExpiry;
    }

    /// <summary>The sessions table's key for a token: SHA-256 of it, lower-case hex (services/auth.ts sha256).</summary>
    public static string TokenHash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
