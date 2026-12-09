using System.IO.Pipes;
using Avalonia;

namespace RadioPit.Desktop;

sealed class Program
{
    const string MutexName = "RadioPitDesktop.SingleInstance";
    const string PipeName = "RadioPitDesktop.Activate";
    public static bool StartMinimized { get; private set; }
    public static event Action? ActivationRequested;

    [STAThread]
    public static int Main(string[] args)
    {
        // Installer/updater hooks (Velopack). Must run first; returns immediately on a normal start.
        Velopack.VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ => { try { RadioPit.Platform.Windows.Autostart.Set(false, ""); } catch { } })
            .Run();

        StartMinimized = args.Contains("--minimized");
        using var mutex = new Mutex(true, MutexName, out var first);
        if (!first)
        {
            // Another instance is running: ask it to show its window, then exit.
            try { using var c = new NamedPipeClientStream(".", PipeName, PipeDirection.Out); c.Connect(1500); c.WriteByte(1); } catch { }
            return 0;
        }
        _ = Task.Run(ListenForActivation);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    static async Task ListenForActivation()
    {
        while (true)
        {
            try
            {
                await using var s = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await s.WaitForConnectionAsync();
                ActivationRequested?.Invoke();
            }
            catch { await Task.Delay(1000); }
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
