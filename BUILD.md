# Build Namao on Windows x64

Start in the **source folder** containing `Rill.sln`, `Directory.Build.props` and `build.ps1`. The installer includes this guide, but the installed application folder is not a source checkout. Copy the project sources and scripts to build on another PC. To run the release there, the installer alone is enough.

## Release identity and prerequisites

Signed builds also require Windows SDK x64 signing tools. This checkout already has a public certificate in `Namao-Publisher.cer`. Its matching private key stays in the original builder’s Windows user certificate store. Only run `.\init-signing.ps1` for a new, separate identity on an initial checkout without a certificate. A new identity cannot issue updates to existing installations. Do not replace the pin on this PC. Read [SECURITY.md](SECURITY.md) for trust limitations, updates and the review checklist.

For each release, bump the version in Directory.Build.props and browser/manifest.json. The package script reads the desktop file version for NSIS, staging and backup names, and the update announcement. It signs the app, bridge, inventory, installer, uninstaller and announcement. Use all three update files together.

Use PowerShell 7 and a [.NET SDK](https://dotnet.microsoft.com/download/dotnet/10.0) that can target `net10.0-windows`. The desktop uses C# 12 and WPF. This build was checked with SDK 11.0.101. The SDK includes the compiler. You do not need Visual Studio, Node.js or a global copy of NSIS to compile and package the app.

```powershell
Set-Location -LiteralPath 'D:\code\download manager'
dotnet --list-sdks
```

Change the first path if you moved the sources. Keep the workspace in a trusted folder that only you can edit. On a fresh machine, allow space for a self-contained runtime, the media tools, the staging folder and the installer. The first restore needs an internet connection for missing .NET packs, GitHub release assets, licenses and the NSIS ZIP from SourceForge. The build does not submit an extension, call Mozilla signing or upload your queue.

## Build an installer while Namao is running

```powershell
.\build.ps1 -PackageOnly
Get-FileHash -Algorithm SHA256 -LiteralPath .\dist\Namao-Setup-x64.exe
Get-Content -LiteralPath .\dist\Namao-Setup-x64.exe.sha256
```

The switch compiles and publishes both programs into a fresh directory under `.test-data`, builds both extension folders, and packages the results. It leaves the current `dist\Namao` folder alone. Compare the two SHA-256 values to check for a copying error. The installer uses a personal signing key. A checksum alone cannot identify a publisher.

The script verifies the media executable hashes and the NSIS archive. If a checksum fails, stop and verify the source and pinned version. Do not disable the checks. If a tool or license is missing from a partial cache, run `.\get-media-tools.ps1` again.

## Build and verify offline

With the local signing identity, SDK, runtime packs, media tools and NSIS already cached, run the following commands. The offline NuGet configuration clears remote package sources. Missing inputs cause a build failure. The verifier pins the personal certificate. A new publisher must set the verifier's expected SHA-256 fingerprint using an independently trusted copy of the new certificate.

```powershell
.\build.ps1 -Offline -PackageOnly
.\Verify-Namao.ps1
.\test-setup.ps1 -Offline
```

If `dist\Namao` still contains an older signed release from the same publisher, use `.\test-setup.ps1 -Offline -PreviousDirectory .\dist\Namao` for the last command. This copies the old release into a disposable folder before testing missing components, two simultaneous installers, replacement and backup integrity. The test leaves the original in place. The optional dependency advisory query below requires network access. The live Defender test uses the machine's existing security policies. Omit both during an offline review.

## Update the runnable development copy too

Finish any private transfers first. Right-click Namao in the tray and choose **Exit** so the runtime files are unlocked. Closing the window may only hide it. Run these commands from the same folder.

```powershell
.\build.ps1
.\dist\Namao\Namao.exe --tray
```

Keep the entire `dist\Namao` folder together. It contains the desktop app, native messaging bridge, runtime, media tools, browser extensions and guides. In the desktop settings, enable the browser connection for the copy you actually run. If you move it, disconnect and reconnect so the native host points to the new path. Reload your browser extension after a change.

## Compile only, without producing an installer

```powershell
if (!(Test-Path -LiteralPath .\.media-cache\media\yt-dlp_win.zip)) { .\get-media-tools.ps1 }
dotnet build .\Rill.sln -c Release
```

The desktop output is `Rill\bin\Release\net10.0-windows\Namao.exe`. The separately built bridge is in `Rill.Bridge\bin\Release\net10.0-windows`. For a complete runnable release with both programs together use `.\build.ps1`. The original Rill names in the solution and protocol preserve compatibility.

## Test without changing the active extension

Run the following after the Release build. The first two tests use isolated Windows data. The browser checks require Node.js and use mock tabs, site approvals and native messaging.

```powershell
dotnet .\Rill.Tests\bin\Release\net10.0-windows\Rill.Tests.dll
dotnet .\Rill.DesktopTests\bin\Release\net10.0-windows\Rill.DesktopTests.dll .\.test-data\Namao
$env:NAMAO_BROWSER_BUILD = '.test-data\browser-test'
.\build-browsers.ps1 -ReleaseDirectory $env:NAMAO_BROWSER_BUILD
node .\Rill.Tests\browser-tests.cjs
node .\Rill.Tests\browser-tests.cjs --zen
node .\Rill.Tests\site-popup.cjs
```

With Edge and the Node Playwright module available, run `node .\Rill.Tests\video-browser.cjs .\.test-data\browser-test\browser` to test the overlay against a local fixture. After packaging, `.\test-setup.ps1` runs the generated installer in extraction-only mode and checks every file against the build inventory.

### Security checks

```powershell
dotnet build .\Rill.sln -c Release -p:AnalysisModeSecurity=All
dotnet list .\Rill.sln package --vulnerable --include-transitive
dotnet .\Rill.Tests\bin\Release\net10.0-windows\Rill.Tests.dll --defender
dotnet .\Rill.Tests\bin\Release\net10.0-windows\Rill.Tests.dll --box .\.media-cache\media
.\test-setup.ps1
```

## Load the browser files

For browser-only development, use the separate test folder above. Rebuild the entire signed package when shipping changes. Editing the signed folders invalidates the inventory. This only generates files. It cannot sign or permanently install an unsigned extension. Keep the bridge and desktop at version 0.7.0 or newer for private downloads.

- **Zen** — After each restart, use the Namao tray menu **Set up Zen** to copy the internal address and manifest path. In Zen open `about:debugging#/runtime/this-firefox`, click **Load Temporary Add-on** and select `dist\Namao\zen\manifest.json`. In `about:addons` open **Extensions → Namao Download Manager → Run in Private Windows** and choose **Allow** only if you want this access. Check that setting after each temporary installation. Leave all-websites access off.
- **Chrome** — Load `dist\Namao\browser` through **Load unpacked** in the extension manager. Incognito remains disabled.
- **No extension** — Right-click the tray icon and choose **Add private links** or press **Ctrl+Shift+N** in Namao. Enter a link, select quality if offered and confirm the destination. Clipboard history or sync can retain copied links.

## What private means here

The extension uses the browser's private-tab flag, sends selected links through a separate message field and does not let a private popup change site approvals. Older desktop versions reject that message. The desktop omits private jobs from saved queue files, skips its shared quality cache and suppresses completion notifications for them. Private jobs remain visible in the desktop list until removal or app exit, including after a private window closes. They cannot resume after exiting Namao.

A private download still contacts the source and any redirects. YouTube quality requests contact YouTube and may repeat when confirming. Downloaded files remain on disk. Namao tries to remove incomplete private files on normal exit. A crash or a locked file can leave partial data. Windows, other applications, the clipboard, backups and network services can retain traces. This feature cannot guarantee anonymity or secure erasure.
