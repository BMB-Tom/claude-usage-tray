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
  - A dedicated card for the weekly Fable limit, with its reset time and a pace tick. It also shows how much of your weekly all-models limit Fable may use and how much it has used so far.
  - When your plan has no separate Fable limit, it says that Fable draws from your weekly all-models limit.
  - It also shows your local Fable activity from Claude Code on this PC: requests, output tokens and top effort.
- **This week by product**: how your weekly usage splits between Claude Code, chats and other products.
- **Insights (expandable)** for 24 h / 7 d / 30 d:
  - Most used model, with share of requests and output tokens.
  - Effort by model: which effort level (Low / Medium / High / X-High / Max) you use most for each model.
  - 14-day activity chart.
  - claude.ai chats by model.
- **Tray ring icon**: the icon itself is a live gauge of the busiest limit. It turns amber at 70% and red at 90%. The tooltip lists every limit.
- **Limit alerts**: an optional Windows notification at 80% and 95% of each limit.
- **Start with Windows**: an optional setting that starts the app straight to the tray.
- **Updates from GitHub**: the app checks this repository's latest release shortly after it starts and every 6 hours. When a newer version is out, you get a Windows notification with **Update now**, and a banner in the flyout. Updating downloads the release's setup, verifies its size and SHA-256 against GitHub, installs it silently and restarts the app. You can also check from Settings → Updates or the tray menu.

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
- Nothing is sent anywhere except claude.ai, and the update check: an anonymous request to the GitHub API for this repository's latest release.

## Install

Download `ClaudeUsageTray-Setup-<version>-x64.exe` from [Releases](https://github.com/BMB-Tom/claude-usage-tray/releases/latest) and run it (or see [Installer](#installer) to build it yourself).

- Installs for the current user only, into `%LOCALAPPDATA%\Programs\Claude Usage Tray`. No admin prompt.
- Bundles .NET and the Windows App SDK, so there's nothing else to install.
- Adds a Start menu shortcut, and optionally a desktop shortcut and Start with Windows.
- Upgrading or uninstalling closes a running copy cleanly first. An upgrade keeps your Start with Windows choice.
- The uninstaller asks whether to also remove your saved sign-in and settings.
- Later versions install from inside the app (see Updates from GitHub above).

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

This publishes a self-contained, trimmed Release build to `artifacts\installer\app-x64` and packages it with [installer/ClaudeUsageTray.iss](installer/ClaudeUsageTray.iss) into `artifacts\installer\ClaudeUsageTray-Setup-<version>-x64.exe` (about 25 MB). The version comes from `<Version>` in the csproj; `-Version 1.2.3` overrides it.

### Releasing an update

1. Bump `<Version>` in [src/ClaudeUsageTray/ClaudeUsageTray.csproj](src/ClaudeUsageTray/ClaudeUsageTray.csproj), then commit and push.
2. Run `.\tools\publish-release.ps1 -Notes "What changed"`. It builds the setup and creates the GitHub release `v<Version>` with it attached.

Installed copies find it on their next check. The app looks for an asset named `ClaudeUsageTray-Setup-*-x64.exe` (or `-arm64.exe`) on the latest non-draft, non-prerelease release, so keep that name.

To test the updater, install an older build of the same code (`.\tools\build-installer.ps1 -Version 1.0.9`), then run `ClaudeUsageTray.exe --update`.

### Command-line flags

| Flag | Effect |
| --- | --- |
| `--autostart` | Start hidden in the tray (used by Start with Windows) |
| `--sign-in` / `--sign-in=google\|apple\|email` | Open the sign-in window, optionally clicking that provider for you |
| `--demo` | Show sample data without signing in (handy for screenshots) |
| `--quit` | Close the running copy (the installer uses the same signal) |
| `--update` | Check GitHub now and install a newer release if there is one |
| `--diagnostics` | Save the raw usage response to `%LOCALAPPDATA%\ClaudeUsageTray\usage-raw.json`, for troubleshooting the parser |
| `--unregister-notifications` | Remove the app's Windows notification registration (the uninstaller runs this) |

Running the exe again while it's already running just opens the flyout.

## Project layout

```
src/ClaudeUsageTray/
  App.xaml(.cs)          app resources, glass styles, tray menu wiring
  Program.cs             single-instance entry point
  Views/                 FlyoutWindow (main UI), SignInWindow, GlassBackdrop (acrylic)
  Controls/              RingGauge, MeterBar, SegmentBar, ActivityChart (Composition-animated)
  Services/              ClaudeApi, BrowserFetcher (WebView2 transport), UsageController,
                         LocalStatsService (Claude Code logs), Storage (settings, DPAPI session),
                         UpdateService (GitHub releases), Notifier (Windows app notifications)
  Interop/               Shell_NotifyIcon tray icon, dynamic ring icon renderer, Win32 P/Invoke
  Helpers/               formatting, palette, animation helpers, log
tools/make-icon.ps1      regenerates Assets/AppIcon.ico and AppIcon.png
tools/build-installer.ps1  builds the setup exe
tools/publish-release.ps1  builds the setup and publishes it as a GitHub release
installer/               Inno Setup script
```

## Notes

- The claude.ai usage API is undocumented and may change. The parser reads the `limits` list first (session, weekly, and per-model weekly limits such as Fable), then falls back to the older `five_hour` / `seven_day*` objects, so it keeps working if either goes away.
- Extra-usage amounts are assumed to be reported in cents.
