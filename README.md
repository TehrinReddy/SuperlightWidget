# Logitech G Pro X Superlight Widget

A lightweight, always-on-top Windows desktop widget for monitoring and adjusting a Logitech G Pro X Superlight mouse.

The application combines Logitech HID++ 2.0 device communication with Windows Raw Input telemetry to provide a real-time view of battery, wireless link quality, polling rate, DPI, motion speed, clicks, and scroll activity.

![Superlight Widget](https://img.shields.io/badge/Platform-Windows-0078D4)
![.NET](https://img.shields.io/badge/.NET-net11.0--windows-512BD4)
![UI](https://img.shields.io/badge/UI-WPF-512BD4)

> [!IMPORTANT]
> This project communicates directly with the mouse HID interface. Device behavior may vary depending on firmware, driver state, receiver type, operating system, and whether the mouse is on battery or wired.

## Features

### Device status

- Battery percentage from the HID++ `0x1004` UnifiedBattery feature
- Charging, almost-full, full, slow-charge, and on-battery states
- Estimated runtime based on the Superlight's approximate 70-hour battery specification
- LIGHTSPEED / sleep / no-receiver status
- Wireless link reliability estimate
- HID++ round-trip time, minimum, average, maximum, and jitter
- USB location and HID device path
- HID++ packet sent, received, and dropped counters
- HID++ bandwidth estimate
- Live raw response data for battery, DPI, and polling rate features

### Mouse telemetry

- Live report rate in Hz
- Peak report rate
- Live reports-per-second throughput estimate
- Movement speed in inches per second
- Movement counts per second
- Cumulative distance in meters
- Total Raw Input reports
- Total mouse clicks
- Total scroll events
- 40-point live report-rate sparkline

### Device controls

- DPI slider from 100 to 25,600 DPI in 50-DPI steps
- Quick DPI presets for 400, 800, 1,600, and 3,200 DPI
- Polling-rate controls for 125, 250, 500, and 1,000 Hz

### Windows controls

- Pointer speed control from Windows pointer settings
- Enable or disable Enhance Pointer Precision
- Widget opacity control
- Always-on-top toggle
- Compact/full-height view
- System-tray minimize and restore
- Borderless, draggable interface

## Supported devices

The HID discovery implementation looks for the following Logitech USB identifiers:

| Device mode | Vendor ID | Product ID |
|---|---:|---:|
| LIGHTSPEED receiver | `046D` | `C547` |
| Wired USB | `046D` | `C094` |
| Usage page | `FF00` | Usage `0002` |

The `C094` product is treated as a wired connection using device index `0xFF`. The `C547` device is treated as a wireless connection using device index `0x01`.

The application is designed specifically around the G Pro X Superlight. Other HID++ devices may expose different feature indexes or unsupported payload layouts, even if they share the same vendor ID.

## Requirements

- Windows 10 or Windows 11
- .NET 11 SDK
- A G Pro X Superlight-compatible HID device
- For wireless monitoring, a connected LIGHTSPEED receiver
- For configuration changes, permission for the process to open the HID interface with read/write access

The project targets:

```xml
<TargetFramework>net11.0-windows</TargetFramework>
<UseWPF>true</UseWPF>
<UseWindowsForms>true</UseWindowsForms>
```

No third-party NuGet package is required.

## Building

From the repository root:

```powershell
dotnet restore
dotnet build SuperlightWidget.csproj -c Debug
```

For a release build:

```powershell
dotnet build SuperlightWidget.csproj -c Release
```

To publish a framework-dependent Windows executable:

```powershell
dotnet publish SuperlightWidget.csproj -c Release -r win-x64 --self-contained false -o publish
```

Run directly from the build output:

```powershell
dotnet run --project SuperlightWidget.csproj
```

Or start the Debug executable:

```powershell
.\bin\Debug\net11.0-windows\SuperlightWidget.exe
```

The project can also be opened and run directly in Visual Studio with WPF and desktop development support installed.

## Running

1. Connect the G Pro X Superlight through LIGHTSPEED or USB.
2. Start `SuperlightWidget.exe`.
3. Confirm that the status badge shows `LIGHTSPEED`, `SLEEP / IDLE`, or `NO RECEIVER`.
4. Use the tabs to switch among:
   - **Telemetry**
   - **DPI & Controls**
   - **Raw HID++**

To restore a minimized widget, double-click the tray icon or use **Show Widget** from the tray context menu. **Exit** closes the application and disposes its HID handle and Raw Input hook.

## Interface guide

### Header

The header shows connection state and the USB location. It also contains:

- **Pin:** Toggles always on top
- **Compact:** Hides the tabbed body
- **Minimize:** Sends the window to the system tray
- **Close:** Exits the application

Drag the header to move the borderless window.

### Telemetry tab

Displays live sensor motion, report activity, cumulative distance, link timing, HID++ packet counters, and bandwidth.

The sparkline uses approximately 40 samples. Each sample is recorded from the Raw Input window, while the Live Hz value is calculated every 250 milliseconds.

Mouse button totals count button-down events, and both vertical and horizontal wheel events are counted as scroll events. The transport estimate assumes a 14-byte raw mouse report.

### DPI & Controls tab

Use a preset or move the DPI slider and select **Apply DPI** to write a DPI value to the mouse. DPI values are rounded down to the nearest 50 DPI and clamped to the supported range of 100–25,600.

The polling-rate buttons write 125, 250, 500, or 1,000 Hz through the HID++ ReportRate feature.

The pointer controls update Windows system parameters:

- Pointer Speed maps to Windows mouse speed setting `1–20`
- Enhance Pointer Precision maps to the Windows mouse acceleration flag

These settings affect Windows globally, not only this application.

### Raw HID++ tab

Shows the first 12 bytes of live HID++ responses and the active HID interface path. The values are hexadecimal representations from:

- `0x1004` — UnifiedBattery
- `0x2201` — AdjustableDPI
- `0x8060` — ReportRate

The lower card controls the widget's surface opacity.

## How it works

### HID++ communication

`LogitechHidppService` enumerates Windows HID interfaces using SetupAPI and filters devices by:

- Vendor ID `046D`
- Product ID `C547` or `C094`
- HID Usage Page `FF00`
- HID Usage `0002`

Once a device is opened with `CreateFileW`, it:

1. Resolves feature indexes for `0x1004`, `0x2201`, and `0x8060`
2. Writes 20-byte HID++ reports
3. Reads and matches asynchronous responses
4. Measures transfer timing and maintains packet counters
5. Reopens and reconnects if the handle becomes invalid

The HID++ polling cycle is started once when the window loads and is repeated approximately every 1.5 seconds.

### Raw Input telemetry

`MouseInputTelemetryService` registers the application as a Raw Input consumer using `RIDEV_INPUTSINK`. It receives `WM_INPUT` messages even while the widget or another application is active, as allowed by the Windows Raw Input registration.

From `RAWMOUSE` data, the service calculates:

- Reports and clicks
- Scroll events
- Raw X/Y movement
- Euclidean movement counts
- Live and peak Hz
- Inches per second using the current HID-reported DPI
- Total travel in meters

The estimated throughput is the Live Hz value multiplied by an assumed 14-byte mouse report. This is an application estimate, not a direct USB bus measurement.

## Project structure

```text
SuperlightWidget/
|-- App.xaml                   # WPF application entry configuration
|-- App.xaml.cs
|-- AssemblyInfo.cs
|-- MainWindow.xaml            # Widget layout and controls
|-- MainWindow.xaml.cs         # Window behavior and UI state
|-- Services/
|   |-- LogitechHidppService.cs
|   `-- MouseInputTelemetryService.cs
|-- SuperlightWidget.csproj
|-- bin/
`-- obj/
```

## Technical notes

- HID and mouse telemetry updates run with a 100 ms WPF dispatcher timer.
- HID status polling is protected by an in-flight flag and serialized behind a lock.
- HID++ reads use an overlapped I/O event and a 250 ms read timeout.
- Telemetry and HID bandwidth intervals use `Stopwatch` for stable elapsed-time measurements.
- Raw Input registration is removed and the WPF hook is detached during application shutdown.
- DPI and polling-rate writes are guarded to prevent overlapping control operations.
- Feature requests retry unmatched or mismatched reports up to six times.
- The battery estimate is heuristic: `battery percent x 0.70 hours`.
- Link reliability is calculated from HID++ packets received divided by packets sent.
- The link reliability calculation is also affected by HID polling, timeouts, and disconnected states.
- The wireless and wired state models use cached values when the mouse is asleep or unreachable.

## Troubleshooting

### Status remains `NO RECEIVER`

- Reconnect the LIGHTSPEED receiver.
- Try another USB port.
- Confirm the correct HID interface is not exclusively owned by another application.
- Check that Windows recognizes the mouse and receiver in Device Manager.
- Close Logitech G HUB or any tool that may hold a conflicting HID interface.

### Battery or DPI stays unknown

- Wake the mouse and move it.
- Ensure the receiver is connected.
- Check whether firmware or vendor software has disabled direct HID++ access.
- For wired use, connect the included USB cable or a compatible cable.
- Some third-party or virtual HID devices expose a similar interface but do not implement all features.

### Polling rate changes do not persist

The application sends a write command and immediately polls the device again. If the receiver or mouse resets during the operation, repeat the change after the connection is stable.

If **SetPollingRate** is unsupported for the active firmware or feature index, the UI will return to the value reported by the device.

### Telemetry reports 0 Hz or low IPS

- Move the mouse after opening the widget.
- Confirm Raw Input registration succeeded.
- Move the widget off the mouse only; it does not need to own mouse focus.
- Close applications that intercept or block raw mouse input.
- Live Hz is measured over a rolling 250 ms interval and may fluctuate under short moves.

### High DPI values do not appear

The service reads the adjustable-DPI feature and updates the cached value from its response. The DPI slider cannot exceed 25,600 and snaps to 50-DPI increments.

### The application cannot build

Verify the installed SDK:

```powershell
dotnet --info
```

Confirm that the selected SDK supports `net11.0-windows`. If Visual Studio is used, install the **.NET desktop development** workload and the .NET 11 SDK or preview component supplied for that SDK line.

## Privacy

The application:

- Does not make HTTP requests
- Does not collect or transmit telemetry
- Does not write application telemetry to disk
- Reads local HID and Windows pointer settings
- Stores no credentials or personal configuration in application files

Pointer speed and mouse acceleration changes are applied through Windows system APIs and are persistent through the Windows `SPIF_UPDATEINIFILE` flag.

## Limitations

- HID++ feature implementation is firmware-dependent
- Battery runtime is estimated, not measured at the cell level
- Report-rate changes and DPI changes are mouse/firmware-dependent
- Raw Input cannot distinguish every vendor-specific click or scroll state
- Throughput shown in the UI is estimated from assumed report size
- Wireless link quality is inferred from HID++ transfer reliability
- The widget is intended for Windows and will not function as-is on other operating systems

