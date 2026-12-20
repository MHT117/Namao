# Namao 0.7.1

A local Windows x64 download manager with a tray, a resumable queue, an optional video button and a public YouTube quality picker.

Open [the offline user and engineering guide](Namao-Guide.html) for the complete installation, design, privacy limits, dependencies, tests and troubleshooting.

## Run

Use `dist\Namao-Setup-x64.exe` for a per-user installation. For a local development build, launch `dist\Namao\Namao.exe` and keep the whole folder together. Setup has a local Authenticode signature. Windows may report an unknown publisher. Read [the security guide](SECURITY.md) for fingerprint verification, signed updates, Microsoft Defender scanning, Windows AppContainer media processing and network policy.

## Optional browser integration

Enable the connection in Settings. Load the **browser** folder through Chrome’s Load unpacked command or the **zen/manifest.json** file as a temporary add-on in Zen. Zen requires reloading it after restart. Play a video on https://www.youtube.com to see automatic controls. For another HTTPS site, open the extension and choose **Always show here**. Approve just the displayed hostname. Use **Automatic sites** to revoke it or pause YouTube. Use the toolbar button or **Alt+Shift+V** for one-time access. Choose **−** to minimize, **×** to dismiss, or **Stop on this page** in the popup. The sole required website is https://www.youtube.com. The optional HTTPS wildcard permits requesting individual hosts. Only approved exact hostnames run automatically. Quality lookups contact YouTube. Direct downloads contact their hosts and redirects. Queue data is protected for the current Windows account. Downloaded files remain ordinary files.

## Private downloads

Use **Set up Zen** on the tray menu after restarting Zen. In Zen, open `about:addons` → **Extensions → Namao Download Manager → Run in Private Windows → Allow** to opt in. Chrome Incognito stays disabled. Use **Add private links** on the tray menu or **Ctrl+Shift+N** in Namao without a browser extension.

Private entries stay visible until removal or app exit. They are excluded from queue checkpoints, backup and the shared quality cache. Files remain, and a crash or locked file can leave partial data. Network services still see the requests.

## Build

See [BUILD.md](BUILD.md) for the full guide. On Windows x64 with PowerShell and a .NET SDK targeting .NET 10, run `.\build.ps1 -PackageOnly` from the source directory to build the installer. To also update the runnable folder, exit Namao and run `.\build.ps1`. The first build fetches missing dependencies. The source solution is named Rill.sln.
