# Auto Typer

A Windows 10/11 auto typer: press a hotkey and your saved text gets typed for you.
Hotkeys come in **website sets**: a Facebook set only works on Facebook tabs, an Instagram set only on Instagram tabs, and every other tab (YouTube, etc.) is left alone. Works with Chrome and Edge.

## Install

1. Go to [**Releases**](https://github.com/geoffreymamcer/auto-typer/releases/latest) and download **AutoTyper-Setup.exe**.
2. Run it. No admin rights needed. It installs to `%LOCALAPPDATA%\Programs\AutoTyper` and adds Start menu and desktop shortcuts.
   If SmartScreen shows "Windows protected your PC", click **More info > Run anyway** (the app isn't code-signed).

## Update

Click **Check Update** in the app (or *Help > Check for Updates*). If there's a newer release it downloads it, installs it silently and reopens the app.
Your sets and hotkeys are stored in `%APPDATA%\AutoTyper\data.xml` and are kept across updates and reinstalls.

## Using it

1. **New Set**: name it (e.g. `Facebook`) and in *Works on* type words from the tab title: `facebook, messenger`.
2. Pick the set, click **Add**, press a hotkey, type the text, **Ok**.
3. Open that site in Chrome/Edge and press the hotkey.

The bottom-right corner shows which set is active. **Pause** (Ctrl+P) turns all hotkeys off.

## Publishing a new version (for changes you make)

1. Edit the code (`AutoTyper.cs`).
2. Change the number in the `VERSION` file, e.g. `1.2.0` to `1.2.1`.
3. Commit and push to `main`. Your commit message becomes the "What's new" text.

GitHub Actions (`.github/workflows/release.yml`) then builds `AutoTyper.exe` and `AutoTyper-Setup.exe` and publishes release `v1.2.1`. About 2 minutes later, **Check Update** in the app installs it.
Pushing without changing `VERSION` doesn't publish anything. You can also run the workflow by hand from the **Actions** tab.

## Building locally

Double-click `build.bat`. It uses the C# compiler that comes with Windows, so nothing to install, and writes `dist\AutoTyper.exe`.
If [NSIS](https://nsis.sourceforge.io) is installed it also builds `dist\AutoTyper-Setup.exe`.

## Files

| File | What it is |
|---|---|
| `AutoTyper.cs` | The whole app (C# WinForms, single file) |
| `VERSION` | The app version, used by the build and the updater |
| `installer.nsi` | Installer script (NSIS) |
| `build.bat` | Builds the exe (and installer if NSIS is present) |
| `app.ico` | App icon |
