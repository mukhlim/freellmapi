using Krypton.Toolkit;

namespace FreeLLMAPI.Launcher;

/// <summary>
/// The global Krypton palette for the native shell (window, split containers, status bar):
/// Sparkle Blue, with standalone buttons and inputs given an 8px rounded, 2px steel-navy border
/// (inputs: black background, silver text), so Krypton's own dialogs match the web panels.
/// </summary>
internal static class Theme
{
    public const int Rounding = 8;
    public const int BorderWidth = 2;
    // Steel navy, as the web panels' control edges (ui/src/styles.css --color-edge).
    public static readonly Color BorderColor = Color.FromArgb(0x4A, 0x56, 0x70);
    public static readonly Color InputBack = Color.Black;
    public static readonly Color InputText = Color.Silver;

    /// <summary>Behind the dashboard; matches the placeholder page.</summary>
    public static readonly Color Page = Color.FromArgb(0x0D, 0x11, 0x17);
    // Secondary text; light enough to read on Sparkle Blue's blue-grey panels.
    public static readonly Color Muted = Color.FromArgb(0xD5, 0xDC, 0xE8);
    public static readonly Color Error = Color.FromArgb(0xFF, 0x7B, 0x72);
    public static readonly Color Link = Color.FromArgb(0x9E, 0xCB, 0xFF);
    /// <summary>
    /// Between the status bar's labels: lighter than the whole strip gradient (#636C87 → #2D313D)
    /// so it stays visible, far quieter than the text.
    /// </summary>
    public static readonly Color StatusSeparator = Color.FromArgb(0x85, 0x8F, 0xA6);
    /// <summary>The status bar's network progress: black track, yellow-green fill inside it.</summary>
    public static readonly Color NetProgressBack = Color.Black;
    public static readonly Color NetProgress = Color.YellowGreen;
    /// <summary>Behind the control panel while it loads; black like the page and the log (ui/src/styles.css --color-code).</summary>
    public static readonly Color PanelBack = Color.Black;
    /// <summary>Main foreground colour of the web panels, also used for the title-bar pane icons.</summary>
    public static readonly Color PanelText = Color.FromArgb(0xEE, 0xF1, 0xF6);

    // Held so the global palette registration lives as long as the app.
    private static KryptonManager? _manager;

    public static void Install()
    {
        var palette = new KryptonCustomPaletteBase
        {
            BasePalette = KryptonManager.GetPaletteForMode(PaletteMode.SparkleBlue),
        };

        StyleBorder(palette.ButtonStyles.ButtonStandalone.StateCommon.Border);

        var input = palette.InputControlStyles.InputControlStandalone.StateCommon;
        StyleBorder(input.Border);
        input.Back.Color1 = InputBack;
        input.Content.ShortText.Color1 = InputText;
        input.Content.LongText.Color1 = InputText;

        _manager = new KryptonManager
        {
            GlobalCustomPalette = palette,
            GlobalPaletteMode = PaletteMode.Custom,
            GlobalApplyToolstrips = true,
            ShowAdministratorSuffix = false,
        };
    }

    private static void StyleBorder(PaletteBorder border)
    {
        border.DrawBorders = PaletteDrawBorders.All;
        border.Rounding = Rounding;
        border.Width = BorderWidth;
        border.Color1 = BorderColor;
        border.Color2 = BorderColor;
        border.GraphicsHint = PaletteGraphicsHint.AntiAlias;
    }
}

/// <summary>Maps the WinForms MessageBox vocabulary onto <see cref="KryptonMessageBox"/>.</summary>
internal static class Dialogs
{
    public static DialogResult Show(IWin32Window? owner, string text, string caption,
        MessageBoxButtons buttons = MessageBoxButtons.OK, MessageBoxIcon icon = MessageBoxIcon.None)
    {
        var kryptonButtons = buttons == MessageBoxButtons.YesNo ? KryptonMessageBoxButtons.YesNo : KryptonMessageBoxButtons.OK;
        var kryptonIcon = icon switch
        {
            MessageBoxIcon.Error => KryptonMessageBoxIcon.Error,
            MessageBoxIcon.Warning => KryptonMessageBoxIcon.Warning,
            MessageBoxIcon.Question => KryptonMessageBoxIcon.Question,
            MessageBoxIcon.Information => KryptonMessageBoxIcon.Information,
            _ => KryptonMessageBoxIcon.None,
        };
        return owner is Control { Visible: true }
            ? KryptonMessageBox.Show(owner, text, caption, kryptonButtons, kryptonIcon)
            : KryptonMessageBox.Show(text, caption, kryptonButtons, kryptonIcon);
    }
}
