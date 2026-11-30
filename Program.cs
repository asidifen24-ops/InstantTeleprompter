using System.IO;
using System.Threading;
using System.Windows;

namespace InstantTeleprompter;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        using var processLock = new Mutex(true, @"Local\InstantTeleprompter.Windows", out bool first);
        if (!first)
        {
            MessageBox.Show("即时提词已在运行。", "即时提词", MessageBoxButton.OK, MessageBoxImage.Information);
            return 0;
        }

        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                "InstantTeleprompter", "Session.json");
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        var window = new MainWindow(new Session(path));
        app.MainWindow = window;
        return app.Run(window);
    }
}
