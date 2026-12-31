# DDCBright

Screen brightness, actually controlled. A native Windows tray app for DDC/CI
monitor brightness — no Electron, no bundled runtime, just a real Mica
flyout that matches your Windows theme and gets out of your way.

<table>
<tr>
<td><img src="assets/screenshots/flyout-dark.png" width="320" alt="DDCBright flyout, dark theme, Ambient mode"></td>
<td><img src="assets/screenshots/settings-ambient.png" width="380" alt="DDCBright Settings, Ambient mode with the webcam Camera picker"></td>
</tr>
<tr>
<td><img src="assets/screenshots/flyout-light.png" width="320" alt="DDCBright flyout, light theme, Schedule mode"></td>
<td><img src="assets/screenshots/settings-schedule.png" width="380" alt="DDCBright Settings, Schedule mode with a gradual fade"></td>
</tr>
</table>

## Features

- **Flyout** — click the tray icon, drag a slider per monitor, done. Scroll over the tray icon (or hover it — the tooltip shows the current brightness %) to nudge brightness without even opening it. A small icon toolbar (Schedule, Ambient, link monitors, Settings) switches modes in one click, right from the flyout.
- **Schedule** — dim in the evening and brighten in the morning on fixed times or automatically at local sunrise and sunset (offline calculation with optional Windows location detection), with an optional gradual fade instead of an instant jump. On a multi-monitor setup, each monitor fades from its own current brightness rather than snapping to match whichever one it reads first.
- **Ambient** — uses Windows' built-in ambient light sensor when present (or samples your webcam every 30 seconds as a fallback) and sets brightness to match the room instead of following a fixed clock. It learns as you go: adjust brightness while Ambient is on and it remembers "at this room light, I want this" (down to 0%) and keeps running. Settings has a camera picker, a one-click "Test now" to check it's actually reading your sensor or camera, and a Reset for what it has learned.
- **Built-in laptop & external monitors** — controls external DDC/CI displays (using real EDID names) alongside built-in laptop panels via WMI, with per-monitor brightness offsets (`-50%` to `+50%`) to balance mismatched panels across linked, Schedule, and Ambient modes.
- **Scenes & eye comfort** — one-click **Day**, **Reading**, **Night**, and **Cinema** scenes, a hybrid **Warmth** slider (`2700K–6500K`, software gamma ramp with optional hardware RGB gain), optional **sub-zero dimming** (click-through, capture-excluded overlay below 0%), and automatic fullscreen/per-app rules.
- **Room lighting (local LAN)** — control a **TP-Link Tapo** dimmable bulb locally over KLAP v2 (tailored for the **Tapo L510E v3**, 1–100% dimming + on/off; requires enabling *Me → Third-Party Services → Third-Party Compatibility* in the Tapo app), **Home Assistant** lights (plus an optional Home Assistant lux sensor entity for Ambient mode), or **WLED** bias LED strips directly from the flyout, scenes, and Day/Night schedule. Credentials (Tapo password / HA token) are encrypted with **Windows DPAPI** (`CurrentUser`), and Ambient mode pauses briefly after lamp changes to prevent closed-loop oscillation.
- **Local HTTP API (opt-in)** — enable the loopback-only (`127.0.0.1`) API in Settings (default port `18420`) to query or control brightness, warmth, scenes, and the room lamp from scripts or Home Assistant without administrator privileges.
- **Global shortcuts** — optional system-wide keyboard shortcuts (defaults: `Ctrl+Alt+Up` / `Ctrl+Alt+Down` / `Ctrl+Alt+A`) to nudge brightness or toggle auto mode from anywhere.
- **Manual takes over** — drag a slider or scroll the tray icon while Schedule is active, and it switches back to manual (Off) automatically instead of getting silently overwritten on the next tick. (In Ambient, the same adjustment teaches it instead.)
- **Native UI** — real Mica/Acrylic, matches your Windows light/dark theme and accent color, not a repainted cross-platform toolkit window.
- **Check for Updates** — right-click the tray icon; checks GitHub Releases and offers to open the releases page if a newer version is out.
- **Tells you when a monitor doesn't respond** — DDC/CI writes can silently fail (asleep, flaky USB-C hub); the flyout shows a small warning next to that monitor instead of pretending it worked.
- **Quiet** — registers its own autostart at login on first run, with a Settings toggle to turn it off; no installer nagging, no background service beyond the tray icon itself.

## Install

Grab an asset from [Releases](https://github.com/mvrck19/ddcbright/releases) — both are named for what they are:

- **Installer** — `ddcbright-setup-<version>.exe`. Adds a Start Menu shortcut and a proper Add/Remove Programs entry. No admin rights needed (installs to your user profile).
- **Portable** — `ddcbright-<version>-portable.exe`. Self-contained, nothing to install, run it from anywhere. It still registers its own autostart entry on first launch (toggle it off in Settings if you don't want that) since that happens in the app itself, not the installer.

## Troubleshooting

- Make sure your monitor supports DDC/CI and it's enabled in the monitor's OSD menu — DDC/CI access uses the OS's own display API, no extra setup needed on Windows.
- Ambient mode not reacting? Open Settings → Ambient → **Test now** to see exactly what the sensor or camera captured, or check `%AppData%\ddcbright\ambient.log` for a per-attempt history.
- App crashed? Check `%AppData%\ddcbright\crash.log` — every unhandled exception is written there. See [Diagnostics](#diagnostics) below.

## Testing & performance

The Windows app has three layers of automated checks, all under `windows/`:

- `dotnet test windows/DdcBright.Tests` — unit tests for the pure logic (schedule/fade math, the debounce collapsing behavior, ambient-light brightness mapping, display identity/scaling, HiDPI positioning, and the tray-scroll hook's decision logic).
- `dotnet test windows/DdcBright.UiTests` — end-to-end tests that drive the real Settings window via FlaUI/UI Automation.
- `dotnet run -c Release --project windows/DdcBright.Benchmarks` — [BenchmarkDotNet](https://benchmarkdotnet.org/) microbenchmarks for the hot paths, headlined by the tray-icon scroll hook's callback logic; see [`windows/DdcBright.Benchmarks/README.md`](windows/DdcBright.Benchmarks/README.md). Local/manual only — not run in CI, since statistical benchmarks need a quiet machine to mean anything.

One fix worth calling out: `TrayIconScrollHook` installs a global low-level Windows mouse hook (needed to catch scroll-over-tray-icon), which Windows serializes *all* system mouse input through — if its owning thread stalls (e.g. suspended at a debugger breakpoint), the whole desktop's mouse input can stall with it. The app now skips installing that hook whenever a debugger is attached, so an edit/rebuild/relaunch cycle in Visual Studio can't trigger it.

## Diagnostics

Two always-on pieces, both in Release builds:

- **Crash reporting** (`CrashReporting.cs`) — every unhandled exception (WPF UI thread, AppDomain, or an unobserved `Task`) is written to `%AppData%\ddcbright\crash.log`. Nothing is sent off the machine.
- **Latency log** (`Perf.cs`) — `Perf.Measure("...")` scopes write to `%AppData%\ddcbright\perf.log`: every flyout open (and its theme/content/show/layout phases) is logged, while DDC/CI `get_monitors`/`get_brightness`/`set_brightness` and the scheduler tick are only logged when they take over 200ms (marked `SLOW`).
- **Performance data** (`DdcBrightEventSource.cs`) — an ETW provider named `DdcBright`, with Start/Stop events around the hot paths that matter most for a DDC/CI app: the hardware brightness get/set calls, the schedule-fade tick, and ambient-light luma computation. Near-zero cost when nothing's listening; capture it with:
  ```powershell
  dotnet-trace collect --process-id <pid> --providers DdcBright
  ```
  then inspect the resulting `.nettrace` via `dotnet-trace convert --format speedscope` (open in speedscope.app) or PerfView.

## Contributing

Contributions are welcome! Please feel free to submit a Pull Request.

For changes to the Windows app, run the unit tests (`dotnet test windows/DdcBright.Tests`) and the UI tests (`dotnet test windows/DdcBright.UiTests/DdcBright.UiTests.csproj`) before opening a PR.

## License

[MIT](LICENSE)
