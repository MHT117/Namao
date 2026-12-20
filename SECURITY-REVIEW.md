# Namao 0.7.1 security review

A separate AI agent reviewed the local source for 0.7.0 in a read-only role. It received the project scope separately, reported eight findings and checked the changes twice. The implementing agent made the fixes, ran the tests and packaged the Windows x64 build. No third-party scanner, signing service, public repository or extension store received project files for this review. The reviewer did not use browser profiles, user queues, saved downloads or the private signing key.

This report documents a second AI assessment within the same development environment. No independent human auditor or certification body has evaluated this release. The tests use local fixtures. The desktop may contact the service a user selects during normal use.

## Release identification

| Item | SHA-256 |
| --- | --- |
| Signed installer | `5614F5498580F841423A3A4B9B3B7920E9C8768B67C884D18ED30DF3D6133C2D` |
| Public certificate | `260C92DFB8E7EB30717D718A82171C8C427CCDB8DEDD213CE5E4BCF69E0263D3` |
| Signed inventory, Namao.files | `E744845247D60E7BC4E6E565B1ACE5429C1658797A7F2CE1B082F485B7925DED` |

The release uses the existing personal Windows signing identity. On a second machine the certificate can appear as an unknown publisher. Verify the fingerprint from a separately trusted copy of the project and run `.\Verify-Namao.ps1` against the three release files. The private key stays in the Windows key store. No trusted root or security settings were added.

## Findings and fixes

The ratings below are the agent's initial assessment. A fix means the relevant code changed and the indicated checks ran. The assessment cannot establish that similar issues are absent elsewhere.

| Severity | Finding | Change and evidence |
| --- | --- | --- |
| High | A checksum next to setup was enough for the test harness to run an installer. | `test-setup.ps1` now holds a file read lock and uses `Verify-Namao.ps1` before each launch. The verifier checks the pinned certificate, signed metadata, validity window, length and SHA-256. A negative fixture tests rejection with a matching replacement checksum. |
| High | Media helpers could return unrelated files matching a broad name pattern. | `MediaBox.Exchange` uses an exact list of selected track names and a single selected output. The host creates a new file, copies the primary stream and flushes it. Tests cover unrelated files, extra streams, failed work and two real AppContainers. |
| Medium | The automatic installer could replace a newer release despite checks by the app. | `setup.nsi` checks installed version and required components on entry and before the switch. A new staging directory is required. Tests exercise equal versions, incomplete targets, a competing installer, replacement and backup verification. |
| Medium | Video captures could use unsafe file extensions. | The direct, HLS and YouTube paths restrict output to video filenames. The final publication check is shared. Tests cover unsafe names, misleading server names and extensionless content. Ordinary file downloads still support non-video files. |
| Medium | A verified installer could outlive an update source or preference change. | `SecurityUpdates` cancels stale work and ties readiness to the source, update preference, expiration and signed metadata that matched the scanned installer. Exit revalidates the staged files before execution. Tests cover changed sources, tampering, opt-out, expiry and scoped cleanup. |
| Medium | Resuming by date or a reused identifier could mix resources. Saved progress could exceed flushed data. | `Transfer` binds ranges to the final URL digest, strong ETag, length and layout. A range redirect forces a fresh transfer. `Part` separates live and durable offsets. Tests cover redirects, the same ETag on different targets, date-only servers, pause, restart and serialization. |
| Medium | Partial native host registration could be left behind or affect another copy. | `BrowserHost` checks both the registry path value and the bridge in the manifest. It can disconnect a partial set and roll back a failed connection. The test uses real temporary manifest files and a simulated registry with an injected write failure. |
| Low | Malformed native messages could combine incompatible modes. | `Protocol.cs` validates URL fields, counts, private mode, video options, quality identifiers and canonical YouTube requests. Tests include rejected malformed requests and valid private and legacy requests. |

On follow-up the reviewer found three more cases. An incomplete automatic upgrade could fall back to direct extraction, expired pending updates could stop future checks and abandoned installers could accumulate, and a failed browser connection could leave two unused manifests. The fixes keep upgrades on the staging path, invalidate expired work, discard only known unlaunched cache files and remove unused manifests still owned by this copy. The reviewer then checked these changes and reported no remaining blocker within the reviewed patches.

The implementation also expanded inventory checks to the signed runtime language directories and rejects reparse points in signed paths. The build can use a local-only NuGet configuration for repeatable offline verification with cached inputs.

## Local test results

| Check | Outcome |
| --- | --- |
| .NET Release build with `AnalysisModeSecurity=All` | Zero warnings and zero errors. The build used the local package cache. |
| Core | 79 checks passed with synthetic transfers, Windows data protection and simulated scan outcomes. A failed scan prevented publication. |
| Desktop | WPF smoke tests passed, including native message validation, registration failure, foreign ownership and disconnect, private mode, queue and settings. |
| Browser | Local Chrome and Zen worker fixtures and the permission popup passed. Only `https://www.youtube.com/*` is required by default. No additional site or private browsing permissions were granted. |
| Windows AppContainer | FFmpeg, FFprobe, Deno and yt-dlp version checks passed. FFmpeg generated sample media locally. A second AppContainer read the restored continuation using FFprobe. |
| Package | All 510 payload entries matched after extraction. Both browser manifests, the generated uninstaller, signed inventory and publisher checks passed. A different binary signed by the same publisher plus a matching replacement checksum failed verification against the signed setup announcement. |
| Automatic update | The signed metadata tests rejected older or identical versions and modified metadata. Setup refused the current version and a target missing the bridge. A simultaneous update was rejected while a signed 0.7.0 fixture was locked. The authorized installer replaced the complete test copy, verified all new files and preserved a verifiable backup. |
| Tamper detection | An extracted bridge rejected an empty message, then blocked startup after a change to a test stylesheet. Restoring that file restored normal validation. The release verifier rejected a modified component. |
| Windows executable headers | DUMPBIN reported dynamic base and NX on setup, the desktop, the bridge, Deno, FFmpeg and FFprobe. The desktop and bridge also advertised high entropy and Control Flow Guard. The three inspected helper binaries advertised high entropy and lacked the Control Flow Guard flag. Setup lacked both flags. Header inspection does not demonstrate runtime enforcement. |

## Boundaries and remaining work

- The AI review used this workspace within the Codex session. It did not establish that model inference runs on this computer. No external audit service received the source. The local-only test selection excluded live video services, remote advisory feeds, a hosted upgrade, and a fresh Defender custom scan. Windows security services retain their own configured policies, including any cloud submission.
- The AppContainer tests exercise isolation startup and controlled data transfer. An internet-capable helper can contact public sites and use resources available to its container. No independent audit of the bundled third-party binaries, Windows, NSIS or the .NET runtime was performed.
- The updater still depends on a trusted local inbox or a configured HTTPS source, a valid signing identity and a newer release supplied by the maintainer. It does not fetch tool updates independently. A compromised user account, signing environment or verifier can defeat the local safeguards.
- Direct transfers lacking a strong ETag or a consistent final address may restart. Previously saved video fragments may need to be downloaded again. Browser-native saves follow the browser’s security path.
- Exercise abrupt power loss, low disk space, changing Windows permissions, different Defender policies and a real browser registration failure in a dedicated Windows test environment before wider deployment. A human assessor with separate tools would add independent assurance.

See [BUILD.md](BUILD.md) for offline build and setup checks and [SECURITY.md](SECURITY.md) for deployment guidance.
