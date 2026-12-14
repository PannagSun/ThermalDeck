using System;
using System.Threading;
using System.Windows;

namespace ThermalDeck;

public partial class App : Application
{
    private static Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Single-instance check (use Local namespace to avoid admin requirement)
        const string mutexName = "Local\\ThermalDeck_SingleInstance";
        bool createdNew;
        try
        {
            _singleInstanceMutex = new Mutex(true, mutexName, out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            // Fallback: skip single-instance check if mutex creation fails
            createdNew = true;
        }

        if (!createdNew)
        {
            // Another instance is running - activate it and exit
            MessageBox.Show("ThermalDeck is already running.", "ThermalDeck", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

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

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}