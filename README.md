# Claude Usage Tray

A lightweight Windows tray app, built with WinUI 3, that shows your Claude plan usage at a glance: the current 5-hour session, the rolling weekly limits, Fable usage and extra usage. Click the tray ring to open a glass-style flyout. Expand **Insights** to see which models and effort levels you use most.

> Unofficial. Not affiliated with or endorsed by Anthropic. It reads the same usage data that claude.ai shows you in Settings → Usage.

## Features

- **Sign in with your Claude account**: Continue with Google, Continue with Apple, or email, in a secure WebView2 window on claude.ai itself. The app never sees your password.
- **Rolling limits**:
  - Current session (5-hour window) shown as an animated ring with a reset countdown and a pace indicator.
  - Every weekly limit the API returns (all models, per-model limits), each with a "time elapsed" tick so you can tell whether you're ahead of or behind pace.
  - Extra usage spend for the month, when it's enabled.
- **Fable usage**:
  - A dedicated card. When your plan has a separate Fable limit it shows that limit; otherwise it says that Fable draws from your weekly all-models limit.
  - It also shows your local Fable activity: requests, output tokens and top effort.
- **Insights (expandable)** for 24 h / 7 d / 30 d:
  - Most used model, with share of requests and output tokens.
  - Effort by model: which effort level (Low / Medium / High / X-High / Max) you use most for each model.
  - 14-day activity chart.
  - claude.ai chats by model.
- **Tray ring icon**: the icon itself is a live gauge of the busiest limit. It turns amber at 70% and red at 90%. The tooltip lists every limit.
- **Limit alerts**: an optional notification at 80% and 95% of each limit.
- **Start with Windows**: an optional setting that starts the app straight to the tray.

## Lightweight by design

- No polling while idle beyond one small request batch every few minutes (interval is configurable, default 5 min).
- Animations run on the compositor thread (ring sweep, bars, stagger-in, ambient glow). They're paused while the flyout is hidden.
- The headless WebView2 used to talk to claude.ai is created on demand and closed 10 s after the last request. No browser processes linger.
- After the flyout hides or a background refresh finishes, the app compacts the GC heap and hands its working set back to Windows. Typical idle working set is about 10–20 MB.
- Workstation non-concurrent GC with `ConserveMemory`, ReadyToRun for fast start (~200 ms to tray).
- Only the WinUI component of the Windows App SDK is referenced. The AI, ML and Search runtimes aren't shipped.

## Where the numbers come from

| Data | Source |
| --- | --- |
| Session / weekly / Fable / extra usage | `claude.ai/api/organizations/{org}/usage`, the endpoint behind claude.ai's usage page |
| Plan and account | `claude.ai/api/organizations`, `claude.ai/api/account` |
| claude.ai chats by model | `claude.ai/api/organizations/{org}/chat_conversations` (most recent 200) |
| Model / effort / token insights | Claude Code session logs on this PC (`~/.claude/projects/**/*.jsonl`, or `CLAUDE_CONFIG_DIR`). These are read locally and never uploaded. |

claude.ai sits behind Cloudflare, so requests go through a hidden WebView2 that shares your signed-in claude.ai session. That's the same browser profile the sign-in window uses.

## Privacy and security

- Your claude.ai session cookies are encrypted with Windows DPAPI (current-user scope) in `%LOCALAPPDATA%\ClaudeUsageTray\session.bin`.
- The WebView2 profile, settings and a small rolling log (256 KB max) live in `%LOCALAPPDATA%\ClaudeUsageTray`.
- **Sign out** (Settings → Sign out, or the tray menu) clears the stored session and the WebView2 profile's cookies and cache.
- Nothing is sent anywhere except claude.ai.

## Install

Run `ClaudeUsageTray-Setup-<version>-x64.exe` (see [Installer](#installer) to build it).

- Installs for the current user only, into `%LOCALAPPDATA%\Programs\Claude Usage Tray`. No admin prompt.
- Bundles .NET and the Windows App SDK, so there's nothing else to install.
- Adds a Start menu shortcut, and optionally a desktop shortcut and Start with Windows.
- Upgrading or uninstalling closes a running copy cleanly first.
- The uninstaller asks whether to also remove your saved sign-in and settings.

## Requirements

- Windows 10 version 2004 (build 19041) or later; Windows 11 recommended for the full glass effect
- Microsoft Edge WebView2 Runtime (already installed on current Windows)
- To build: [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), and [Inno Setup 6](https://jrsoftware.org/isinfo.php) for the installer

## Build and run

```powershell
cd src\ClaudeUsageTray
dotnet build -c Debug
.\bin\Debug\net10.0-windows10.0.26100.0\win-x64\ClaudeUsageTray.exe
```

Release build (ReadyToRun, framework-dependent .NET 10, self-contained Windows App SDK):

```powershell
dotnet publish src\ClaudeUsageTray -c Release -o artifacts\publish
```

Then run `artifacts\publish\ClaudeUsageTray.exe`. ARM64 builds automatically on ARM64 machines, or pass `-r win-arm64`.

### Installer

```powershell
winget install JRSoftware.InnoSetup    # once
.\tools\build-installer.ps1             # or -Runtime win-arm64
```

This publishes a self-contained, trimmed Release build to `artifacts\installer\app-x64` and packages it with [installer/ClaudeUsageTray.iss](installer/ClaudeUsageTray.iss) into `artifacts\installer\ClaudeUsageTray-Setup-<version>-x64.exe` (about 25 MB). The version comes from `<Version>` in the csproj.

### Command-line flags

| Flag | Effect |
| --- | --- |
| `--autostart` | Start hidden in the tray (used by Start with Windows) |
| `--sign-in` / `--sign-in=google\|apple\|email` | Open the sign-in window, optionally clicking that provider for you |
| `--demo` | Show sample data without signing in (handy for screenshots) |
| `--quit` | Close the running copy (the installer uses the same signal) |

Running the exe again while it's already running just opens the flyout.

## Project layout

```
src/ClaudeUsageTray/
  App.xaml(.cs)          app resources, glass styles, tray menu wiring
  Program.cs             single-instance entry point
  Views/                 FlyoutWindow (main UI), SignInWindow, GlassBackdrop (acrylic)
  Controls/              RingGauge, MeterBar, SegmentBar, ActivityChart (Composition-animated)
  Services/              ClaudeApi, BrowserFetcher (WebView2 transport), UsageController,
                         LocalStatsService (Claude Code logs), Storage (settings, DPAPI session)
  Interop/               Shell_NotifyIcon tray icon, dynamic ring icon renderer, Win32 P/Invoke
  Helpers/               formatting, palette, animation helpers, log
tools/make-icon.ps1      regenerates Assets/AppIcon.ico
tools/build-installer.ps1  builds the setup exe
installer/               Inno Setup script
```

## Notes

- The claude.ai usage API is undocumented and may change. The parser is intentionally lenient: any `five_hour`, `seven_day*` or Fable bucket it finds is shown.
- Extra-usage amounts are assumed to be reported in cents.
