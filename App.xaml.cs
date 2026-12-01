using Microsoft.UI.Xaml;

namespace LauncherVI;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) =>
        {
            LogCrash("xaml", args.Exception);
        };

        // 0xC000027B (stowed exception) bypasses Application.UnhandledException when the
        // fault happens off the UI thread, so the domain-level hooks are the only place
        // that can record those. They run too late to recover, but the log names the cause.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogCrash("domain", args.ExceptionObject as Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("task", args.Exception);
        };
    }

    private static void LogCrash(string source, Exception? error)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Engine.LauncherPaths.LogDir);
            string thread = Environment.CurrentManagedThreadId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            System.IO.File.AppendAllText(Engine.LauncherPaths.LogFile,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [crash:{source}] thread={thread} {error}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never mask the original failure.
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Engine.LauncherRuntime.Start();
        bool isProtocol = LauncherProtocol.TryGetActivation(args.Arguments, Environment.GetCommandLineArgs(), out var activation);
        if (isProtocol && activation == LauncherProtocolActivation.Open && LauncherProtocol.TryReturnToRunningWindow())
        {
            Exit();
            return;
        }

        var window = new MainWindow();
        _window = window;
        string icon = System.IO.Path.Combine(AppContext.BaseDirectory, "assets", "launcher-vi.ico");
        if (System.IO.File.Exists(icon))
            window.AppWindow.SetIcon(icon);
        if (isProtocol)
            window.HandleProtocolActivation(activation);

        window.Activate();
    }

    /// <summary>The main window's HWND, needed by the file and folder pickers.</summary>
    internal static nint MainWindowHandle()
    {
        if (Current is not App app || app._window is null)
            return IntPtr.Zero;
        return WinRT.Interop.WindowNative.GetWindowHandle(app._window);
    }
}
