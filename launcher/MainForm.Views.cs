using System.Runtime.InteropServices;
using Krypton.Navigator;
using Krypton.Toolkit;
using Microsoft.Web.WebView2.WinForms;

namespace FreeLLMAPI.Launcher;

// Native OneNote tabs along the bottom of the right panel and the log, as in NineRouterOS.
internal sealed partial class MainForm
{
    // BarTabGroup lays out each page's WebView2; BarTabOnly leaves the pages at their default size.
    private readonly KryptonNavigator _controlsNavigator = new() { Dock = DockStyle.Fill, NavigatorMode = NavigatorMode.BarTabGroup };
    private readonly KryptonPage _serverPage = new() { Text = "Server", TextTitle = "Server", UniqueName = "server" };
    private readonly KryptonPage _appPage = new() { Text = "FreeLLMAPI", TextTitle = "FreeLLMAPI", UniqueName = "freellmapi" };
    private readonly KryptonPage _launcherPage = new() { Text = "Launcher", TextTitle = "Launcher", UniqueName = "launcher" };
    private readonly WebView2 _appView = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.PanelBack };
    private readonly WebView2 _launcherView = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.PanelBack };
    private Task? _appInit;
    private Task? _launcherInit;

    private readonly KryptonNavigator _logNavigator = new() { Dock = DockStyle.Fill, NavigatorMode = NavigatorMode.BarTabGroup };
    private readonly KryptonPage _processPage = new() { Text = "Process", TextTitle = "Process", UniqueName = "process" };
    private readonly KryptonPage _modelsPage = new() { Text = "Models", TextTitle = "Models", UniqueName = "models" };
    private readonly WebView2 _modelsView = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Black };
    private Task? _modelsInit;

    private void BuildPanelPages()
    {
        _serverPage.Controls.Add(_controlsView);
        _appPage.Controls.Add(_appView);
        _launcherPage.Controls.Add(_launcherView);
        _controlsNavigator.Pages.AddRange([_serverPage, _appPage, _launcherPage]);
        StyleNavigator(_controlsNavigator);
        _controlsNavigator.SelectedPage = _serverPage;
        _controlsNavigator.SelectedPageChanged += async (_, _) => await InitSelectedControlsAsync();
        _mainSplit.Panel2.Controls.Add(_controlsNavigator);

        _processPage.Controls.Add(_logView);
        _modelsPage.Controls.Add(_modelsView);
        _logNavigator.Pages.AddRange([_processPage, _modelsPage]);
        StyleNavigator(_logNavigator);
        _logNavigator.SelectedPage = _processPage;
        _logNavigator.SelectedPageChanged += async (_, _) => await InitSelectedLogAsync();
        _contentSplit.Panel2.Controls.Add(_logNavigator);
    }

    private static void StyleNavigator(KryptonNavigator navigator)
    {
        navigator.Bar.BarOrientation = VisualOrientation.Bottom;
        navigator.Bar.TabStyle = TabStyle.OneNote;
        navigator.Bar.TabBorderStyle = TabBorderStyle.OneNote;
        navigator.Bar.ItemAlignment = RelativePositionAlign.Near;
        navigator.StateCommon!.Page.Color1 = Theme.PanelBack;
        navigator.StateSelected.Tab.Back.ColorStyle = PaletteColorStyle.Solid;
        navigator.StateSelected.Tab.Back.Color1 = Theme.PanelBack;
        navigator.StateSelected.Tab.Back.Color2 = Theme.PanelBack;
        navigator.StateSelected.Tab.Content.ShortText.Color1 = Theme.PanelText;
        navigator.Button.CloseButtonDisplay = ButtonDisplay.Hide;
        navigator.Button.ContextButtonDisplay = ButtonDisplay.Hide;
        navigator.Button.PreviousButtonDisplay = ButtonDisplay.Hide;
        navigator.Button.NextButtonDisplay = ButtonDisplay.Hide;
    }

    // Additional WebView2 panes are initialised once, on their first selection.
    private async Task InitSelectedControlsAsync()
    {
        if (_webEnv == null || !_panelsStarted) return;
        var page = _controlsNavigator.SelectedPage;
        try
        {
            if (ReferenceEquals(page, _appPage)) await (_appInit ??= InitPanelAsync(_appView, "/controls/freellmapi"));
            else if (ReferenceEquals(page, _launcherPage)) await (_launcherInit ??= InitPanelAsync(_launcherView, "/controls/launcher"));
        }
        catch (Exception ex) when (ex is ArgumentException or COMException or InvalidOperationException)
        {
            if (ReferenceEquals(page, _appPage)) _appInit = null;
            else if (ReferenceEquals(page, _launcherPage)) _launcherInit = null;
            Log($"The {page?.Text} control panel could not be created: {ex.Message}");
        }
    }

    private async Task InitSelectedLogAsync()
    {
        if (_webEnv == null || !_panelsStarted || !ReferenceEquals(_logNavigator.SelectedPage, _modelsPage)) return;
        try
        {
            await (_modelsInit ??= InitPanelAsync(_modelsView, "/log/models"));
        }
        catch (Exception ex) when (ex is ArgumentException or COMException or InvalidOperationException)
        {
            _modelsInit = null;
            Log("The Models log page could not be created: " + ex.Message);
        }
    }
}
