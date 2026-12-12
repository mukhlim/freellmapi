using Microsoft.Web.WebView2.Core;

namespace FreeLLMAPI.Launcher;

/// <summary>
/// The same tooltips and scrollbars in every pane (the dashboard and the launcher's own panels), injected into each page:
/// <list type="bullet">
/// <item>Tooltips: a page's <c>title</c> tooltips are drawn by the browser and cannot be styled, so the script moves each title
///   into a tooltip of its own when the pointer rests on it: themed like the launcher, with a tail pointing at the element, a
///   short text on one line and a longer one wrapped to about a credit card's proportions (85.6 × 54 mm, 1.586 : 1).</item>
/// <item>Scrollbars: thin (6 px), dim until hovered, with no arrow buttons. Chromium ignores <c>::-webkit-scrollbar</c> on an
///   element whose <c>scrollbar-width</c> or <c>scrollbar-color</c> is set, so those are reset first.</item>
/// </list>
/// </summary>
internal static class PageChrome
{
    public static Task ApplyAsync(CoreWebView2 core) => core.AddScriptToExecuteOnDocumentCreatedAsync(Script);

    private const string Script = """
        (() => {
          if (window.__launcherChrome) return;
          window.__launcherChrome = true;

          const css = `
            * { scrollbar-width: auto !important; scrollbar-color: auto !important; }
            ::-webkit-scrollbar { width: 6px !important; height: 6px !important; background: transparent !important; }
            ::-webkit-scrollbar-track, ::-webkit-scrollbar-corner { background: transparent !important; }
            ::-webkit-scrollbar-thumb { background: rgba(150, 160, 180, .22) !important; border-radius: 3px !important; border: 0 !important; }
            ::-webkit-scrollbar-thumb:hover { background: rgba(150, 160, 180, .45) !important; }
            ::-webkit-scrollbar-button { display: none !important; width: 0 !important; height: 0 !important; }
            #launcher-tip { position: fixed; z-index: 2147483647; pointer-events: none; box-sizing: border-box; left: -9999px; top: 0;
              padding: 8px 11px; border-radius: 8px; background: #1A212E; color: #EEF1F6; border: 1px solid #4A5670;
              box-shadow: 0 6px 18px rgba(0, 0, 0, .45); font: 12px/1.45 "Segoe UI", system-ui, sans-serif; text-align: left;
              white-space: pre-line; overflow-wrap: break-word; opacity: 0; transition: opacity .12s; }
            #launcher-tip.on { opacity: 1; }
            #launcher-tip::after { content: ""; position: absolute; left: var(--tail-x, 50%); width: 9px; height: 9px;
              background: #1A212E; border: 1px solid #4A5670; transform: translateX(-50%) rotate(45deg); }
            #launcher-tip[data-side="top"]::after { bottom: -6px; border-top: 0; border-left: 0; }
            #launcher-tip[data-side="bottom"]::after { top: -6px; border-bottom: 0; border-right: 0; }`;

          const addStyle = () => {
            if (document.getElementById('launcher-chrome')) return;
            const style = document.createElement('style');
            style.id = 'launcher-chrome';
            style.textContent = css;
            (document.head || document.documentElement).appendChild(style);
          };
          if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', addStyle);
          else addStyle();
          // A framework that rebuilds <head> may drop the style: put it back. Observes the document itself: this runs when the
          // document is created, before <html> exists (documentElement is still null then).
          new MutationObserver(() => { if (document.head && !document.getElementById('launcher-chrome')) addStyle(); })
            .observe(document, { childList: true, subtree: true });

          const CARD = 1.586, ONE_LINE = 280, MIN_W = 140, GAP = 10, DELAY = 450;
          let tip = null, target = null, timer = 0;

          const tipElement = () => {
            if (!tip || !tip.isConnected) {
              tip = document.createElement('div');
              tip.id = 'launcher-tip';
              tip.setAttribute('role', 'tooltip');
              document.body.appendChild(tip);
            }
            return tip;
          };

          // Take the title off the element so the browser's own tooltip never shows; keep it for screen readers.
          const take = el => {
            const title = el.getAttribute('title');
            if (title) {
              el.dataset.launcherTitle = title;
              el.removeAttribute('title');
              if (!el.hasAttribute('aria-label') && !el.hasAttribute('aria-description')) el.setAttribute('aria-description', title);
            }
            return (el.dataset.launcherTitle || '').trim();
          };

          // One line when it is short; otherwise the width whose box comes closest to a credit card's proportions.
          const size = (el, text) => {
            el.textContent = text;
            el.style.width = 'max-content';
            const maxW = Math.min(420, innerWidth - 16);
            if (el.getBoundingClientRect().width <= Math.min(ONE_LINE, maxW) && !text.includes('\n')) return;
            let best = maxW, bestDiff = Infinity;
            for (let w = MIN_W; w <= maxW; w += 10) {
              el.style.width = w + 'px';
              const r = el.getBoundingClientRect();
              const diff = Math.abs(r.width / r.height - CARD);
              if (diff < bestDiff) { bestDiff = diff; best = w; }
            }
            el.style.width = best + 'px';
          };

          // Above the element, or below it when there is no room; the tail points at the element's middle.
          const place = (el, anchor) => {
            const a = anchor.getBoundingClientRect(), t = el.getBoundingClientRect();
            let side = 'top', top = a.top - t.height - GAP;
            if (top < 4) { side = 'bottom'; top = a.bottom + GAP; }
            const middle = a.left + a.width / 2;
            const left = Math.min(Math.max(4, middle - t.width / 2), innerWidth - t.width - 4);
            el.dataset.side = side;
            el.style.left = left + 'px';
            el.style.top = top + 'px';
            el.style.setProperty('--tail-x', Math.min(Math.max(12, middle - left), t.width - 12) + 'px');
          };

          const show = anchor => {
            const text = take(anchor);
            if (!text || !document.body) return;
            const el = tipElement();
            el.classList.remove('on');
            el.style.left = '-9999px';
            size(el, text);
            place(el, anchor);
            el.classList.add('on');
          };

          const hide = () => {
            clearTimeout(timer);
            target = null;
            if (tip) { tip.classList.remove('on'); tip.style.left = '-9999px'; }
          };

          document.addEventListener('pointerover', e => {
            const el = e.target instanceof Element ? e.target.closest('[title], [data-launcher-title]') : null;
            if (el === target) { if (el) take(el); return; }
            hide();
            if (!el || el === document.documentElement || el === document.body) return;
            take(el);
            target = el;
            timer = setTimeout(() => { if (target === el && el.isConnected) show(el); }, DELAY);
          }, true);
          document.addEventListener('pointerout', e => {
            if (target && !(e.relatedTarget instanceof Node && target.contains(e.relatedTarget))) hide();
          }, true);
          for (const type of ['pointerdown', 'keydown', 'wheel', 'blur']) window.addEventListener(type, hide, true);
          document.addEventListener('scroll', hide, true);
        })();
        """;
}
