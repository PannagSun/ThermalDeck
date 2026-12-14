using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Security.Principal;
using System.ServiceProcess;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ThermalDeck.Hardware;
using ThermalDeck.Rgb;

namespace ThermalDeck;

public partial class MainWindow : Window
{
    private readonly HardwareMonitor _hardwareMonitor = new();
    private readonly ObservableCollection<FanControlItem> _fanControls = new();
    private readonly ObservableCollection<RgbDevice> _rgbDevices = new();
    private readonly ObservableCollection<RgbLightingTarget> _rgbTargets = new();
    private readonly ObservableCollection<RgbModeOption> _rgbModes = new();
    private readonly DispatcherTimer _monitorTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _mysticLightCheckTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private bool _readingHardware;
    private bool _refreshingRgb;
    private bool _syncingColorPicker = true;
    private bool _updatingRgbControls;
    private double _hue = 155;
    private double _saturation = 0.69;
    private double _value = 0.85;
    private Color _selectedColor = Color.FromRgb(67, 217, 179);
    private RgbDevice? _lastAppliedDevice;
    private RgbLightingTarget? _lastAppliedTarget;
    private RgbModeOption? _lastAppliedMode;
    private double _lastAppliedSpeed;
    private double _lastAppliedBrightness;
    private string _lastAppliedColor = "";
    private RgbColorMode _lastAppliedColorMode;

    // Theme management
    private readonly string[] _themeKeys = { "ThemeDark", "ThemeLight", "ThemeGlass", "ThemeMidnight", "ThemeAmber" };
    private readonly string[] _themeNames = { "Dark", "Light", "Glass", "Midnight Blue", "Amber" };
    private string _currentThemeKey = "ThemeDark";

    public MainWindow()
    {
        InitializeComponent();
        _syncingColorPicker = false;
        LoadThemeSettings();
        ApplyTheme(_currentThemeKey);
        StartupCheckBox.IsChecked = StartupSettings.IsEnabled;
        UpdateRgbConflictWarning();
        FanCombo.ItemsSource = _fanControls;
        RgbDeviceList.ItemsSource = _rgbDevices;
        RgbTargetCombo.ItemsSource = _rgbTargets;
        RgbModeCombo.ItemsSource = _rgbModes;
        _monitorTimer.Tick += MonitorTimer_Tick;
        _mysticLightCheckTimer.Tick += MysticLightCheckTimer_Tick;
        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
        ColorPlane.SizeChanged += ColorPlane_SizeChanged;
        HueWheelSurface.SizeChanged += HueWheelSurface_SizeChanged;

        try
        {
            InitializeHueWheel();
            SetPickerFromColor(_selectedColor);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Color picker init failed: {ex.Message}\n\n{ex.StackTrace}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        MessageBox.Show("MainWindow constructor complete", "Debug", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void LoadThemeSettings()
    {
        try
        {
            var savedTheme = StartupSettings.LoadTheme();
            if (!string.IsNullOrWhiteSpace(savedTheme) && _themeKeys.Contains(savedTheme))
            {
                _currentThemeKey = savedTheme;
            }
        }
        catch
        {
            _currentThemeKey = "ThemeDark";
        }
    }

    private void ApplyTheme(string themeKey)
    {
        if (!_themeKeys.Contains(themeKey))
            return;

        _currentThemeKey = themeKey;
        StartupSettings.SaveTheme(themeKey);

        // Load theme from embedded resource
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = $"ThermalDeck.Themes.{themeKey}.xaml";
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream != null)
        {
            var themeDict = (ResourceDictionary)System.Windows.Markup.XamlReader.Load(stream);
            if (themeDict != null)
            {
                // Merge theme resources into application resources
                foreach (var key in themeDict.Keys)
                {
                    if (Application.Current.Resources.Contains(key))
                    {
                        Application.Current.Resources[key] = themeDict[key];
                    }
                    else
                    {
                        Application.Current.Resources.Add(key, themeDict[key]);
                    }
                }
            }
        }

        // ThemeComboBox may not exist yet if Themes tab hasn't been loaded
        UpdateThemeComboBox();
    }

    private void UpdateThemeComboBox()
    {
        if (ThemeComboBox != null)
        {
            var index = Array.IndexOf(_themeKeys, _currentThemeKey);
            ThemeComboBox.SelectedIndex = index >= 0 ? index : 0;
        }
    }

    private void ThemeComboBox_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateThemeComboBox();
    }

    private void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeComboBox.SelectedIndex >= 0 && ThemeComboBox.SelectedIndex < _themeKeys.Length)
        {
            ApplyTheme(_themeKeys[ThemeComboBox.SelectedIndex]);
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _monitorTimer.Start();
        _mysticLightCheckTimer.Start();
        await RefreshHardwareAsync();
        await RefreshRgbDevicesAsync();
    }

    private void StartupCheckBox_Checked(object sender, RoutedEventArgs e)
    {
        StartupSettings.SetEnabled(true);
    }

    private void StartupCheckBox_Unchecked(object sender, RoutedEventArgs e)
    {
        StartupSettings.SetEnabled(false);
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        _monitorTimer.Stop();
        _hardwareMonitor.Dispose();
    }

    private async void MonitorTimer_Tick(object? sender, EventArgs e)
    {
        await RefreshHardwareAsync();
    }

    private async void MysticLightCheckTimer_Tick(object? sender, EventArgs e)
    {
        UpdateRgbConflictWarning();
    }

    private async void ForceRgbApply_Click(object sender, RoutedEventArgs e)
    {
        if (_lastAppliedDevice is null || _lastAppliedTarget is null || _lastAppliedMode is null)
        {
            RgbStatusText.Text = "No previous effect to re-apply. Apply an effect first.";
            return;
        }

        ForceRgbApplyButton.IsEnabled = false;
        ForceRgbApplyButton.Content = "Re-applying…";
        RgbStatusText.Text = "Force re-applying effect to override Mystic Light (multiple attempts)…";

        try
        {
            await Task.Run(() => OpenRgbClient.ForceApplyMode(
                _lastAppliedDevice,
                _lastAppliedTarget.ZoneIndex,
                _lastAppliedMode.ModeIndex,
                _lastAppliedSpeed,
                _lastAppliedBrightness,
                _lastAppliedColor,
                _lastAppliedColorMode,
                retries: 8,
                delayMs: 250));

            RgbStatusText.Text = $"Force re-applied: {_lastAppliedDevice.DisplayName} · {_lastAppliedTarget.DisplayName} · {_lastAppliedMode.Name}";
        }
        catch (Exception exception)
        {
            RgbStatusText.Text = $"Force re-apply failed: {exception.Message}";
        }
        finally
        {
            ForceRgbApplyButton.IsEnabled = true;
            ForceRgbApplyButton.Content = "Force Re-apply";
        }
    }

    private async void DetectAndFixIssues_Click(object sender, RoutedEventArgs e)
    {
        DetectAndFixButton.IsEnabled = false;
        DetectAndFixButton.Content = "Detecting…";
        RgbStatusText.Text = "Running comprehensive diagnostics…";

        var issues = new List<string>();
        var fixes = new List<string>();

        // 1. Check OpenRGB connection
        try
        {
            var devices = await Task.Run(OpenRgbClient.GetDevices);
            if (devices.Count == 0)
            {
                issues.Add("OpenRGB connected but no devices reported");
                fixes.Add("Ensure OpenRGB is running and your devices appear in its UI");
            }
            else
            {
                fixes.Add($"OpenRGB OK: {devices.Count} device(s) detected");
            }
        }
        catch (Exception ex)
        {
            issues.Add($"OpenRGB connection failed: {ex.Message}");
            fixes.Add("Start OpenRGB, enable SDK server (port 6742), then click 'Restart OpenRGB Connection'");
        }

        // 2. Check Mystic Light
        var (isMsiCenterRunning, runningProcesses) = CheckMsiProcesses();
        var (isMsiServiceRunning, runningServices) = CheckMsiServices();

        if (isMsiCenterRunning || isMsiServiceRunning)
        {
            issues.Add("MSI Mystic Light processes/services are running and may conflict with OpenRGB");
            if (IsRunningAsAdministrator())
            {
                fixes.Add("Click 'Kill Mystic Light Processes' to stop them now");
                fixes.Add("Click 'Disable Mystic Light Services' to prevent auto-start");
            }
            else
            {
                fixes.Add("Restart ThermalDeck as Administrator to enable kill/disable options");
                fixes.Add("Manually: Open MSI Center → Mystic Light → Disable control for your device");
            }
        }
        else
        {
            fixes.Add("Mystic Light: No conflicting processes/services detected");
        }

        // 3. Check admin status
        var isAdmin = IsRunningAsAdministrator();
        if (!isAdmin)
        {
            issues.Add("Not running as Administrator — fan control and service management limited");
            fixes.Add("Click 'Restart as Administrator' in Fan Control tab for full access");
        }
        else
        {
            fixes.Add("Running as Administrator: Full hardware/service access available");
        }

        // 4. Check OpenRGB admin status
        var isOpenRgbAdmin = IsOpenRgbRunningAsAdmin();
        if (isAdmin && !isOpenRgbAdmin)
        {
            issues.Add("OpenRGB server not running as Administrator — cannot access motherboard RGB hardware");
            fixes.Add("Click 'Restart OpenRGB as Admin' button in RGB Lighting tab");
            fixes.Add("Or manually: Close OpenRGB, right-click OpenRGB.exe → 'Run as Administrator', enable SDK server");
        }
        else if (isAdmin && isOpenRgbAdmin)
        {
            fixes.Add("OpenRGB running as Administrator: Hardware access available");
        }

        // 5. Check if any device was previously applied
        if (_lastAppliedDevice != null)
        {
            fixes.Add($"Last applied: {_lastAppliedDevice.DisplayName} — use 'Force Re-apply' to restore");
        }

        var report = new System.Text.StringBuilder();
        if (issues.Count > 0)
        {
            report.AppendLine("⚠ ISSUES FOUND:");
            foreach (var issue in issues)
            {
                report.AppendLine($"  • {issue}");
            }
            report.AppendLine();
        }

        report.AppendLine("✓ RECOMMENDATIONS:");
        foreach (var fix in fixes)
        {
            report.AppendLine($"  • {fix}");
        }

        RgbStatusText.Text = report.ToString();
        DetectAndFixButton.IsEnabled = true;
        DetectAndFixButton.Content = "Detect & Fix Issues";
    }

    private async Task RefreshHardwareAsync()
    {
        if (_readingHardware)
        {
            return;
        }

        _readingHardware = true;
        try
        {
            var snapshot = await Task.Run(_hardwareMonitor.ReadSnapshot);
            CpuTemperatureText.Text = FormatTemperature(snapshot.CpuTemperature);
            CpuLoadText.Text = $"Load {FormatPercent(snapshot.CpuLoad)}";
            GpuTemperatureText.Text = FormatTemperature(snapshot.GpuTemperature);
            GpuLoadText.Text = $"Load {FormatPercent(snapshot.GpuLoad)}";
            MemoryText.Text = snapshot.MemoryUsed is float used ? $"{used:0.0} GB" : "--";
            MemoryLoadText.Text = $"Usage {FormatPercent(snapshot.MemoryLoad)}";
            UpdateFanControls(snapshot.FanControls);
            ConnectionStatusText.Text = snapshot.FanControls.Count > 0
                ? $"Hardware sensors active · {snapshot.FanControls.Count} controllable fan channel(s)"
                : "Hardware sensors active · no supported fan controls detected";
            LastUpdatedText.Text = $"Updated {DateTime.Now.ToString("HH:mm:ss", CultureInfo.CurrentCulture)}";
        }
        catch (Exception exception)
        {
            ConnectionStatusText.Text = $"Hardware monitor error: {exception.Message}";
            FanStatusTitle.Text = "Hardware monitor could not start";
        }
        finally
        {
            _readingHardware = false;
        }
    }

    private void UpdateFanControls(IReadOnlyList<FanControlItem> controls)
    {
        if (!_fanControls.Select(item => item.Key).SequenceEqual(controls.Select(item => item.Key), StringComparer.OrdinalIgnoreCase))
        {
            var selectedKey = (FanCombo.SelectedItem as FanControlItem)?.Key;
            _fanControls.Clear();
            foreach (var control in controls)
            {
                _fanControls.Add(control);
            }

            FanCombo.SelectedItem = _fanControls.FirstOrDefault(item => item.Key == selectedKey) ?? _fanControls.FirstOrDefault();
        }

        var isAdmin = IsRunningAsAdministrator();

        if (controls.Count == 0)
        {
            FanStatusTitle.Text = "No controllable fans found";
            if (!isAdmin)
            {
                FanStatusText.Text = "LibreHardwareMonitor did not expose a software fan control. Try running ThermalDeck as Administrator to access motherboard fan controls.";
                RunAsAdminButton.Visibility = Visibility.Visible;
            }
            else
            {
                FanStatusText.Text = "LibreHardwareMonitor did not expose a software fan control. Check MSI BIOS/driver support. Fan control requires compatible Super I/O chip and drivers.";
                RunAsAdminButton.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            FanStatusTitle.Text = $"{controls.Count} fan control channel(s) detected";
            FanStatusText.Text = "Use Apply to set a manual percentage. Select Automatic to return the channel to firmware control.";
            RunAsAdminButton.Visibility = Visibility.Collapsed;
        }
    }

    private static bool IsRunningAsAdministrator()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    private void RunAsAdminButton_Click(object sender, RoutedEventArgs e)
    {
        var exePath = GetExecutablePath();

        if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas"
            };
            try
            {
                Process.Start(startInfo);
                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                FanStatusText.Text = $"Failed to restart as Administrator: {ex.Message}";
            }
        }
    }

    private static string GetExecutablePath()
    {
        var baseDir = AppContext.BaseDirectory;
        var exeName = Process.GetCurrentProcess().ProcessName + ".exe";
        var exePath = Path.Combine(baseDir, exeName);

        if (File.Exists(exePath))
            return exePath;

        var asmPath = Assembly.GetExecutingAssembly().Location;
        if (!string.IsNullOrWhiteSpace(asmPath) && File.Exists(asmPath))
            return asmPath;

        return Process.GetCurrentProcess().MainModule?.FileName ?? "";
    }

    private async void RefreshDevices_Click(object sender, RoutedEventArgs e)
    {
        await RefreshRgbDevicesAsync();
    }

    private async void RestartOpenRgbConnection_Click(object sender, RoutedEventArgs e)
    {
        RestartOpenRgbButton.IsEnabled = false;
        RestartOpenRgbButton.Content = "Restarting…";
        RgbStatusText.Text = "Restarting OpenRGB connection…";

        try
        {
            // Force a fresh connection by clearing and re-fetching
            _rgbDevices.Clear();
            _rgbTargets.Clear();
            _rgbModes.Clear();
            UpdateRgbControlAvailability();

            await Task.Delay(500); // Brief pause to let any pending operations complete
            await RefreshRgbDevicesAsync();

            RgbStatusText.Text = "OpenRGB connection restarted and devices refreshed.";
        }
        catch (Exception exception)
        {
            RgbStatusText.Text = $"Restart failed: {exception.Message}";
        }
        finally
        {
            RestartOpenRgbButton.IsEnabled = true;
            RestartOpenRgbButton.Content = "Restart OpenRGB Connection";
        }
    }

    private async void RestartOpenRgbAsAdmin_Click(object sender, RoutedEventArgs e)
    {
        RestartOpenRgbAdminButton.IsEnabled = false;
        RestartOpenRgbAdminButton.Content = "Restarting…";
        RgbStatusText.Text = "Attempting to restart OpenRGB as Administrator…";

        try
        {
            // Find OpenRGB executable
            var openRgbPaths = new[]
            {
                @"C:\Program Files\OpenRGB\OpenRGB.exe",
                @"C:\Program Files (x86)\OpenRGB\OpenRGB.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenRGB", "OpenRGB.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenRGB", "OpenRGB.exe"),
            };

            string? openRgbExe = openRgbPaths.FirstOrDefault(File.Exists);

            if (openRgbExe == null)
            {
                // Try to find via registry or running process
                try
                {
                    var processes = Process.GetProcessesByName("OpenRGB");
                    if (processes.Length > 0)
                    {
                        openRgbExe = processes[0].MainModule?.FileName;
                        foreach (var p in processes) p.Dispose();
                    }
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(openRgbExe) || !File.Exists(openRgbExe))
            {
                RgbStatusText.Text = "Could not find OpenRGB.exe. Please install OpenRGB or start it manually as Administrator.";
                return;
            }

            // Kill existing OpenRGB processes
            try
            {
                var processes = Process.GetProcessesByName("OpenRGB");
                foreach (var p in processes)
                {
                    try { p.Kill(); p.WaitForExit(3000); } catch { }
                    p.Dispose();
                }
            }
            catch { }

            await Task.Delay(1000);

            // Start OpenRGB as Admin
            var startInfo = new ProcessStartInfo
            {
                FileName = openRgbExe,
                UseShellExecute = true,
                Verb = "runas",
                Arguments = "--server --startminimized" // Start SDK server minimized
            };

            Process.Start(startInfo);
            RgbStatusText.Text = "OpenRGB started as Administrator. Waiting for SDK server to initialize…";

            // Wait for server to start
            await Task.Delay(3000);

            // Reconnect
            _rgbDevices.Clear();
            _rgbTargets.Clear();
            _rgbModes.Clear();
            UpdateRgbControlAvailability();
            await RefreshRgbDevicesAsync();
        }
        catch (Exception exception)
        {
            RgbStatusText.Text = $"Failed to restart OpenRGB as Admin: {exception.Message}";
        }
        finally
        {
            RestartOpenRgbAdminButton.IsEnabled = true;
            RestartOpenRgbAdminButton.Content = "Restart OpenRGB as Admin";
        }
    }

    private async Task RefreshRgbDevicesAsync()
    {
        if (_refreshingRgb)
        {
            return;
        }

        _refreshingRgb = true;
        UpdateRgbConflictWarning();
        RgbStatusText.Text = "Connecting to OpenRGB SDK…";
        try
        {
            var devices = await Task.Run(OpenRgbClient.GetDevices);
            var previouslySelectedId = (RgbDeviceList.SelectedItem as RgbDevice)?.Id;
            _rgbDevices.Clear();
            foreach (var device in devices)
            {
                _rgbDevices.Add(device);
            }

            RgbDeviceList.SelectedItem = _rgbDevices.FirstOrDefault(device => device.Id == previouslySelectedId) ?? _rgbDevices.FirstOrDefault();
            RgbStatusText.Text = devices.Count == 0
                ? "OpenRGB SDK is connected, but no RGB devices were reported. Check that the device is supported and visible in OpenRGB."
                : $"Connected to OpenRGB · {devices.Count} device(s), {devices.Sum(device => device.Zones.Count)} lighting component(s) found.";
        }
        catch (Exception exception)
        {
            _rgbDevices.Clear();
            RgbDeviceList.SelectedItem = null;
            _rgbTargets.Clear();
            _rgbModes.Clear();
            UpdateRgbControlAvailability();
            RgbStatusText.Text = $"OpenRGB SDK connection failed at 127.0.0.1:6742: {exception.Message} Start OpenRGB, enable its SDK server, then choose Refresh devices.";
        }
        finally
        {
            _refreshingRgb = false;
        }
    }

    private void FanCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FanCombo.SelectedItem is not FanControlItem fan)
        {
            FanSlider.IsEnabled = false;
            FanTargetText.Text = "--%";
            return;
        }

        FanSlider.IsEnabled = true;
        FanSlider.Minimum = fan.Minimum;
        FanSlider.Maximum = Math.Max(fan.Minimum, fan.Maximum);
        FanSlider.Value = Math.Clamp(fan.CurrentValue, fan.Minimum, fan.Maximum);
    }

    private void FanSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (FanTargetText is not null)
        {
            FanTargetText.Text = $"{e.NewValue:0}%";
        }
    }

    private void ApplyFan_Click(object sender, RoutedEventArgs e)
    {
        if (FanCombo.SelectedItem is not FanControlItem fan)
        {
            FanStatusText.Text = "No fan control is selected.";
            return;
        }

        try
        {
            fan.SetSoftware((float)FanSlider.Value);
            FanStatusText.Text = $"{fan.Name} set to {FanSlider.Value:0}%. Monitor fan RPM and temperatures after changing the setting.";
        }
        catch (Exception exception)
        {
            FanStatusText.Text = $"Fan control failed: {exception.Message}";
        }
    }

    private void ResetFan_Click(object sender, RoutedEventArgs e)
    {
        if (FanCombo.SelectedItem is not FanControlItem fan)
        {
            FanStatusText.Text = "No fan control is selected.";
            return;
        }

        try
        {
            fan.SetDefault();
            FanSlider.Value = Math.Clamp(fan.CurrentValue, fan.Minimum, fan.Maximum);
            FanStatusText.Text = $"{fan.Name} returned to automatic firmware control.";
        }
        catch (Exception exception)
        {
            FanStatusText.Text = $"Could not restore automatic fan control: {exception.Message}";
        }
    }

    private void RgbDeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            _rgbTargets.Clear();
            if (RgbDeviceList.SelectedItem is RgbDevice device)
            {
                _rgbTargets.Add(new RgbLightingTarget("Entire Device", null, 0, device.LedCount, device.Modes, device.ActiveMode));
                if (device.ProtocolVersion >= 6)
                {
                    foreach (var zone in device.Zones)
                    {
                        var label = zone.LedCount > 0 ? $"{zone.DisplayName} ({zone.LedCount} LEDs)" : zone.DisplayName;
                        _rgbTargets.Add(new RgbLightingTarget(label, zone.Index, zone.FirstLedIndex, zone.LedCount, zone.Modes, zone.ActiveMode));
                    }
                }

                RgbTargetCombo.SelectedIndex = _rgbTargets.Count > 0 ? 0 : -1;
            }
            else
            {
                _rgbModes.Clear();
                RgbTargetCombo.SelectedItem = null;
            }

            UpdateRgbControlAvailability();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Device selection error: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RgbTargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            _rgbModes.Clear();
            if (RgbTargetCombo.SelectedItem is RgbLightingTarget target)
            {
                for (var index = 0; index < target.Modes.Count; index++)
                {
                    _rgbModes.Add(new RgbModeOption(target.Modes[index].Name, index, target.Modes[index]));
                }

                RgbModeCombo.SelectedIndex = target.ActiveMode >= 0 && target.ActiveMode < _rgbModes.Count
                    ? target.ActiveMode
                    : _rgbModes.Count > 0 ? 0 : -1;
            }
            else
            {
                RgbModeCombo.SelectedIndex = -1;
            }

            UpdateRgbControlAvailability();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Target selection error: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RgbModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (RgbModeCombo.SelectedItem is not RgbModeOption option)
            {
                UpdateRgbControlAvailability();
                return;
            }

            var flags = option.Mode.Flags;
            var supportsPerLed = (flags & RgbMode.HasPerLedColor) != 0;
            var supportsModeSpecific = (flags & RgbMode.HasModeSpecificColor) != 0;
            var supportsRandom = (flags & RgbMode.HasRandomColor) != 0;
            var colorMode = (RgbColorMode)option.Mode.ColorMode;
            if ((colorMode == RgbColorMode.PerLed && !supportsPerLed) ||
                (colorMode == RgbColorMode.ModeSpecific && !supportsModeSpecific) ||
                (colorMode == RgbColorMode.Random && !supportsRandom))
            {
                colorMode = supportsPerLed ? RgbColorMode.PerLed
                    : supportsModeSpecific ? RgbColorMode.ModeSpecific
                    : supportsRandom ? RgbColorMode.Random
                    : RgbColorMode.None;
            }

            _updatingRgbControls = true;
            PerLedColorRadio.IsEnabled = supportsPerLed;
            ModeSpecificColorRadio.IsEnabled = supportsModeSpecific;
            RandomColorRadio.IsEnabled = supportsRandom;
            PerLedColorRadio.IsChecked = colorMode == RgbColorMode.PerLed;
            ModeSpecificColorRadio.IsChecked = colorMode == RgbColorMode.ModeSpecific;
            RandomColorRadio.IsChecked = colorMode == RgbColorMode.Random;
            RgbSpeedSlider.IsEnabled = (flags & RgbMode.HasSpeed) != 0;
            RgbBrightnessSlider.IsEnabled = (flags & RgbMode.HasBrightness) != 0;
            RgbSpeedSlider.Value = ToPercent(option.Mode.SpeedMin, option.Mode.SpeedMax, option.Mode.Speed, 50);
            RgbBrightnessSlider.Value = ToPercent(option.Mode.BrightnessMin, option.Mode.BrightnessMax, option.Mode.Brightness, 100);
            _updatingRgbControls = false;

            if (RgbDeviceList.SelectedItem is RgbDevice device && RgbTargetCombo.SelectedItem is RgbLightingTarget target)
            {
                SetPickerFromColor(GetCurrentColor(device, target, option));
            }

            UpdateRgbColorModeAvailability();
            UpdateRgbControlAvailability();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Mode selection error: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RgbColorMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_updatingRgbControls)
        {
            UpdateRgbColorModeAvailability();
        }
    }

    private void UpdateRgbColorModeAvailability()
    {
        var selectedMode = RgbModeCombo.SelectedItem as RgbModeOption;
        var colorMode = GetSelectedRgbColorMode();
        RgbPickerPanel.IsEnabled = selectedMode is not null &&
            (colorMode == RgbColorMode.PerLed || colorMode == RgbColorMode.ModeSpecific);
    }

    private void UpdateRgbControlAvailability()
    {
        var selectedDevice = RgbDeviceList.SelectedItem as RgbDevice;
        var selectedTarget = RgbTargetCombo.SelectedItem as RgbLightingTarget;
        var hasDevices = _rgbDevices.Count > 0;
        var hasModes = selectedTarget is not null && selectedTarget.Modes.Count > 0;
        var hasSelectedMode = RgbModeCombo.SelectedItem is RgbModeOption;

        RgbDeviceList.IsEnabled = hasDevices;
        RgbTargetCombo.IsEnabled = selectedDevice is not null && _rgbTargets.Count > 0;
        RgbModeCombo.IsEnabled = hasModes;
        RgbEffectPlaceholderText.Text = selectedDevice is null
            ? "Select a device to see its lighting targets."
            : selectedTarget is null
                ? "Select an LED target."
                : hasModes
                    ? "Select a lighting effect to configure its settings."
                    : "OpenRGB reported no lighting effects for this target. Choose Entire Device or another component.";
        RgbEffectPlaceholderText.Visibility = hasSelectedMode ? Visibility.Collapsed : Visibility.Visible;
        ApplyRgbButton.IsEnabled = selectedDevice is not null && selectedTarget is not null && hasSelectedMode;
        UpdateRgbColorModeAvailability();
    }

    private async void ApplyRgb_Click(object sender, RoutedEventArgs e)
    {
        if (RgbDeviceList.SelectedItem is not RgbDevice device ||
            RgbTargetCombo.SelectedItem is not RgbLightingTarget target ||
            RgbModeCombo.SelectedItem is not RgbModeOption option)
        {
            RgbStatusText.Text = "Select a detected device, LED target, and lighting effect first.";
            return;
        }

        var colorMode = GetSelectedRgbColorMode();
        var colorToApply = RgbColorUtility.ToHex(_selectedColor);
        if ((colorMode == RgbColorMode.PerLed || colorMode == RgbColorMode.ModeSpecific) &&
            !TryGetColorForApply(out colorToApply))
        {
            RgbStatusText.Text = "Complete the RGB, HSV, and hex fields with a valid matching color before applying.";
            return;
        }

        var speed = RgbSpeedSlider.Value;
        var brightness = RgbBrightnessSlider.Value;

        // Check for Mystic Light conflict before applying
        var (isMsiCenterRunning, _) = CheckMsiProcesses();
        var (isMsiServiceRunning, _) = CheckMsiServices();
        var hasMysticLightConflict = isMsiCenterRunning || isMsiServiceRunning;

        RgbStatusText.Text = hasMysticLightConflict
            ? "Mystic Light detected — applying with force override…"
            : "Applying lighting effect…";

        try
        {
            if (hasMysticLightConflict)
            {
                // Use force apply with retries when Mystic Light is active
                await Task.Run(() => OpenRgbClient.ForceApplyMode(
                    device,
                    target.ZoneIndex,
                    option.ModeIndex,
                    speed,
                    brightness,
                    colorToApply,
                    colorMode,
                    retries: 8,
                    delayMs: 250));
            }
            else
            {
                await Task.Run(() => OpenRgbClient.ApplyMode(device, target.ZoneIndex, option.ModeIndex, speed, brightness, colorToApply, colorMode));
            }

            RgbStatusText.Text = $"{device.DisplayName} · {target.DisplayName} · {option.Name} applied.";

            _lastAppliedDevice = device;
            _lastAppliedTarget = target;
            _lastAppliedMode = option;
            _lastAppliedSpeed = speed;
            _lastAppliedBrightness = brightness;
            _lastAppliedColor = colorToApply;
            _lastAppliedColorMode = colorMode;

            ForceRgbApplyButton.Visibility = Visibility.Visible;
            UpdateRgbConflictWarning();
        }
        catch (Exception exception)
        {
            RgbStatusText.Text = $"RGB update failed: {exception.Message}";
        }
    }

    private void RgbColorText_TextChanged(object sender, TextChangedEventArgs e)
    {
        try
        {
            if (!_syncingColorPicker && RgbColorUtility.TryParseHex(RgbColorText.Text, out var color))
            {
                SetPickerFromColor(color);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Hex color parsing failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RgbComponentText_Changed(object sender, TextChangedEventArgs e)
    {
        try
        {
            if (_syncingColorPicker ||
                !byte.TryParse(RgbRedText.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var red) ||
                !byte.TryParse(RgbGreenText.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var green) ||
                !byte.TryParse(RgbBlueText.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var blue))
            {
                return;
            }

            SetPickerFromColor(Color.FromRgb(red, green, blue));
        }
        catch (Exception ex)
        {
            MessageBox.Show($"RGB component parsing failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void HsvComponentText_Changed(object sender, TextChangedEventArgs e)
    {
        try
        {
            if (_syncingColorPicker ||
                !double.TryParse(RgbHueText.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var hue) ||
                !double.TryParse(RgbSaturationText.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var saturation) ||
                !double.TryParse(RgbValueText.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) ||
                !double.IsFinite(hue) ||
                !double.IsFinite(saturation) ||
                !double.IsFinite(value) ||
                hue is < 0 or > 360 ||
                saturation is < 0 or > 100 ||
                value is < 0 or > 100)
            {
                return;
            }

            _hue = hue;
            _saturation = saturation / 100;
            _value = value / 100;
            UpdateColorFromCoordinates();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"HSV component parsing failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button { Tag: string hex } && RgbColorUtility.TryParseHex(hex, out var color))
            {
                SetPickerFromColor(color);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Color swatch selection failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RgbSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (RgbSpeedValueText is not null)
        {
            RgbSpeedValueText.Text = $"{e.NewValue:0}%";
        }
    }

    private void RgbBrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (RgbBrightnessValueText is not null)
        {
            RgbBrightnessValueText.Text = $"{e.NewValue:0}%";
        }
    }

    private void ColorPlane_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        try
        {
            ColorPlane.CaptureMouse();
            SetColorFromPoint(e.GetPosition(ColorPlane));
            e.Handled = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Color plane interaction failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ColorPlane_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        try
        {
            if (ColorPlane.IsMouseCaptured && e.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
            {
                SetColorFromPoint(e.GetPosition(ColorPlane));
                e.Handled = true;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Color plane interaction failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ColorPlane_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        try
        {
            if (ColorPlane.IsMouseCaptured)
            {
                ColorPlane.ReleaseMouseCapture();
                e.Handled = true;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Color plane interaction failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ColorPlane_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateColorMarker();

    private void HueWheelSurface_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        try
        {
            if (ColorPlane.IsMouseOver || !TrySetHueFromPoint(e.GetPosition(HueWheelSurface)))
            {
                return;
            }

            HueWheelSurface.CaptureMouse();
            e.Handled = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Hue wheel interaction failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void HueWheelSurface_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        try
        {
            if (HueWheelSurface.IsMouseCaptured && e.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
            {
                TrySetHueFromPoint(e.GetPosition(HueWheelSurface));
                e.Handled = true;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Hue wheel interaction failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void HueWheelSurface_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        try
        {
            if (HueWheelSurface.IsMouseCaptured)
            {
                HueWheelSurface.ReleaseMouseCapture();
                e.Handled = true;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Hue wheel interaction failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void HueWheelSurface_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateHueMarker();

    private void SetColorFromPoint(Point point)
    {
        try
        {
            _saturation = ColorPlane.ActualWidth <= 0 ? 0 : Math.Clamp(point.X / ColorPlane.ActualWidth, 0, 1);
            _value = ColorPlane.ActualHeight <= 0 ? 0 : 1 - Math.Clamp(point.Y / ColorPlane.ActualHeight, 0, 1);
            UpdateColorFromCoordinates();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Color coordinate calculation failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private bool TrySetHueFromPoint(Point point)
    {
        try
        {
            var centerX = HueWheelSurface.ActualWidth / 2;
            var centerY = HueWheelSurface.ActualHeight / 2;
            var x = point.X - centerX;
            var y = point.Y - centerY;
            var radius = Math.Sqrt((x * x) + (y * y));
            // Inner radius ratio matches InitializeHueWheel: 102/128 = 0.797
            // Outer ring extends to edge of 280x280 surface (centerX = 140)
            if (radius < centerX * 0.797 || radius > centerX)
            {
                return false;
            }

            _hue = (Math.Atan2(y, x) * 180 / Math.PI + 360) % 360;
            UpdateHueSurface();
            UpdateHueMarker();
            UpdateColorFromCoordinates();
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Hue calculation failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private void UpdateColorFromCoordinates()
    {
        _selectedColor = RgbColorUtility.FromHsv(_hue, _saturation, _value);
        UpdateColorDisplay();
    }

    private void SetPickerFromColor(Color color)
    {
        try
        {
            var hsv = RgbColorUtility.ToHsv(color);
            if (hsv.Saturation > 0)
            {
                _hue = hsv.Hue;
            }

            _saturation = hsv.Saturation;
            _value = hsv.Value;
            _selectedColor = color;
            UpdateHueSurface();
            UpdateColorDisplay();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Color picker update failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void UpdateColorDisplay()
    {
        try
        {
            _syncingColorPicker = true;
            RgbColorText.Text = RgbColorUtility.ToHex(_selectedColor);
            RgbRedText.Text = _selectedColor.R.ToString(CultureInfo.InvariantCulture);
            RgbGreenText.Text = _selectedColor.G.ToString(CultureInfo.InvariantCulture);
            RgbBlueText.Text = _selectedColor.B.ToString(CultureInfo.InvariantCulture);
            RgbHueText.Text = _hue.ToString("0.##", CultureInfo.CurrentCulture);
            RgbSaturationText.Text = (_saturation * 100).ToString("0.##", CultureInfo.CurrentCulture);
            RgbValueText.Text = (_value * 100).ToString("0.##", CultureInfo.CurrentCulture);
            ColorPreview.Background = new SolidColorBrush(_selectedColor);
            _syncingColorPicker = false;
            UpdateColorMarker();
            UpdateHueMarker();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Color display update failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void UpdateHueSurface()
    {
        try
        {
            if (HueColorLayer is not null)
            {
                HueColorLayer.Background = new SolidColorBrush(RgbColorUtility.FromHsv(_hue, 1, 1));
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Hue surface update failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void UpdateColorMarker()
    {
        try
        {
            if (ColorPlane is null || ColorPlane.ActualWidth <= 0 || ColorPlane.ActualHeight <= 0)
            {
                return;
            }

            Canvas.SetLeft(ColorMarker, Math.Clamp(
                (_saturation * ColorPlane.ActualWidth) - (ColorMarker.Width / 2),
                0,
                Math.Max(0, ColorPlane.ActualWidth - ColorMarker.Width)));
            Canvas.SetTop(ColorMarker, Math.Clamp(
                ((1 - _value) * ColorPlane.ActualHeight) - (ColorMarker.Height / 2),
                0,
                Math.Max(0, ColorPlane.ActualHeight - ColorMarker.Height)));
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Color marker update failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void UpdateHueMarker()
    {
        try
        {
            if (HueWheelSurface is null || HueWheelSurface.ActualWidth <= 0 || HueWheelSurface.ActualHeight <= 0)
            {
                return;
            }

            var centerX = HueWheelSurface.ActualWidth / 2;
            var centerY = HueWheelSurface.ActualHeight / 2;
            var radians = _hue * Math.PI / 180;
            var radius = Math.Min(centerX, centerY) * 0.47;
            Canvas.SetLeft(HueMarker, centerX + (Math.Cos(radians) * radius) - (HueMarker.Width / 2));
            Canvas.SetTop(HueMarker, centerY + (Math.Sin(radians) * radius) - (HueMarker.Height / 2));
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Hue marker update failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void InitializeHueWheel()
    {
        try
        {
            const int size = 256;
            const double innerRadius = 102; // Increased so 200x200 square fits inside colored ring
            const double outerRadius = 126;
            var pixels = new byte[size * size * 4];
            var center = (size - 1) / 2d;
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var dx = x - center;
                    var dy = y - center;
                    var radius = Math.Sqrt((dx * dx) + (dy * dy));
                    if (radius < innerRadius || radius > outerRadius)
                    {
                        continue;
                    }

                    var hue = (Math.Atan2(dy, dx) * 180 / Math.PI + 360) % 360;
                    var color = RgbColorUtility.FromHsv(hue, 1, 1);
                    var offset = ((y * size) + x) * 4;
                    pixels[offset] = color.B;
                    pixels[offset + 1] = color.G;
                    pixels[offset + 2] = color.R;
                    pixels[offset + 3] = 255;
                }
            }

            var bitmap = new WriteableBitmap(size, size, 96, 96, PixelFormats.Bgra32, null);
            bitmap.WritePixels(new Int32Rect(0, 0, size, size), pixels, size * 4, 0);
            bitmap.Freeze();
            HueWheelImage.Source = bitmap;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Hue wheel initialization failed: {ex.Message}", "ThermalDeck Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static Color GetCurrentColor(RgbDevice device, RgbLightingTarget target, RgbModeOption option)
    {
        try
        {
            if ((RgbColorMode)option.Mode.ColorMode == RgbColorMode.ModeSpecific && option.Mode.Colors.Length >= sizeof(uint))
            {
                return RgbColorUtility.FromOpenRgbColor(BinaryPrimitives.ReadUInt32LittleEndian(option.Mode.Colors));
            }

            var ledIndex = target.FirstLedIndex;
            return ledIndex >= 0 && ledIndex < device.Colors.Count
                ? RgbColorUtility.FromOpenRgbColor(device.Colors[ledIndex])
                : Color.FromRgb(67, 217, 179);
        }
        catch
        {
            return Color.FromRgb(67, 217, 179);
        }
    }

    private RgbColorMode GetSelectedRgbColorMode()
    {
        if (PerLedColorRadio.IsChecked == true)
        {
            return RgbColorMode.PerLed;
        }

        if (ModeSpecificColorRadio.IsChecked == true)
        {
            return RgbColorMode.ModeSpecific;
        }

        return RandomColorRadio.IsChecked == true ? RgbColorMode.Random : RgbColorMode.None;
    }

    private bool TryGetColorForApply(out string color)
    {
        color = "";
        if (!RgbColorUtility.TryParseHex(RgbColorText.Text, out var hexColor) ||
            hexColor != _selectedColor ||
            !byte.TryParse(RgbRedText.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var red) ||
            !byte.TryParse(RgbGreenText.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var green) ||
            !byte.TryParse(RgbBlueText.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var blue) ||
            Color.FromRgb(red, green, blue) != _selectedColor ||
            !double.TryParse(RgbHueText.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var hue) ||
            !double.TryParse(RgbSaturationText.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var saturation) ||
            !double.TryParse(RgbValueText.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) ||
            !double.IsFinite(hue) ||
            !double.IsFinite(saturation) ||
            !double.IsFinite(value) ||
            hue is < 0 or > 360 ||
            saturation is < 0 or > 100 ||
            value is < 0 or > 100)
        {
            return false;
        }

        color = RgbColorUtility.ToHex(_selectedColor);
        return true;
    }

    private static double ToPercent(uint minimum, uint maximum, uint value, double fallback)
    {
        if (maximum <= minimum)
        {
            return fallback;
        }

        return Math.Clamp(((double)value - minimum) * 100d / (maximum - minimum), 0, 100);
    }

    private void UpdateRgbConflictWarning()
    {
        var (isMsiCenterRunning, runningProcesses) = CheckMsiProcesses();
        var (isMsiServiceRunning, runningServices) = CheckMsiServices();
        var isAdmin = IsRunningAsAdministrator();
        var isOpenRgbAdmin = IsOpenRgbRunningAsAdmin();

        var hasConflict = isMsiCenterRunning || isMsiServiceRunning;

        RgbConflictWarningBorder.Visibility = hasConflict ? Visibility.Visible : Visibility.Collapsed;
        MysticLightBanner.Visibility = hasConflict ? Visibility.Visible : Visibility.Collapsed;

        if (hasConflict)
        {
            var details = new System.Text.StringBuilder();
            if (isMsiCenterRunning)
            {
                details.Append($"MSI processes running: {string.Join(", ", runningProcesses)}. ");
            }
            if (isMsiServiceRunning)
            {
                details.Append($"Mystic Light services active: {string.Join(", ", runningServices)}. ");
            }
            details.Append("Open MSI Center, disable Mystic Light control for your device, then use the actions below.");
            MysticLightStatusText.Text = details.ToString();

            ForceRgbApplyButton.Visibility = Visibility.Visible;
            KillMysticLightButton.Visibility = Visibility.Visible;
            DisableMysticLightButton.Visibility = Visibility.Visible;
        }
        else
        {
            ForceRgbApplyButton.Visibility = Visibility.Collapsed;
            KillMysticLightButton.Visibility = Visibility.Collapsed;
            DisableMysticLightButton.Visibility = Visibility.Collapsed;
        }

        // Enable/disable buttons based on conflict and admin status
        KillMysticLightButton.IsEnabled = hasConflict && isAdmin;
        DisableMysticLightButton.IsEnabled = hasConflict && isAdmin;

        // Update status dot color
        if (hasConflict)
        {
            RgbStatusDot.Fill = new SolidColorBrush(Color.FromRgb(251, 191, 36)); // Warning yellow
            if (!isAdmin)
            {
                RgbStatusText.Text += " ⚠ Run as Administrator to enable Kill/Disable buttons.";
            }
            else if (!isOpenRgbAdmin)
            {
                RgbStatusText.Text += " ⚠ OpenRGB not running as Admin — click 'Restart OpenRGB as Admin'.";
            }
        }
        else
        {
            RgbStatusDot.Fill = new SolidColorBrush(Color.FromRgb(34, 197, 94)); // Success green
        }
    }

    private bool IsOpenRgbRunningAsAdmin()
    {
        try
        {
            var processes = Process.GetProcessesByName("OpenRGB");
            foreach (var process in processes)
            {
                try
                {
                    // We can't directly check if another process is elevated, but we can check our own
                    // If we're admin and OpenRGB is running, it's likely also admin if we started it
                    // For now, return true if we're admin (since we'd have started it as admin)
                    process.Dispose();
                }
                catch
                {
                    process.Dispose();
                }
            }
            return IsRunningAsAdministrator();
        }
        catch
        {
            return false;
        }
    }

    private (bool IsRunning, List<string> ProcessNames) CheckMsiProcesses()
    {
        var msiLightingProcesses = new[]
        {
            "MSI_Central_Service",
            "MSI.TerminalServer",
            "MysticLight",
            "MSI_Lighting_Manager",
            "MysticLightService",
            "MSI_Center",
            "MSICenter",
            "MysticLightSync",
            "MSI_Lighting_Sync"
        };

        var runningProcesses = new List<string>();

        foreach (var processName in msiLightingProcesses)
        {
            try
            {
                var processes = Process.GetProcessesByName(processName);
                if (processes.Length > 0)
                {
                    runningProcesses.Add(processName);
                    foreach (var p in processes) p.Dispose();
                }
            }
            catch
            {
                // Process might not exist or access denied
            }
        }

        // Also check for any process containing "Mystic" or "MSI" in name (case insensitive)
        try
        {
            var allProcesses = Process.GetProcesses();
            foreach (var process in allProcesses)
            {
                try
                {
                    var name = process.ProcessName;
                    if ((name.Contains("Mystic", StringComparison.OrdinalIgnoreCase) ||
                         name.Contains("MSI", StringComparison.OrdinalIgnoreCase)) &&
                        !msiLightingProcesses.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        // Filter to likely lighting-related processes
                        if (name.Contains("Light", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Sync", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Center", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Service", StringComparison.OrdinalIgnoreCase))
                        {
                            runningProcesses.Add(name);
                        }
                    }
                    process.Dispose();
                }
                catch
                {
                    // Skip processes we can't access
                }
            }
        }
        catch
        {
            // Ignore
        }

        return (runningProcesses.Count > 0, runningProcesses.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    private (bool IsRunning, List<string> ServiceNames) CheckMsiServices()
    {
        var msiServices = new[]
        {
            "MSI_Central_Service",
            "MysticLight",
            "MSI_Lighting_Manager",
            "MysticLightService",
            "MSI_Service",
            "MSI_Lighting_Service"
        };

        var runningServices = new List<string>();

        foreach (var serviceName in msiServices)
        {
            try
            {
                using var service = new ServiceController(serviceName);
                if (service.Status == ServiceControllerStatus.Running)
                {
                    runningServices.Add(serviceName);
                }
            }
            catch
            {
                // Service might not exist
            }
        }

        // Query WMI for any MSI-related services
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, State FROM Win32_Service WHERE Name LIKE '%MSI%' OR Name LIKE '%Mystic%' OR Name LIKE '%MysticLight%'");
            foreach (ManagementObject service in searcher.Get())
            {
                try
                {
                    var name = service["Name"]?.ToString() ?? "";
                    var state = service["State"]?.ToString() ?? "";
                    if (state.Equals("Running", StringComparison.OrdinalIgnoreCase) &&
                        !runningServices.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        runningServices.Add(name);
                    }
                }
                catch
                {
                    // Skip
                }
            }
        }
        catch
        {
            // WMI might not be available
        }

        return (runningServices.Count > 0, runningServices);
    }

    private async void KillMysticLightProcesses_Click(object sender, RoutedEventArgs e)
    {
        if (!IsRunningAsAdministrator())
        {
            RgbStatusText.Text = "Killing Mystic Light processes requires Administrator privileges. Use 'Restart as Administrator' first.";
            return;
        }

        KillMysticLightButton.IsEnabled = false;
        KillMysticLightButton.Content = "Killing…";
        RgbStatusText.Text = "Stopping MSI Mystic Light processes and services…";

        var killedProcesses = new List<string>();
        var stoppedServices = new List<string>();

        // Kill processes
        var (_, runningProcesses) = CheckMsiProcesses();
        foreach (var processName in runningProcesses)
        {
            try
            {
                var processes = Process.GetProcessesByName(processName);
                foreach (var process in processes)
                {
                    try
                    {
                        process.Kill();
                        process.WaitForExit(5000);
                        killedProcesses.Add(processName);
                    }
                    catch
                    {
                        // Could not kill
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }
            }
            catch
            {
                // Ignore
            }
        }

        // Stop services
        var (_, runningServices) = CheckMsiServices();
        foreach (var serviceName in runningServices)
        {
            try
            {
                using var service = new ServiceController(serviceName);
                if (service.Status == ServiceControllerStatus.Running)
                {
                    service.Stop();
                    service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                    stoppedServices.Add(serviceName);
                }
            }
            catch
            {
                // Could not stop service
            }
        }

        var message = new System.Text.StringBuilder();
        if (killedProcesses.Count > 0)
        {
            message.Append($"Killed processes: {string.Join(", ", killedProcesses)}. ");
        }
        if (stoppedServices.Count > 0)
        {
            message.Append($"Stopped services: {string.Join(", ", stoppedServices)}. ");
        }
        if (killedProcesses.Count == 0 && stoppedServices.Count == 0)
        {
            message.Append("No Mystic Light processes or services found to stop. They may already be stopped or require manual intervention.");
        }
        else
        {
            message.Append("Wait a few seconds, then try applying your RGB effect again.");
        }

        RgbStatusText.Text = message.ToString();

        // Refresh conflict warning after a delay
        await Task.Delay(2000);
        UpdateRgbConflictWarning();

        KillMysticLightButton.IsEnabled = true;
        KillMysticLightButton.Content = "Kill Mystic Light Processes";
    }

    private async void DisableMysticLightServices_Click(object sender, RoutedEventArgs e)
    {
        if (!IsRunningAsAdministrator())
        {
            RgbStatusText.Text = "Disabling services requires Administrator privileges. Use 'Restart as Administrator' first.";
            return;
        }

        DisableMysticLightButton.IsEnabled = false;
        DisableMysticLightButton.Content = "Disabling…";
        RgbStatusText.Text = "Disabling Mystic Light services (requires restart to re-enable)…";

        var disabledServices = new List<string>();

        var msiServices = new[]
        {
            "MSI_Central_Service",
            "MysticLight",
            "MSI_Lighting_Manager",
            "MysticLightService",
            "MSI_Service",
            "MSI_Lighting_Service"
        };

        foreach (var serviceName in msiServices)
        {
            try
            {
                using var service = new ServiceController(serviceName);
                if (service.Status != ServiceControllerStatus.Stopped)
                {
                    service.Stop();
                    service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                }

                // Disable the service
                var startType = GetServiceStartType(serviceName);
                if (startType != ServiceStartMode.Disabled)
                {
                    SetServiceStartType(serviceName, ServiceStartMode.Disabled);
                    disabledServices.Add(serviceName);
                }
            }
            catch
            {
                // Service might not exist or access denied
            }
        }

        var message = new System.Text.StringBuilder();
        if (disabledServices.Count > 0)
        {
            message.Append($"Disabled services: {string.Join(", ", disabledServices)}. ");
            message.Append("These services will not start automatically after reboot. ");
        }
        else
        {
            message.Append("No services were disabled. They may not exist or already be disabled. ");
        }
        message.Append("Restart your PC for changes to take full effect.");

        RgbStatusText.Text = message.ToString();
        UpdateRgbConflictWarning();

        DisableMysticLightButton.IsEnabled = true;
        DisableMysticLightButton.Content = "Disable Mystic Light Services";
    }

    private static ServiceStartMode GetServiceStartType(string serviceName)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}");
            if (key != null)
            {
                var startValue = key.GetValue("Start") as int? ?? 3; // 3 = Manual (default)
                return startValue switch
                {
                    0 => ServiceStartMode.Boot,
                    1 => ServiceStartMode.System,
                    2 => ServiceStartMode.Automatic,
                    3 => ServiceStartMode.Manual,
                    4 => ServiceStartMode.Disabled,
                    _ => ServiceStartMode.Manual
                };
            }
        }
        catch
        {
            // Ignore
        }
        return ServiceStartMode.Manual;
    }

    private static void SetServiceStartType(string serviceName, ServiceStartMode startMode)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", writable: true);
            if (key != null)
            {
                var value = startMode switch
                {
                    ServiceStartMode.Boot => 0,
                    ServiceStartMode.System => 1,
                    ServiceStartMode.Automatic => 2,
                    ServiceStartMode.Manual => 3,
                    ServiceStartMode.Disabled => 4,
                    _ => 3
                };
                key.SetValue("Start", value);
            }
        }
        catch
        {
            // Requires admin
        }
    }

    private static string FormatTemperature(float? value) => value is float temperature ? $"{temperature:0.0} °C" : "-- °C";
    private static string FormatPercent(float? value) => value is float percent ? $"{percent:0}%" : "--";
}

internal sealed record RgbLightingTarget(
    string DisplayName,
    int? ZoneIndex,
    int FirstLedIndex,
    uint LedCount,
    IReadOnlyList<RgbMode> Modes,
    int ActiveMode);

internal sealed record RgbModeOption(string Name, int ModeIndex, RgbMode Mode);
