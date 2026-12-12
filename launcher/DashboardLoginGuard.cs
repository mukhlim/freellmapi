namespace FreeLLMAPI.Launcher;

/// <summary>
/// Keeps the dashboard's Sign in form on the real account. The dashboard pane saves and
/// fills logins (MainForm.InitDashboardAsync), and Chromium also treats other text +
/// password pairs as logins, such as the Cloudflare Account ID + API token on the Add key
/// form. Filled into Sign in, that pair can never work, and the form only says "Invalid
/// email or password". The account email always contains '@' (sign-up requires an address),
/// so the script injected here:
/// <list type="bullet">
/// <item>fills an empty Email with the account email and moves focus to Password;</item>
/// <item>replaces an Email without '@' that autofill or a script put there with the
///   account email and clears Password, which came from the same wrong pair;</item>
/// <item>does the same on Sign in for any Email without '@', and holds that submit back.</item>
/// </list>
/// The account email comes from the launcher (read from the server's database), asked for
/// over WebView2 web messages each time the form appears. Typing is never overwritten.
/// </summary>
internal static class DashboardLoginGuard
{
    public const string RequestMessage = "freellmapi-launcher:account-email?";
    public const string ReplyType = "freellmapi-launcher:account-email";

    public const string Script = $$$"""
        (() => {
          'use strict';
          // Only the served dashboard: the launcher's placeholders are data: pages.
          if (window.top !== window || location.protocol !== 'http:' || location.hostname !== 'localhost') return;
          const webview = window.chrome && window.chrome.webview;
          if (!webview) return;

          let accountEmail = null;
          let askedFor = null;            // the Email element the last request was made for
          const typed = new WeakSet();     // Email elements whose value the user typed or pasted
          const valueSetter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;

          // React keeps its own copy of an input's value: set it through the prototype setter
          // and fire input, so onChange sees the change as it would a keystroke.
          function setValue(input, value) {
            if (input.value === value) return;
            valueSetter.call(input, value);
            input.dispatchEvent(new Event('input', { bubbles: true }));
          }

          function loginFields() {
            const email = document.getElementById('auth-email');
            const password = document.getElementById('auth-password');
            // current-password = Sign in; first-run setup uses new-password.
            return email && password && password.getAttribute('autocomplete') === 'current-password'
              ? { email, password }
              : null;
          }

          // Returns true when Email held something that is not an address and was replaced.
          function guard(onSubmit) {
            const fields = loginFields();
            if (!fields) return false;
            const { email, password } = fields;
            if (askedFor !== email) {
              askedFor = email;
              webview.postMessage('{{{RequestMessage}}}');
            }
            const value = email.value.trim();
            if (value && !value.includes('@') && (onSubmit || !typed.has(email))) {
              typed.delete(email);
              setValue(password, '');
              setValue(email, accountEmail || '');
              (accountEmail ? password : email).focus();
              return true;
            }
            if (!value && accountEmail && email.dataset.launcherFilled !== '1') {
              email.dataset.launcherFilled = '1';
              setValue(email, accountEmail);
              password.focus();
            }
            return false;
          }

          webview.addEventListener('message', (e) => {
            const message = e.data;
            if (!message || message.type !== '{{{ReplyType}}}') return;
            accountEmail = typeof message.email === 'string' && message.email.includes('@') ? message.email : null;
            guard(false);
          });

          // Keystrokes and pastes arrive as InputEvent; autofill, a picked suggestion and
          // scripts do not (or say insertReplacementText). Autofill sets Email first and
          // Password right after, so the check waits a tick to clear the Password too.
          document.addEventListener('input', (e) => {
            if (!e.target || e.target.id !== 'auth-email') return;
            const byUser = e.isTrusted && e instanceof InputEvent && e.inputType !== 'insertReplacementText';
            if (byUser) {
              typed.add(e.target);
            } else {
              typed.delete(e.target);
              schedule();
            }
          }, true);

          // A capture listener on window runs before React's handler on its root element.
          window.addEventListener('submit', (e) => {
            const fields = loginFields();
            if (!fields || !(e.target instanceof Node) || !e.target.contains(fields.email)) return;
            if (guard(true)) {
              e.preventDefault();
              e.stopImmediatePropagation();
            }
          }, true);

          // Chromium marks autofilled fields with :-webkit-autofill; an animation on it is the
          // one event a page gets for a fill that sends no input event.
          function addAutofillProbe() {
            const style = document.createElement('style');
            style.textContent = '@keyframes launcher-autofill{from{opacity:1}to{opacity:1}}'
              + '#auth-email:-webkit-autofill{animation:launcher-autofill 1ms}';
            (document.head || document.documentElement).appendChild(style);
          }
          document.addEventListener('animationstart', (e) => {
            if (e.animationName === 'launcher-autofill') schedule();
          }, true);

          // The form is rendered by React after load and again after every sign-out.
          let queued = false;
          function schedule() {
            if (queued) return;
            queued = true;
            setTimeout(() => { queued = false; guard(false); }, 0);
          }
          new MutationObserver(schedule).observe(document, { childList: true, subtree: true });
          if (document.readyState === 'loading') {
            document.addEventListener('DOMContentLoaded', () => { addAutofillProbe(); schedule(); }, { once: true });
          } else {
            addAutofillProbe();
            schedule();
          }
        })();
        """;
}
