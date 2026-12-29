# ApplyFlow Desktop

Compiled Windows desktop build of ApplyFlow. The window, local database, browser, Claude.ai session, ApplyMind store, and `.applyflow` import/export run in C# with WebView2.

## Requirements

- Windows 10/11 x64
- WebView2 Runtime (included with current Windows 11, or install from Microsoft)
- .NET 10 SDK and NSIS, only when building from source

## Build and run

```powershell
dotnet build ApplyFlow.csproj -c Release
dotnet run --project ApplyFlow.csproj
```

The compiled program is `bin/Release/net10.0-windows/ApplyFlow.exe`.

Data stays in `%APPDATA%\ApplyFlow\applyflow.sqlite`.

## Coming from the Electron version

Both versions use the same folder, `%APPDATA%\ApplyFlow`, and the same database, so applications, documents, the profile and settings are there at the first start. The saved API key, site passwords and the ApplyMind key are opened with the key the Electron version keeps in `Local State`, so do not delete that file. The Claude.ai sign-in stays, because both versions use the Chrome profile in `claude-chrome`.

Sign in to Dice, Jobright and other sites once more in the job browser. WebView2 keeps its cookies in its own folder.

Before the first start, make a backup in the Electron version (Settings) and quit it (tray icon, Quit). Do not run both at the same time.

## Where things are

| Folder | Contents |
| --- | --- |
| `www/` | The screens, the same build the Electron version uses. They call the app through `window.applyflow` |
| `Assets/bridge.js` | `window.applyflow` for the screens |
| `Assets/layout.js` | Drag handles that resize the menu and the Apply panel, and the control that collapses the menu to icons |
| `Assets/page-host.js`, `dice-page.js`, `main-world.js` | Read and fill job pages |
| `Assets/claude-page.js` | Reads and fills the Claude.ai page |
| `Host/` | `IpcRouter` (every call the screens can make), secrets, JSON, the Claude API proxy |
| `Data/` | The SQLite store |
| `ApplyMind/` | Saved answers: encryption, question matching, training, export |
| `Sync/` | `.applyflow` export, import, backups |
| `Browser/` | The job browser: tabs, pop-ups, page messages, real clicks and file choices |
| `Claude/` | Claude.ai chats in a separate Google Chrome, or in WebView2 when Chrome is not installed |

If you build the screens again from the Electron project, copy the rules at the end of `www/assets/index-*.css` into its stylesheet first. They fix the layout while an error banner is shown and are not in that project yet.

WebView2 and Chrome are used from the window's thread only. ApplyMind and Sync work runs in the background.

## Windows setup

The Electron project shipped `ApplyFlow-Setup-<version>.exe`. The C# release uses the same name and the same per-user install: a setup wizard, a folder you can change, and Start menu and desktop shortcuts.

```powershell
powershell -File scripts/package-win.ps1
```

That writes `release/ApplyFlow-Setup-2.3.28.exe`. The setup includes the .NET runtime, so the installed program does not need the SDK. Uninstalling removes the program and shortcuts and leaves `%APPDATA%\ApplyFlow` in place.

## Publish a folder you can copy

```powershell
dotnet publish ApplyFlow.csproj -c Release -r win-x64 --self-contained false -o publish
```
