using LibreHardwareMonitor.Hardware;

namespace ThermalDeck.Hardware;

internal sealed class HardwareMonitor : IDisposable
{
    private readonly Computer _computer = new()
    {
        IsCpuEnabled = true,
        IsGpuEnabled = true,
        IsMemoryEnabled = true,
        IsMotherboardEnabled = true,
        IsControllerEnabled = true
    };

    private readonly Dictionary<string, FanControlItem> _controls = new(StringComparer.OrdinalIgnoreCase);
    private bool _isOpen;

    public HardwareSnapshot ReadSnapshot()
    {
        if (!_isOpen)
        {
            _computer.Open();
            _isOpen = true;
        }

        foreach (var hardware in _computer.Hardware)
        {
            UpdateHardware(hardware);
        }

        float? cpuTemperature = null;
        float? cpuLoad = null;
        float? gpuTemperature = null;
        float? gpuLoad = null;
        float? memoryUsed = null;
        float? memoryLoad = null;

        foreach (var sensor in GetAllSensors())
        {
            if (sensor.Value is not float value)
            {
                continue;
            }

            var hardwareType = sensor.Hardware.HardwareType;
            if (hardwareType == HardwareType.Cpu)
            {
                if (sensor.SensorType == SensorType.Temperature)
                {
                    cpuTemperature = Max(cpuTemperature, value);
                }
                else if (sensor.SensorType == SensorType.Load && sensor.Name.Contains("CPU Total", StringComparison.OrdinalIgnoreCase))
                {
                    cpuLoad = value;
                }
            }
            else if (hardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
            {
                if (sensor.SensorType == SensorType.Temperature)
                {
                    gpuTemperature = Max(gpuTemperature, value);
                }
                else if (sensor.SensorType == SensorType.Load && sensor.Name.Contains("GPU Core", StringComparison.OrdinalIgnoreCase))
                {
                    gpuLoad = value;
                }
            }
            else if (hardwareType == HardwareType.Memory)
            {
                if (sensor.SensorType == SensorType.Load)
                {
                    memoryLoad = Max(memoryLoad, value);
                }
                else if (sensor.SensorType == SensorType.Data && sensor.Name.Contains("Used", StringComparison.OrdinalIgnoreCase))
                {
                    memoryUsed = Max(memoryUsed, value);
                }
            }
        }

        return new HardwareSnapshot(cpuTemperature, cpuLoad, gpuTemperature, gpuLoad, memoryUsed, memoryLoad, _controls.Values.OrderBy(control => control.DisplayName).ToArray());
    }

    private IEnumerable<ISensor> GetAllSensors()
    {
        foreach (var hardware in _computer.Hardware)
        {
            foreach (var sensor in EnumerateSensors(hardware))
            {
                if (sensor.SensorType == SensorType.Control && sensor.Control is not null)
                {
                    var key = sensor.Identifier.ToString();
                    if (!_controls.TryGetValue(key, out var item))
                    {
                        item = new FanControlItem(key, sensor.Name, sensor.Control, sensor);
                        _controls.Add(key, item);
                    }

                    item.Refresh();
                }

                yield return sensor;
            }
        }
    }

    private static IEnumerable<ISensor> EnumerateSensors(IHardware hardware)
    {
        foreach (var sensor in hardware.Sensors)
        {
            yield return sensor;
        }

        foreach (var child in hardware.SubHardware)
        {
            foreach (var sensor in EnumerateSensors(child))
            {
                yield return sensor;
            }
        }
    }

    private static void UpdateHardware(IHardware hardware)
    {
        hardware.Update();
        foreach (var child in hardware.SubHardware)
        {
            UpdateHardware(child);
        }
    }

    private static float? Max(float? current, float value) => current is null || value > current.Value ? value : current;

    public void Dispose()
    {
        if (_isOpen)
        {
            _computer.Close();
        }
    }
}

internal sealed class FanControlItem
{
    private readonly IControl _control;
    private readonly ISensor _sensor;

    public FanControlItem(string key, string name, IControl control, ISensor sensor)
    {
        Key = key;
        Name = name;
        _control = control;
        _sensor = sensor;
        DisplayName = $"{name} ({sensor.Hardware.Name})";
        Minimum = Math.Clamp(control.MinSoftwareValue, 0, 100);
        Maximum = Math.Clamp(control.MaxSoftwareValue, Minimum, 100);
        CurrentValue = control.ControlMode == ControlMode.Software ? control.SoftwareValue : sensor.Value ?? Minimum;
    }

    public string Key { get; }
    public string Name { get; }
    public string DisplayName { get; }
    public float Minimum { get; }
    public float Maximum { get; }
    public float CurrentValue { get; private set; }

    public void Refresh()
    {
        CurrentValue = _control.ControlMode == ControlMode.Software ? _control.SoftwareValue : _sensor.Value ?? CurrentValue;
    }

    public void SetSoftware(float value)
    {
        _control.SetSoftware(Math.Clamp(value, Minimum, Maximum));
        Refresh();
    }

    public void SetDefault()
    {
        _control.SetDefault();
        Refresh();
    }
}

internal sealed record HardwareSnapshot(
    float? CpuTemperature,
    float? CpuLoad,
    float? GpuTemperature,
    float? GpuLoad,
    float? MemoryUsed,
    float? MemoryLoad,
    IReadOnlyList<FanControlItem> FanControls);
