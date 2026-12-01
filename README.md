# Dynamic Island Native (C# .NET 8 + WPF)

A complete, ultra-lightweight native Windows 10/11 regeneration of the **Dynamic Island PC Notch / Bento Deck** application.

## Why Native C# (.NET 8) + WPF?
Compared to Flutter Desktop (~80–150 MB RAM, continuous polling across MethodChannels):
- **~25–45 MB idle RAM** (with automatic working-set trimming & frozen 128px decoded thumbnails).
- **~0.0% idle CPU**:
  - **SMTC Media** is 100% event-driven (`CurrentSessionChanged`, `MediaPropertiesChanged`, `PlaybackInfoChanged`).
  - **WhatsApp Notifications** are 100% event-driven (`UserNotificationListener.NotificationChanged`).
  - **Volume HUD** is 0ms event-driven via CoreAudio COM (`IAudioEndpointVolumeCallback`).
- **Native Win32 transparency & click-through**: `AllowsTransparency="True"` + `WS_EX_TOOLWINDOW` + adaptive `WS_EX_TRANSPARENT` hit-testing + global outside-click collapse hook + `Ctrl+Shift+Q` exit hotkey.
- **Zero third-party NuGet dependencies**: Uses pure .NET 8 + Windows 10/11 WinRT SDK + Direct COM/Win32 Interop.

## Full Feature Parity
1. **Floating Morphing Capsule**: Compact Pill, Media Pill (with waveform), 0ms Volume HUD, Alert / WhatsApp / Agent Approval Pill, and 5-Tab Expanded Bento Deck.
2. **Universal Media (SMTC)**: Spotify, Anghami, YouTube/Browsers, Apple Music, VLC + Deezer online artwork fallback + prominent poster color extraction + Seek + Mock Mode.
3. **Sound & Per-App Audio Mixer**: Master Volume slider, Mute, Output Device switcher (`IPolicyConfig`), Per-App Volume Mixer (`IAudioSessionManager2`), Live Mic Level (`IAudioMeterInformation`).
4. **Wi-Fi Deck**: Native `WlanApi` status, SSID, signal quality, network scan, connect, and Settings shortcut.
5. **Timer & Stopwatch Deck**: Presets (`+1m`, `5m`, `10m`, `25m`, `45m`), Stopwatch with Laps & Fastest/Slowest highlighting.
6. **Telemetry & Privacy**: FPS, CPU/GPU temp & load, Fullscreen Game Mode auto-detection, live Mic/Cam privacy dots, Screenshot (`Win+Shift+S`), Bluetooth shortcut.
7. **WhatsApp Exclusive Mode**: Intercepts WhatsApp toasts and hides the default Windows bottom-right banner (`ShowBanner = 0`) with a 1-click Unhide/Hide toggle in Settings.
8. **Antigravity & AI Agent IPC (`127.0.0.1:3030`)**: HTTP + WebSocket endpoints (`/notify`, `/agent/approval`, `/agent/start`, `/agent/complete`, `/status`) + `%TEMP%\dynamic_island_ipc.json` watcher.
9. **Theme Engine (`.ditheme`) & Localization**: Import `.ditheme` ZIPs, bundled presets (Obsidian Minimal, Cyberpunk Neon, Arasaka Red), Potato / Balanced / High-End profiles, English (LTR) & Arabic (RTL).

## Build & Run

### Prerequisites
- [.NET 8 SDK (Windows x64)](https://dotnet.microsoft.com/download/dotnet/8.0)

### Run in Debug
```powershell
cd C:\Users\youse\StudioProjects\dynamic_island_native
dotnet run
```

### Publish Single-File Release EXE
```powershell
dotnet publish -c Release -r win-x64 --self-contained false
```
Output executable: `bin\Release\net8.0-windows10.0.22621.0\win-x64\publish\DynamicIsland.exe`

### Test Scripts
```powershell
.\scripts\send_notification.ps1
.\scripts\test_whatsapp.ps1
.\scripts\test_agent_approval.ps1
```
