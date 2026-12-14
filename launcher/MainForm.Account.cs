using System.Drawing.Drawing2D;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;
using Krypton.Toolkit;
using Microsoft.Web.WebView2.Core;

namespace FreeLLMAPI.Launcher;

// The dashboard sign-in in the title bar, as in OmniRouter and NineRouterOS: the account's name while the dashboard pane is
// signed in, a "Login" button otherwise. FreeLLMAPI keeps its session token in the dashboard's localStorage (not a cookie), so
// the launcher reads it from the pane and asks the server's /api/auth/status about it. The control panel's Sign-in choice can
// shorten the server's 30 days for the window (see DashboardSession). Hidden on a desktop install, which signs in by itself.
internal sealed partial class MainForm
{
    private static readonly HttpClient AccountHttp = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly JsonSerializerOptions ScriptJson = new() { Encoder = JavaScriptEncoder.Default };

    private readonly ButtonSpecAny _accountButton = new() { Edge = PaletteRelativeEdgeAlign.Far, Enabled = ButtonEnabled.True, UniqueName = "account", Visible = false };
    private readonly KryptonContextMenu _accountMenu = new();
    private Bitmap? _signedInIcon, _signedOutIcon;
    private bool _signedIn, _accountBusy;
    private string? _accountEmail;
    private DateTime _accountCheckedAt = DateTime.MinValue;
    private DateTimeOffset? _sessionExpires;
    private int? _appliedSessionHours;

    private void BuildAccountButton()
    {
        _accountButton.Click += (_, _) => OnAccountClick();
        var changePassword = new KryptonContextMenuItem("Change password…");
        changePassword.Click += (_, _) => OpenChangePassword();
        var signOut = new KryptonContextMenuItem("Sign out");
        signOut.Click += async (_, _) => await SignOutAsync();
        _accountMenu.Items.Add(new KryptonContextMenuItems([changePassword, signOut]));
    }

    /// <summary>Called with each health check: shows the button while the dashboard is up and re-checks the session every few seconds.</summary>
    private async Task SyncAccountAsync(bool alive)
    {
        try
        {
            var core = _dashboardReady ? _dashboard.CoreWebView2 : null;
            if (!alive || core == null || !IsServedDashboardUrl(core.Source))
            {
                if (!alive && _accountButton.Visible) _accountButton.Visible = false;
                return; // a placeholder or a page loading: keep what the button showed
            }
            if (_appliedSessionHours != _ui.DashboardSessionHours) _accountCheckedAt = DateTime.MinValue; // chosen in the panel
            if (_accountBusy || DateTime.UtcNow - _accountCheckedAt < TimeSpan.FromSeconds(5)) return;

            _accountBusy = true;
            _appliedSessionHours = _ui.DashboardSessionHours;
            _accountCheckedAt = DateTime.UtcNow;
            try
            {
                bool? signedIn = await IsSignedInAsync(core);
                if (IsDisposed) return;
                if (signedIn is { } s) ShowAccount(s);
                else _accountButton.Visible = false; // a desktop install signs in by itself: nothing to sign in to
            }
            finally { _accountBusy = false; }
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException
                                      or Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException
                                      or System.Runtime.InteropServices.COMException)
        {
            // The server busy or restarting, or the pane closing: keep what the button showed and try again on the next check.
        }
    }

    /// <summary>True or false; null on a desktop install (FREEAPI_DESKTOP), where the dashboard signs itself in.</summary>
    private async Task<bool?> IsSignedInAsync(CoreWebView2 core)
    {
        string? token = JsonSerializer.Deserialize<string?>(await core.ExecuteScriptAsync($"localStorage.getItem('{DashboardSession.TokenKey}')"));
        _sessionExpires = null;

        // The chosen lifetime: past it, the window signs out the way the dashboard's own Sign out does.
        if (!string.IsNullOrEmpty(token) && _ui.DashboardSessionHours is not null
            && await Task.Run(() => FreeLlmDatabase.SessionExpiry(_settings.RepoPath, token)) is { } serverExpiry)
        {
            var expires = DashboardSession.ExpiresAt(serverExpiry, _ui.DashboardSessionHours);
            if (expires <= DateTimeOffset.Now)
            {
                await core.ExecuteScriptAsync(SignOutScript);
                Log("Sesi dashboard berakhir (Sign-in: " + DashboardSession.Label(_ui.DashboardSessionHours.Value) + ").");
                token = null;
            }
            else _sessionExpires = expires;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://localhost:{CurrentPort}/api/auth/status");
        if (!string.IsNullOrEmpty(token)) request.Headers.Add("x-dashboard-token", token);
        using var response = await AccountHttp.SendAsync(request);
        if (!response.IsSuccessStatusCode) return false;
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        if (body.TryGetProperty("desktop", out var desktop) && desktop.ValueKind == JsonValueKind.True) return null;
        bool signedIn = body.TryGetProperty("authenticated", out var a) && a.ValueKind == JsonValueKind.True;
        _accountEmail = signedIn && body.TryGetProperty("email", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        if (signedIn && _sessionExpires == null && !string.IsNullOrEmpty(token))
            _sessionExpires = await Task.Run(() => FreeLlmDatabase.SessionExpiry(_settings.RepoPath, token));
        return signedIn;
    }

    private void ShowAccount(bool signedIn)
    {
        _signedIn = signedIn;
        _signedInIcon ??= PersonIcon(filled: true);
        _signedOutIcon ??= PersonIcon(filled: false);
        string name = _accountEmail is { Length: > 0 } email ? email.Split('@')[0] : "account";
        _accountButton.Image = signedIn ? _signedInIcon : _signedOutIcon;
        _accountButton.Text = signedIn ? name : "Login";
        _accountButton.ToolTipTitle = signedIn ? $"Signed in to the FreeLLMAPI dashboard as {_accountEmail}" : "Sign in to the FreeLLMAPI dashboard";
        _accountButton.ToolTipBody = signedIn && _sessionExpires is { } until ? $"Until {until.LocalDateTime:ddd d MMM, HH:mm}" : "";
        _accountButton.Visible = true;
    }

    private void OnAccountClick()
    {
        if (_signedIn) _accountMenu.Show(this, Cursor.Position);
        else ShowSignIn();
    }

    /// <summary>
    /// Signed out, the dashboard shows its Sign in form on any page, but only once it checks again: a page that was already open
    /// when the session ended keeps showing what it had. So the pane reloads (or opens the dashboard), and the form comes up.
    /// </summary>
    private void ShowSignIn()
    {
        ShowWindow();
        if (_dashboardReady && _showingDashboard)
        {
            if (IsServedDashboardUrl(_dashboard.CoreWebView2.Source)) _dashboard.CoreWebView2.Reload();
            else _dashboard.CoreWebView2.Navigate(DashboardUrl);
        }
        _dashboard.Focus();
        _accountCheckedAt = DateTime.MinValue;
    }

    private void ShowDashboard()
    {
        ShowWindow();
        if (_dashboardReady && !IsServedDashboardUrl(_dashboard.CoreWebView2.Source) && _showingDashboard)
            _dashboard.CoreWebView2.Navigate(DashboardUrl);
        _dashboard.Focus();
    }

    /// <summary>
    /// Opens the dashboard's own Change password dialog (its "…" menu): it asks for the current password. Signed out, the dashboard
    /// shows its Sign in form instead.
    /// </summary>
    internal void OpenChangePassword()
    {
        ShowDashboard();
        if (_dashboardReady && IsServedDashboardUrl(_dashboard.CoreWebView2.Source))
            _ = _dashboard.CoreWebView2.ExecuteScriptAsync(ChangePasswordScript);
    }

    /// <summary>Signs the pane out the way the dashboard's own Sign out does (client/src/lib/api.ts logout).</summary>
    private async Task SignOutAsync()
    {
        if (!_dashboardReady || !IsServedDashboardUrl(_dashboard.CoreWebView2.Source)) return;
        await _dashboard.CoreWebView2.ExecuteScriptAsync(SignOutScript);
        _accountCheckedAt = DateTime.MinValue;
    }

    private const string SignOutScript = $$"""
        (async () => {
          const token = localStorage.getItem('{{DashboardSession.TokenKey}}');
          try { await fetch('/api/auth/logout', { method: 'POST', headers: token ? { Authorization: 'Bearer ' + token } : {} }); } catch {}
          localStorage.removeItem('{{DashboardSession.TokenKey}}');
          location.reload(); // the Sign in form, from whatever page was open
        })();
        """;

    // The "…" menu in the dashboard's top bar, then its Change password item (a lucide KeyRound icon; the text is translated).
    private const string ChangePasswordScript = """
        (() => {
          const item = () => [...document.querySelectorAll('[role="menuitem"]')]
            .find(el => el.querySelector('svg.lucide-key-round') || /change password/i.test(el.textContent || ''));
          const trigger = [...document.querySelectorAll('[data-slot="dropdown-menu-trigger"]')]
            .find(el => el.offsetParent !== null && el.querySelector('svg.lucide-ellipsis, svg.lucide-more-horizontal'));
          if (!trigger) return;
          trigger.click();
          let tries = 0;
          const timer = setInterval(() => {
            const found = item();
            if (found) { clearInterval(timer); found.click(); }
            else if (++tries > 30) clearInterval(timer);
          }, 50);
        })();
        """;

    // ── The Sign-in section of the control panel ──

    internal DashboardSessionDto DashboardSessionChoice() => new(
        (int)DashboardSession.Lifetime(_ui.DashboardSessionHours).TotalHours,
        [.. DashboardSession.ChoiceHours.Select(h => new SessionChoice(h, DashboardSession.Label(h)))],
        _ui.PasswordHint ?? "");

    internal const int PasswordHintMax = 200;

    /// <summary>Saves the reminder shown on the dashboard's Sign in form in the window; empty takes it away.</summary>
    internal OpResult SetPasswordHint(string? hint)
    {
        hint = hint?.Trim();
        if (hint?.Length > PasswordHintMax) return OpResult.Fail($"Keep the hint under {PasswordHintMax} characters.");
        _ui.SetPasswordHint(string.IsNullOrEmpty(hint) ? null : hint);
        if (_dashboardReady) _ = ShowPasswordHintAsync(_dashboard.CoreWebView2);
        return OpResult.Success;
    }

    /// <summary>Saves how long a dashboard sign-in lasts in the window (FreeLLMAPI's own 30 days is stored as no choice).</summary>
    internal OpResult SetDashboardSession(int hours)
    {
        if (!DashboardSession.ChoiceHours.Contains(hours)) return OpResult.Fail("Choose one of the offered lifetimes.");
        _ui.SetDashboardSessionHours(TimeSpan.FromHours(hours) >= DashboardSession.FreeLlmLifetime ? null : hours);
        _accountCheckedAt = DateTime.MinValue;
        return OpResult.Success;
    }

    /// <summary>
    /// Puts your own password hint under the Sign in form's password box. The dashboard is a single-page app whose Sign in form
    /// can appear on any page (after a sign-out, a 401), so the script watches the page and puts the hint back when it is needed.
    /// </summary>
    private async Task ShowPasswordHintAsync(CoreWebView2 core)
    {
        try
        {
            if (!IsServedDashboardUrl(core.Source)) return;
            string hint = JsonSerializer.Serialize(_ui.PasswordHint ?? "", ScriptJson);
            await core.ExecuteScriptAsync(PasswordHintScript.Replace("__HINT__", hint));
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { /* pane closing */ }
    }

    private const string PasswordHintScript = """
        (() => {
          const hint = __HINT__;
          const ID = 'freellmapi-launcher-password-hint';
          window.__flHintObserver?.disconnect();
          const apply = () => {
            const input = document.getElementById('auth-password');
            const mine = document.getElementById(ID);
            // Only Sign in (current-password); first-run setup asks for a new password.
            if (!hint || !input || input.getAttribute('autocomplete') !== 'current-password') { mine?.remove(); return; }
            if (mine && mine.previousElementSibling === input) {
              const text = '\u{1F4A1} Hint: ' + hint;
              // Setting textContent replaces its text node, triggering this observer again.
              if (mine.textContent !== text) mine.textContent = text;
              return;
            }
            mine?.remove();
            const p = document.createElement('p'); p.id = ID;
            p.style.cssText = 'margin:4px 0 0;font-size:12px;opacity:.75';
            p.textContent = '\u{1F4A1} Hint: ' + hint;
            input.insertAdjacentElement('afterend', p);
          };
          apply();
          window.__flHintObserver = new MutationObserver(apply);
          window.__flHintObserver.observe(document.body, { childList: true, subtree: true });
        })();
        """;

    /// <summary>A head and shoulders, filled while signed in.</summary>
    private Bitmap PersonIcon(bool filled)
    {
        int size = LogicalToDeviceUnits(16);
        var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float stroke = Math.Max(1f, size / 12f);
        using var brush = new SolidBrush(Theme.PanelText);
        using var pen = new Pen(Theme.PanelText, stroke);
        var head = new RectangleF(size * 0.33f, size * 0.1f, size * 0.34f, size * 0.34f);
        using var body = new GraphicsPath();
        body.AddArc(size * 0.14f, size * 0.52f, size * 0.72f, size * 0.7f, 180, 180);
        body.CloseFigure();
        if (filled)
        {
            g.FillEllipse(brush, head);
            g.FillPath(brush, body);
        }
        else
        {
            g.DrawEllipse(pen, head);
            g.DrawPath(pen, body);
        }
        return bitmap;
    }
}
