namespace FreeLLMAPI.Launcher;

internal static class Program
{
    private const string MutexName = @"Local\FreeLLMAPI.Launcher";
    internal const string ShowEventName = @"Local\FreeLLMAPI.Launcher.Show";
    internal const string ExitEventName = @"Local\FreeLLMAPI.Launcher.Exit";

    [STAThread]
    private static void Main(string[] args)
    {
        bool exit = args.Contains("--exit", StringComparer.OrdinalIgnoreCase);
        using var mutex = new Mutex(true, MutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            // Another launcher already owns the tray icon and the server. Ask it to show itself,
            // or with --exit to shut down cleanly: server stopped, WebView2 profile flushed (a
            // killed launcher can lose the dashboard's saved login).
            try
            {
                using var request = EventWaitHandle.OpenExisting(exit ? ExitEventName : ShowEventName);
                request.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { }
            return;
        }
        if (exit) return; // Nothing running to stop.

        ApplicationConfiguration.Initialize();
        // Dark native scrollbars inside the black Krypton text boxes.
#pragma warning disable WFO5001 // Experimental API
        Application.SetColorMode(SystemColorMode.Dark);
#pragma warning restore WFO5001
        Theme.Install();
        bool startHidden = args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
        Application.Run(new MainForm(startHidden));
    }
}
