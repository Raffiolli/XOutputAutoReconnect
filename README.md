# XOutput Auto-Reconnect

A lightweight Windows system-tray companion for [XOutput](https://github.com/csutorasa/XOutput) that automatically restarts XOutput in the background whenever a wired USB gamepad disconnects and reconnects.

## Why?

When using a wired DirectInput controller with a loose cable in XOutput, briefly bumping the cable causes the controller to drop and reconnect. XOutput does not re-bind the controller automatically, so you normally have to close and reopen XOutput manually.

**XOutput Auto-Reconnect** fixes this:

- Listens for Windows HID device events (`WM_DEVICECHANGE`) with zero polling and near-zero CPU usage.
- Filters strictly for physical HID joysticks and gamepads (`UsagePage 0x01`, `Usage 0x04/0x05`) via Raw Input, ignoring keyboards, mice, USB drives, and ViGEm virtual Xbox 360 / DS4 controllers.
- Debounces flickering cables (1 second) and applies a restart cooldown (4 seconds) to prevent restart loops.
- Restarts `XOutput.exe` with `--minimized` straight to the system tray so it does not steal focus from fullscreen games.

## Requirements

- Windows with .NET Framework 4.x (pre-installed on Windows 10/11).
- [XOutput](https://github.com/csutorasa/XOutput) configured with **"Start when connected"** enabled for your controller.

## Usage

1. Place `XOutputAutoReconnect.exe` in the same folder as `XOutput.exe`.
2. Run `XOutputAutoReconnect.exe` (it will also launch `XOutput.exe` if it is not already running).
3. Right-click the tray icon for options:
   - **Open XOutput**
   - **Restart XOutput Now**
   - **Auto-Reconnect Enabled** (pause/resume)
   - **Start with Windows** (adds/removes `HKCU\...\Run` entry with `--minimized`)
   - **Exit**

Logs are written to `XOutputAutoReconnect.log` in the same directory.

## Building from Source

No Visual Studio or extra SDK required — compile directly with the built-in Windows .NET Framework C# compiler (`csc.exe`):

```powershell
& "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" `
  /nologo /target:winexe /optimize+ `
  /out:XOutputAutoReconnect.exe `
  /r:System.Windows.Forms.dll /r:System.Drawing.dll `
  XOutputAutoReconnect.cs
```

## License

MIT — see [LICENSE](LICENSE).
