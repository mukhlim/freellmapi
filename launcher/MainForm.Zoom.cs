using Microsoft.Web.WebView2.WinForms;

namespace FreeLLMAPI.Launcher;

// Zoom (Ctrl + wheel, Ctrl +/-/0) kept across launches, per group of panes: the dashboard, the control panel's tabs and the
// log's pages each share one zoom, so zooming one tab zooms its siblings too. Saved in UiState (ui-state.json).
internal sealed partial class MainForm
{
    private readonly Dictionary<string, List<WebView2>> _zoomGroups = [];
    private bool _applyingZoom;

    /// <summary>Gives a pane its group's saved zoom and keeps the group in step when it changes. Call once its WebView2 is ready.</summary>
    private void TrackZoom(WebView2 view, string group)
    {
        if (!_zoomGroups.TryGetValue(group, out var views)) _zoomGroups[group] = views = [];
        if (views.Contains(view)) return;
        views.Add(view);
        if (_ui.Zoom(group) is { } saved && Math.Abs(view.ZoomFactor - saved) > 0.001) Apply(view, saved);
        view.ZoomFactorChanged += (_, _) =>
        {
            if (_applyingZoom) return;
            double zoom = view.ZoomFactor;
            _ui.SetZoom(group, zoom);
            foreach (var other in views)
                if (!ReferenceEquals(other, view) && Math.Abs(other.ZoomFactor - zoom) > 0.001) Apply(other, zoom);
        };
    }

    private void Apply(WebView2 view, double zoom)
    {
        _applyingZoom = true;
        try { view.ZoomFactor = zoom; }
        finally { _applyingZoom = false; }
    }
}
