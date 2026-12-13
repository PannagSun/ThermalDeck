using System.Windows;

namespace ThermalDeck;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Global exception handlers
        DispatcherUnhandledException += (s, args) =>
        {
            MessageBox.Show($"UI Thread Error: {args.Exception.Message}\n\n{args.Exception.StackTrace}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        TaskScheduler.UnobservedTaskException += (s, args) =>
        {
            MessageBox.Show($"Background Task Error: {args.Exception.Message}\n\n{args.Exception.StackTrace}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
            args.SetObserved();
        };

        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                MessageBox.Show($"Fatal Error: {ex.Message}\n\n{ex.StackTrace}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        };

        var args = Environment.GetCommandLineArgs();
        var startMinimized = args.Any(arg => arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        var mainWindow = new MainWindow();
        if (startMinimized)
        {
            mainWindow.WindowState = WindowState.Minimized;
        }
        mainWindow.Show();
    }
}