# ThermalDeck

ThermalDeck is a Windows desktop dashboard for hardware temperatures, utilization, supported fan controls, and RGB modes.

## Features

- **System Monitoring:** Real-time CPU, GPU, and memory temperatures and usage
- **Fan Control:** Motherboard fan control via LibreHardwareMonitor (requires Administrator for most boards)
- **RGB Lighting:** Unified RGB control via OpenRGB SDK with hue wheel, color picker, and per-zone effects
- **Launch at Startup:** Optional Windows startup integration
- **Mystic Light Conflict Handling:** Detects MSI Center/Mystic Light conflicts and provides force re-apply to override
- **Administrator Restart:** One-click restart as Administrator for fan control access

## Hardware integrations

- **Monitoring and fans:** LibreHardwareMonitor. Temperature, utilization, and motherboard fan-control availability depend on the detected chipset, sensors, drivers, and Windows permissions. Run as Administrator if motherboard readings or controls are missing. Fan controls are only offered when the hardware library reports a writable control; use **Automatic** to return it to firmware control.
- **RGB:** OpenRGB's local SDK server at `127.0.0.1:6742`. Install and keep OpenRGB running, enable its SDK server, then use **Refresh devices**. The RGB workspace lists detected devices and their lighting zones, with separate whole-device and zone targets. Its hue wheel/SV square, color swatches, RGB/HSV numeric fields, and hex input stay synchronized. ThermalDeck uses OpenRGB's packed RGBColor format and zone-specific LED updates. MSI and ASRock lighting are available only for devices recognized by OpenRGB; an ASRock GPU must expose the lighting controller through OpenRGB. No app can guarantee support for every motherboard, GPU, fan hub, or ARGB header.

### MSI Center / Mystic Light conflicts

Only one lighting application can reliably own a motherboard's RGB controller at a time. MSI Center's Mystic Light component (installed under `C:\MSI\MSI Center\Mystic Light`) can reapply its own lighting after OpenRGB sends a change. ThermalDeck warns when MSI Center background components or services are detected. In MSI Center, disable Mystic Light control/synchronization for the affected device, or fully exit MSI Center, then apply the effect again in ThermalDeck. If the effect gets reverted, use the **Force Re-apply** button which retries multiple times to override Mystic Light. Do not delete Mystic Light files or disable MSI services manually; doing so can affect other MSI Center features.

### Launch at Startup

Enable "Launch at startup" in the header to have ThermalDeck start minimized with Windows. The app will run in the background and can be opened from the taskbar.

## Build and publish

```powershell
dotnet restore
dotnet publish .\ThermalDeck.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o .\publish
```

The standalone executable is `publish\ThermalDeck.exe`.

## Requirements

- Windows 10/11
- .NET 8 Runtime (or use self-contained publish)
- OpenRGB running with SDK server enabled (for RGB features)
- Administrator rights (for motherboard fan control on most systems)