# Dynamic Notch (Native C# WPF) — Complete Project Handoff

Use this document to bootstrap a new Antigravity chat with full context of everything built, fixed, and configured in this project.

---

## 1. Project Overview & Links
- **Local Workspace**: `C:\Users\youse\StudioProjects\dynamic_island_native`
- **GitHub Repository (Public)**: `https://github.com/YousefGamal7/dynamic_island_native_c-`
- **Live Website (Vercel)**: `https://dynamic-island-theme-studio.vercel.app/`
- **Current Version**: `1.1.10`
- **Tech Stack**: Zero-dependency **C# (.NET 8) + WPF** (`net8.0-windows10.0.22621.0`, `PublishSingleFile=true`, `SelfContained=false`).
- **Footprint**: ~9.6 MB RAM idle, ~0.5% CPU, standard user mode (no UAC Admin required).
- **Exit Hotkey**: `Ctrl + Shift + Q` (or System Tray / Settings → Exit app).

---

## 2. Visual Design System (Matte Obsidian Stealth)
- **Theme Palette**: Matte Obsidian Stealth (`#F212151A` capsule, `#CC161A21` cards, `#1AFFFFFF` 1px borders, emerald `#10B981` active indicators, coral `#F43F5E` default accent).
- **App Icon**: Option 1 **Obsidian Vinyl Notch** (`Assets\app_icon.jpg`, multi-size `Assets\app_icon.ico`, `Assets\installer_logo.bmp`), generated via `scripts\make_icon.ps1`.
- **Crisp 1080p Font Rendering**:
  - `DropShadowEffect` is isolated on a sibling background `Border` (`IslandShadowLayer`) behind `IslandCapsule` so WPF never rasterizes text into a blurry shadow bitmap.
  - Native 1:1 responsive dimensions (`616×312` on 1080p, `580×296` on smaller laptops, `660×334` on 1440p/4K) with `Segoe UI Variable Text, Segoe UI`, `TextFormattingMode="Ideal"`, `TextRenderingMode="Grayscale"`, and `UseLayoutRounding="True"`.
- **Global Dynamic Theme Engine**: All switches, buttons, sliders, volume bars, and 5px OLED scrollbars bind to `DynamicResource` brushes (`ThemeAccentBrush`, `ThemeAccentTextBrush`, `ThemeAccentSoftBrush`, `ThemeAccentBorderBrush`, `ThemeSurfaceBrush`, `ThemeBorderBrush`) updated live by `.ditheme` themes and softened Dual-Tone Adaptive Album Art.

---

## 3. Core Features Implemented

### A. Collapsed Notch Pill (3 Automatic Modes)
1. **Idle Mode** (`184×34`): Status dot, minimal center bar, live `HH:mm` clock.
2. **Activity Mode** (`288×46`):
   - **Spinning Retro Vinyl Disc** (with live album cover photo clipped inside the center label + spindle hole) **OR** **Poster Only** rounded square (toggled in Settings → Theme).
   - 3D album art flip (`ScaleX`) + vertical roll animation on track skip.
   - Live synced **LRCLIB lyrics** rolling line-by-line (toggleable via `Mini Pill` switch).
   - Animated EQ waveform bars (collapse into subtle dots when paused; static in Potato mode).
   - Real-time elapsed track timestamp (`m:ss`) using SMTC `tl.Position + (UtcNow - tl.LastUpdatedTime)`.
3. **Transparent Game Mode Overlay** (`276×44`):
   - Auto-detects both D3D fullscreen and **Borderless Windowed Fullscreen** games (ignoring browsers, IDEs, media players, and Windows Shell).
   - Shows **`GAME · <Game Name>`** for the **first 3 seconds**, then switches to compact real-time hardware telemetry.
   - Fades to **56% translucent stealth opacity** and re-asserts `HWND_TOPMOST` (`SWP_NOACTIVATE`) every 500ms so games don't push it behind the window.
   - Silences distracting toast banners during Game Mode.

### B. Expanded Main HUD (`TabBentoHome`)
- **Minimal Header**: Emerald dot + `Dynamic Notch` title; right-aligned **Settings** (with emerald update badge dot when an update is waiting), **Move**, and **Collapse** buttons.
- **2-Column Bento Row**:
  - **Now Playing Card**: 56px spinning LP vinyl disc (or 54px Poster Only), bilingual title/artist, Lyrics button, real-time scrub slider + elapsed/total timestamps, Prev / Accent Play-Pause / Next.
  - **Telemetry Card**: Circular emerald ring + real **NVIDIA NVML (`nvml.dll`) GPU temp & utilization** (with PDH `\GPU Engine(*engtype_3D)\Utilization Percentage` fallback for AMD/Intel) + **native ETW DXGI Present FPS** (`DxgiFpsTracker.cs`). Shows real GPU temp (`70°C`) in standard user mode and switches to live per-game FPS when ETW permission is enabled.
  - **Antigravity CLI Agent Card**: Live status + **Approve / Reject** buttons.
- **6-Tile Quick Actions Row**:
  - **Volume** (rounded live fill bar + mouse-wheel scroll + click for Sound Mixer), **Timer**, **Wi-Fi**, **Bluetooth**, **Capture** (`Win+Shift+S`), **WhatsApp**.
- **Outside-Click Auto-Collapse**: Fixed for `.NET 8 PublishSingleFile` using `GetModuleHandle(null)` / `IntPtr.Zero` for `WH_MOUSE_LL` + native WPF `Window.Deactivated` (guarded during Move mode and file dialogs).

### C. Sub-Decks
- **Sound & App Mixer (`TabSoundDeck`)**: Thick interactive Master Volume pill bar, Output Device switcher, and Per-App Volume Mixer via native CoreAudio COM (`CoreAudioInterop.cs` with `[PreserveSig]` on all COM methods).
- **Wi-Fi Deck (`TabWifiDeck`)**: Native `wlanapi.dll` network scanner & connector.
- **Timer & Stopwatch (`TabTimerDeck`)**: Countdown presets, live stopwatch with fastest/slowest lap highlights.
- **Lyrics Modal (`TabLyricsDeck`)**: Mini vinyl/poster icon, `Mini Pill` toggle switch, smooth auto-scroll & scale/fade highlight, vinyl watermark empty state with working **Search again** button.
- **System Settings Deck (`TabSettingsDeck`)**: 2-column layout with left sidebar navigation (**Performance**, **Theme**, **Pill**, **Notifications**, **Language**, **Exit app**):
  - **Performance**: 3-way segmented Performance Profile (`Potato` / `Balanced` / `High-End Boost`), **Game Mode** switch + 1-click zero-terminal **Enable Live FPS** button (uses native `netapi32.dll` `NetLocalGroupAddMembers` via `--enable-fps`), **Start with Windows** toggle (`HKCU\...\Run`), and **Software Update** card.
  - **Theme**: 3-column clickable **Theme Preview Widget Grid**, `Import .ditheme`, **Media Artwork Style** (`Vinyl Disc` | `Poster Only`), and `Mock` preview player.
  - **Pill**: `Lyrics in minimized pill` toggle + collapsed modes info.
  - **Notifications**: **WhatsApp toast banner** hide/unhide + **Antigravity Agent Bridge** toggle switch.
  - **Language**: English (LTR) / Arabic (RTL) toggle.

### D. Media, Privacy & Notification Services
- **Media (`SmtcMediaService.cs`)**: Windows SMTC + **Anghami Desktop** window-title fallback (`▶ Title - Artist`) + `keybd_event` media keys + real-time `LastUpdatedTime` position calculation.
- **Privacy (`TelemetryInterop.cs`)**: Checks **both `HKLM` and `HKCU`** `ConsentStore\microphone` & `webcam` + `CoreAudioInterop.IsDefaultMicAvailableAndUnmuted()` + running-process verification so disabled/muted mics never get stuck.
- **WhatsApp (`WhatsAppNotificationService.cs`)**: Periodic 1.5s `UserNotificationListener.GetNotificationsAsync(Toast)` polling (required for unpackaged Windows 11 `.exe` apps).
- **Antigravity Bridge (`AntigravityHookInstaller.cs` & `IpcNotificationServer.cs`)**:
  - Loopback HTTP/WebSocket IPC server on `http://127.0.0.1:3030`.
  - Automatically installs `%USERPROFILE%\.gemini\config\dynamic_notch_hook.ps1` and merges `"dynamic-notch-bridge"` into `%USERPROFILE%\.gemini\config\hooks.json` for **any Windows user** on first launch (`PreInvocation`, `PreToolUse` on `run_command` for interactive Approve/Reject, `PostToolUse`, and `Stop`).
- **In-App Auto-Updater (`AutoUpdateService.cs`)**:
  - Silently checks GitHub Releases 5s after startup and every 3 hours.
  - Pops `UPDATE · Dynamic Notch vX.Y.Z Available` pill with release notes preview & 1-click **Accept** (downloads `DynamicNotch-Setup.exe` to `%TEMP%` and runs Inno Setup `/VERYSILENT`, upgrading and relaunching automatically).

---

## 4. Websites & Installer Files
- **Download Website**: `website\index.html` — Responsive Matte Obsidian landing page (mobile hamburger menu, interactive vinyl notch preview, auto-resolves latest GitHub Release `.exe` direct download, Trust/Privacy badges + SmartScreen explainer, zero source code tabs).
- **Theme Studio Website**: `theme-studio\index.html` — Responsive visual `.ditheme` builder with live Idle/Activity/Game/Expanded preview, preset widgets, color/radius/opacity/adaptive controls, Vinyl/Poster toggle, and zero-dependency client-side ZIP `.ditheme` export & import.
- **Modern 1-Click Installer**: `installer\DynamicIslandSetup.iss` — Inno Setup 6 script with Welcome/Dir/Ready/Finish pages disabled, custom `Assets\installer_logo.bmp`, `Assets\app_icon.ico`, automatic close of running `DynamicIsland.exe`, auto-start registry key, and auto-relaunch.
- **Build & Release Scripts**:
  - `scripts\make_icon.ps1` — Inline C# `IconBuilder` generating multi-size `Assets\app_icon.ico` + `Assets\installer_logo.bmp`.
  - `scripts\build_installer.ps1` — Runs `make_icon.ps1`, stops running app, `dotnet publish -c Release -r win-x64 --self-contained false`, compiles `dist\DynamicNotch-Setup.exe`, and copies to `website\downloads\`.
  - `scripts\release_1_1_4.ps1` — Full build + git commit/tag/push + release helper.

---

## 5. Important Technical Gotchas Already Solved
1. **COM `[PreserveSig]`**: Every COM method in `CoreAudioInterop.cs` must keep `[PreserveSig]` to prevent `0xC0000005` crashes on volume callbacks.
2. **WPF `DropShadowEffect` Blur**: Never place `DropShadowEffect` directly on `IslandCapsule`; keep it on sibling `IslandShadowLayer`.
3. **Single-File `WH_MOUSE_LL`**: Use `GetModuleHandle(null)` / `IntPtr.Zero` for global mouse hooks when `<PublishSingleFile>true</PublishSingleFile>`.
4. **GitHub Release Tag Format**: Latest releases use plain semver tags (`1.1.2`, `1.1.3`, `1.1.4`) with asset name `DynamicNotch-Setup.exe`. Always keep `<Version>` in `.csproj`, `MyAppVersion` in `.iss`, `AutoUpdateService.cs`, `MainWindow.xaml`, and `website/index.html` in sync when bumping versions.
5. **Borderless vs Exclusive Fullscreen**: Transparent Game Mode stays on top of **Borderless Windowed** games via `HWND_TOPMOST` + `SWP_NOACTIVATE`; legacy Exclusive Fullscreen bypasses Windows DWM overlays.

---

## 6. Quick Build & Release Commands
```powershell
cd C:\Users\youse\StudioProjects\dynamic_island_native
.\scripts\build_installer.ps1
Start-Process .\bin\Release\net8.0-windows10.0.22621.0\win-x64\publish\DynamicIsland.exe
```
