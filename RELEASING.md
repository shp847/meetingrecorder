# Releasing Meeting Recorder

This guide is the repeatable release path for GitHub-based first installs and future updates.

## Goal

Publish the app installer assets plus any separate model assets you want users to download from the Models tab.

- `MeetingRecorderInstaller.msi`
- `MeetingRecorder-v<version>-win-x64.zip`
- `Install-LatestFromGitHub.cmd`
- `Install-LatestFromGitHub.ps1`
- optional `ggml-*.bin` model assets

The main installer ZIP preserves the manual install path.
The preferred self-service corporate path is now the per-user MSI:

- download `MeetingRecorderInstaller.msi`
- run it directly

The stable bootstrap command remains the backup path:

- download `Install-LatestFromGitHub.cmd`
- run it directly

If the companion PowerShell script is not next to it, the command downloads `Install-LatestFromGitHub.ps1` from the latest GitHub release automatically.
That PowerShell bootstrap then downloads the release ZIP and delegates actual install/apply work to the bundled `AppPlatform.Deployment.Cli` executable inside the extracted bundle.

That same command can be reused later for updates.

## Before You Build

1. Make sure the version in `Directory.Build.props` is correct.
2. Make sure the branding version in `src\MeetingRecorder.Core\Branding\AppBranding.cs` matches.
3. Put any GitHub-downloadable model assets you want to publish under `assets\models\asr`.

For a release that changes external-audio import, use
`docs\external-audio-import-acceptance-matrix.md` as the evidence ledger.
Build only from the intended clean commit. Package startup and installed import
journeys must run in an isolated non-user install with synthetic or legally
distributable media; do not stop an active user Meeting Recorder process or
place source paths, audio, transcripts, profiles, or credentials in release
evidence.

The output names are generated from the current repo version automatically. If the repo is at `0.2`, the main release ZIP becomes `MeetingRecorder-v0.2-win-x64.zip`.

## One-Command Release Build

Command:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Release.ps1
```

Defined in:

- `scripts\Build-Release.ps1`

What it does:

- runs the safe serial build/test flow through `scripts\Test-All.ps1`; each run cleans its own `%USERPROFILE%\.meeting-recorder-test` subdirectory, including long paths, without following reparse points. Later runs reclaim abandoned owned directories after one day.
- builds the installer assets through `scripts\Build-Installer.ps1`
- runs portable and installer restore and build steps with one MSBuild worker and node reuse disabled
- publishes the WPF shell as a loose self-contained apphost plus `MeetingRecorder.App.dll`, `.deps.json`, and `.runtimeconfig.json` when the release is self-contained, while leaving `AppPlatform.Deployment.Cli`, `MeetingRecorder.ProcessingWorker`, scripts, and `MeetingRecorder.product.json` as external bundle assets
- explicitly sets `UseAppHost=true` for every portable publish, so inherited build properties cannot silently omit required stable apphosts
- copies the full `MeetingRecorder.ProcessingWorker` publish output into the portable bundle, including `MeetingRecorder.Core.dll` plus the worker `.deps.json` and `.runtimeconfig.json`, so the worker can still publish queued sessions after install/update
- stages `AppPlatform.Deployment.Cli` into the portable bundle so the script wrappers and in-app updater can delegate install/apply work to one canonical executable
- emits `bundle-integrity.json` into the portable bundle so the shared deployment CLI can validate required files before promoting a bundle
- bundles the curated Standard transcription and Standard speaker-labeling seed assets into the main portable/MSI payload under `model-seed\...`
- publishes all four curated Whisper and speaker-labeling assets as separate stable GitHub release downloads
- fails fast if any curated model asset is still only a Git LFS pointer, so release packaging cannot silently republish placeholder pointer files
- creates:
  - the per-user installer MSI
  - the lightweight installer EXE
  - the main installer ZIP
  - the stable bootstrap command asset
  - the stable bootstrap PowerShell script asset
  - separate Higher Accuracy model assets copied from `assets\models\asr` and `assets\models\diarization`
- fails fast if the main ZIP is too large for GitHub Releases
- stamps the portable bundle with `release-source.json` so the packaged assets record the exact source commit and whether they were built from a dirty worktree

Packaging validation notes:

- the MSI should no longer emit the old `ARPINSTALLLOCATION` WiX warning during normal builds
- the MSI staging payload retains the launcher and dependency-check scripts; packaging verifies every required bundle file and launcher support file before harvesting
- `ICE91` is intentionally suppressed for harvested release builds because the MSI is authored as per-user-only and installs into user-profile directories by design
- the MSI now enables Windows Installer logging by default, so direct MSI troubleshooting should leave a verbose log under `%TEMP%`
- the MSI now allows refreshed same-version release assets to replace already-installed binaries, so a rebuilt `0.x` package can still overwrite an older apphost on reinstall
- background auto-install and passive pending-update retry should only run for true semantic-version upgrades; a republished same-version build must not immediately update itself again after an MSI relaunch, but an explicitly queued manual install may still apply once background processing becomes idle
- the Home screen should keep its lower quick-setting cards reachable at the default window size by hosting the recording dashboard in a dedicated scroll viewer
- the release build should stamp the MSI summary `Word Count` to `10` so the shipped per-user MSI advertises that normal installs do not require UAC elevation
- the MSI now skips the stock license-agreement page and goes straight from welcome to ready-to-install
- the MSI now uses the WiX finish dialog so users see an explicit completion screen instead of a silent exit
- the finish dialog includes a `Launch Meeting Recorder` checkbox for fresh installs, checked by default
- if the finish dialog launches the app during an install or update, it should launch `Launch-MeetingRecorder-AfterInstall.vbs` instead of the app exe directly so the app can consume a relaunch marker from `%LOCALAPPDATA%\MeetingRecorder`, request cooperative shutdown of the existing idle instance, and then start a fresh instance on the updated bits
- automatic updates should never force an installer shutdown while recording or transcript processing is active; manual updates may queue during background processing and offer an explicit override, but live recording remains a hard block
- manual stop for a long-running recording should offload recorder shutdown off the UI thread so the window stays responsive while audio capture drains and finalizes
- app shutdown should tolerate queued processing-worker resolution failures during close instead of surfacing a shutdown error and leaving a headless background process behind
- the final app close path should explicitly close header surfaces and call WPF application shutdown, not rely solely on the main-window close event
- automatic update handoff should request a full application shutdown rather than only closing the main window, so modeless settings/help surfaces cannot keep the process alive invisibly
- `App.OnExit` should not synchronously block on the activation or installer-shutdown monitor tasks, because a close/update handoff can otherwise leave a headless process stuck during exit
- script/bootstrap installers and updater helpers should write diagnostic logs under `%TEMP%\MeetingRecorderInstaller`, suppress raw PowerShell download progress, forward `--pause-on-error` into the deployment CLI, and pause on any failed CLI command path
- the updater apply path should not wait forever for the app to close; it should signal shutdown, escalate install-path release if needed, and then fail clearly if the process still will not exit
- avoid cross-process inspection and control APIs in all installer paths so endpoint tools do not flag the flow as restricted process-memory access
- silent in-app updates should not repair Desktop or Start Menu shortcuts during the CLI apply path unless that specific update flow explicitly requested shortcut changes, because shell shortcut COM traffic is more likely to trigger security prompts on managed Windows machines
- silent in-app updates may repair an existing pinned taskbar shortcut because that does not create a new shell surface; it only rewrites an already-pinned `Meeting Recorder.lnk` to the installed app executable and installed `MeetingRecorder.ico` when the old pin references the same install root or a missing stale target, and it must not repoint a healthy pin to an unrelated or temporary test install
- the CLI relaunch path should prefer starting `MeetingRecorder.App.exe` directly instead of shell-executing `Run-MeetingRecorder.cmd`, reducing Explorer-coupled relaunch behavior during silent updates while still keeping the launcher script available as a fallback
- app startup should repair a missing or malformed process `windir` before WPF creates the main window, so installer or CLI relaunches with incomplete inherited environment variables do not trip WPF font initialization
- unexpected dispatcher UI errors should close the app after logging, and launch activation should be acknowledged only after the existing instance surfaces a real main window, so a hidden primary instance cannot keep future launches stuck
- after promoting an updated bundle into the managed install root, the CLI should revalidate the installed `bundle-integrity.json` contract and roll back if required files disappear before launch
- v2 in-app updates should preserve installed stable apphosts (`MeetingRecorder.App.exe`, `AppPlatform.Deployment.Cli.exe`, and `MeetingRecorder.ProcessingWorker.exe`) and update the mutable DLLs, scripts, assets, and manifests around them, so routine updates do not rewrite unsigned EXE apphosts
- legacy single-file installs without the v2 `bundle-layout.json` marker should require a one-time MSI or bootstrapper reset before in-app updates resume
- update downloads and staging should use `%LOCALAPPDATA%\MeetingRecorder\updates`, not the user Downloads folder
- in-app update selection and pending-update retry must only accept the versioned `MeetingRecorder-v<version>-win-x64.zip` app bundle; model binaries, diarization bundles, MSI assets, bootstrap scripts, missing pending files, size mismatches, and corrupt ZIPs must fail before the app is asked to shut down
- keep non-MSI fallbacks thin; they should hand off into `Install-LatestFromGitHub.cmd/.ps1` and should not extract ZIPs, copy files into `%USERPROFILE%\MeetingRecorder`, launch the app, or create shortcuts themselves
- keep install messaging explicit about the split between app files in `%USERPROFILE%\MeetingRecorder` and writable runtime data in `%LOCALAPPDATA%\MeetingRecorder`
- the shared deployment CLI should reject bundles that fail `bundle-integrity.json` validation before it touches the managed install root
- the shared deployment CLI and managed-install repair path should treat the worker sidecar dependency set as required, not just `MeetingRecorder.ProcessingWorker.exe`
- the shared deployment CLI should persist install provenance for diagnostics under `%LOCALAPPDATA%\MeetingRecorder\install-provenance.json`
- the shared deployment CLI bundle must carry the `System.IO.Pipelines` runtime dependency that `System.Text.Json` loads during provenance save, or `install-bundle` can fail after staging with a runtime assembly-load error
- the shared deployment CLI should update an existing managed install in place and transactionally migrate legacy roots to `%USERPROFILE%\MeetingRecorder`
- Desktop and Start Menu launchers created by the shared deployment path should be normal `.lnk` shortcuts that target `Run-MeetingRecorder.cmd`, not raw visible `.cmd` files
- `Run-MeetingRecorder.cmd` should wait briefly for `MeetingRecorder.App.exe` to reappear before it shows the missing-apphost error, so short install/update handoff gaps do not look like a permanent broken install
- repo-local deploy is a developer-only shortcut for refreshing the managed install root; MSI install testing and in-app upgrade testing stay the canonical publish-validation paths
- the EXE shell should keep the backup CMD action enabled even after a handoff, because the command window can still fail after the EXE has already stepped aside
- `Install-LatestFromGitHub.cmd` should preserve the real exit code from the local `Install-LatestFromGitHub.ps1` handoff so a successful install does not print a stale generic failure prompt afterward
- `Run-MeetingRecorder.cmd` and `Check-Dependencies.ps1` should fail clearly and pause if `MeetingRecorder.App.exe` is missing, rather than attempting an invalid WPF DLL fallback
- self-contained WPF packaging should fail fast if the portable app publish no longer includes the loose apphost layout: `MeetingRecorder.App.exe`, `MeetingRecorder.App.dll`, `.deps.json`, `.runtimeconfig.json`, and `bundle-layout.json`
- Apps & Features can keep showing the MSI's original version after later CLI-driven updates, so smoke tests should confirm the in-app installed-version display rather than relying only on ARP

If you need a faster packaging-only run:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Release.ps1 -SkipTests
```

If you need a smaller ZIP for environments that already have the .NET 8 Desktop Runtime installed:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Installer.ps1 -FrameworkDependent
```

Size notes:

- the default release build is `self-contained`, so it bundles the .NET desktop runtime and now ships the WPF shell as a loose apphost plus managed payload files for safer routine in-app updates
- `-FrameworkDependent` produces a smaller app bundle, but target machines must already have the .NET 8 Desktop Runtime
- the portable publish step now copies the full worker publish output recursively into the bundle root, so the worker runtimes, `.deps.json`, `.runtimeconfig.json`, and `MeetingRecorder.Core.dll` stay aligned without a brittle whitelist or a nested `runtimes\runtimes` tree
- after a successful publish, duplicate files in `app-temp`, `cli-temp`, and `worker-temp` are removed only when a retained bundle or dependency copy matches by size and SHA-256; unmatched files and recovery material are kept. A later publish verifies leftovers first and stops for review if any remain. A publish lock prevents overlapping runs from cleaning each other's staging files.

If you want the build script to sync the generated assets straight to the current latest GitHub release, set `GITHUB_TOKEN` or `GH_TOKEN` first and then run:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Release.ps1 -UploadToGitHubLatestRelease
```

The GitHub upload path now refuses to publish if:

- the repo worktree is dirty
- the packaged assets were built from a dirty worktree
- the packaged assets were built from a different commit than the current repo `HEAD`

If you want to preview the upload decisions without changing GitHub, run:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Release.ps1 -DryRunGitHubUpload
```

## Upload Helper

If you already have fresh assets in `.artifacts\installer\win-x64`, the lighter-weight upload helper is:

```powershell
scripts\Upload-ReleaseAssets.cmd -DryRun
```

The upload helper now queues changed GitHub assets in parallel and prints coarse `Upload progress:` snapshots while larger files are in flight, instead of the very noisy per-chunk PowerShell web progress output.

`-PackageRoot` accepts an absolute path or a path relative to the repository. The helper rebuilds missing or stale assets only when the source is clean and both the selected package path and default publish output are absent. If either already exists, preserve it and build into fresh dedicated paths before uploading.

Large uploads now force infinite request and read/write timeouts inside the background upload workers, so the main release ZIP and MSI are not canceled by the default .NET web-request timeout on slower corporate links.

It also validates `release-source.json` before upload. If the current source state is dirty, it fails fast and reports that blocker before any stale-asset metadata warning. Existing package or publish output is preserved when a rebuild would otherwise be needed.

The command wrapper now normalizes its working directory before invoking `cmd.exe`/PowerShell, which avoids the Codex app `\\?\C:\...` current-directory issue.

If you want the helper to provide the GitHub token automatically, keep the token in a local ignored companion file instead of the tracked wrapper:

1. Copy `scripts\Upload-ReleaseAssets.local.cmd.example` to `scripts\Upload-ReleaseAssets.local.cmd`.
2. Replace the placeholder PAT inside the local copy.
3. Run `scripts\Upload-ReleaseAssets.cmd`.

Important:

- `scripts\Upload-ReleaseAssets.local.cmd` is ignored by git.
- the installer/release packaging flow does not ship `Upload-ReleaseAssets.cmd` or `Upload-ReleaseAssets.local.cmd`, so the local token bootstrap stays outside packaged artifacts.
- do not commit a real PAT into any tracked file.

By default it uploads only:

- `MeetingRecorder-v<version>-win-x64.zip`
- `Install-LatestFromGitHub.cmd`
- `Install-LatestFromGitHub.ps1`

To include the heavier Windows installer assets too, opt in explicitly:

```powershell
scripts\Upload-ReleaseAssets.cmd -Installers
```

If you want to tune concurrency for slower or more restricted networks:

```powershell
scripts\Upload-ReleaseAssets.cmd -Installers -MaxParallelUploads 2
```

## Optional Code Signing

For corporate environments, signing the installer EXE and PowerShell fallback scripts is strongly recommended.

Why it helps:

- improves SmartScreen trust prompts
- gives IT a publisher identity they can allow-list in AppLocker or WDAC
- helps signed PowerShell scripts run more cleanly under stricter execution policy

Important:

- signing helps, but it does not guarantee bypass of corporate controls
- some environments still require the publisher certificate to be explicitly trusted or allow-listed

The release scripts support signing with a certificate already installed in the Windows certificate store.

For the broader set of secure-corporate-environment deployment lessons that future apps should inherit from this stack, see `CORPORATE_ENVIRONMENT_LESSONS.md`.

Supported inputs:

- `MEETINGRECORDER_SIGNING_CERT_THUMBPRINT`
- `MEETINGRECORDER_SIGNING_CERT_STORE_PATH`
- `MEETINGRECORDER_SIGNING_TIMESTAMP_URL`

Defaults:

- store path defaults to `Cert:\CurrentUser\My`
- timestamp URL is optional but recommended

Example:

```powershell
$env:MEETINGRECORDER_SIGNING_CERT_THUMBPRINT = "YOUR_CERT_THUMBPRINT"
$env:MEETINGRECORDER_SIGNING_CERT_STORE_PATH = "Cert:\CurrentUser\My"
$env:MEETINGRECORDER_SIGNING_TIMESTAMP_URL = "http://timestamp.digicert.com"
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Release.ps1
```

You can also pass the same values as explicit parameters:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Release.ps1 `
  -CodeSigningCertificateThumbprint "YOUR_CERT_THUMBPRINT" `
  -CodeSigningCertificateStorePath "Cert:\CurrentUser\My" `
  -CodeSigningTimestampUrl "http://timestamp.digicert.com"
```

## Output Location

The release assets are written under:

- `.\.artifacts\installer\win-x64`

That output folder is cleaned on every build so only the current uploadable assets remain.
Keep `.artifacts` untracked in Git and distribute packaged assets through GitHub Releases instead of committing publish artifacts to the repo. Historical directories can contain recovery material or unique packages; do not assume they are safe to delete.
Root-level `ggml-*.bin` model assets are preserved between builds and only recopied locally when their size or timestamp changes.

When no output paths are specified, `Build-Release.ps1` uses a locked, uniquely owned compiler-output directory under `.artifacts\managed-builds`. After a successful release, it revisits unlocked owned directories and removes a bounded number of binary files only when their bytes match both the retained publish bundle and the release ZIP. The bundle integrity and release metadata must also match the ZIP. Unknown files, active builds, caller-selected output locations, historical artifact directories, and `.local-recovery` are not adopted. Interrupted builds are revisited on later successful releases; files that cannot be verified remain for review.

Expected outputs:

- `MeetingRecorderInstaller.msi`
- `MeetingRecorder-v<version>-win-x64.zip`
- `Install-LatestFromGitHub.cmd`
- `Install-LatestFromGitHub.ps1`
- optional `ggml-*.bin`

The portable ZIP now also carries:

- `MeetingRecorder.App.exe`
- `AppPlatform.Deployment.Cli.exe`
- `MeetingRecorder.ProcessingWorker.exe`
- `MeetingRecorder.ProcessingWorker.dll`
- `MeetingRecorder.ProcessingWorker.deps.json`
- `MeetingRecorder.ProcessingWorker.runtimeconfig.json`
- `MeetingRecorder.Core.dll`
- `MeetingRecorder.product.json`
- `bundle-integrity.json`

The WPF app host no longer requires these loose published files in the shipped self-contained bundle:

- `MeetingRecorder.App.dll`
- `MeetingRecorder.App.deps.json`
- `MeetingRecorder.App.runtimeconfig.json`

Important local verification note:

- `scripts\Publish-Portable.ps1`, `scripts\Build-Installer.ps1`, and `scripts\Build-Release.ps1` create fresh artifacts under `.artifacts` by default, but they do not replace the live app already installed under `%USERPROFILE%\MeetingRecorder`
- `Publish-Portable.ps1` and `Build-Installer.ps1 -PublishOutputRoot <path> -PackageRoot <path>` accept dedicated absolute artifact roots and reject a filesystem root or repository root. Use them only for a non-live directory backed by current endpoint-retention evidence; each build may clear its package/staging contents.
- `Build-Installer.ps1` also rejects output paths overlapping repository source or recovery folders, redirected ancestors, wildcard characters in output paths, overlapping package and publish roots, and unrecognized package entries or installer intermediates. It stops before cleanup and keeps those files for review. Recognized output names are still replaced during a build; the preflight is not proof that their contents are disposable, so use a dedicated package directory rather than storing personal files there.
- When an endpoint removes generated publish apphosts but existing stable apphosts are byte-identical to current intermediate build apphosts, explicit `-StableAppHostPath`, `-StableDeploymentCliAppHostPath`, and `-StableWorkerAppHostPath` values permit hash-verified local restores. They reject missing or mismatched sources and must never be treated as signing, security-policy bypass, or proof of an installed release.
- If the endpoint also removes the current intermediate apphost, pass `-TrustedStableAppHostManifestPath .\scripts\stable-apphosts.win-x64.json`. The fallback accepts only that source-controlled manifest, its exact `win-x64` project/file entry, and its pinned SHA-256. Update its hashes only after a separately verified generated-host build; an unknown executable still fails closed.
- if you want to refresh the canonical managed install root for local development after a rebuild, use the repo-local deploy shortcut:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Deploy-Local.ps1 -BuildFirst
```

- `scripts\Deploy-Local.ps1` delegates to `AppPlatform.Deployment.Cli install-bundle` with the `DirectCli` install channel; add `-NoLaunch`, `-NoDesktopShortcut`, `-NoStartMenuShortcut`, or `-InstallRoot <path>` for isolated local checks
- for release validation, use the published MSI, EXE bootstrapper, or release scripts so install and upgrade testing still exercises the shipped paths:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Installer.ps1
```

- then install the rebuilt artifacts through one of the supported paths:

```cmd
MeetingRecorderInstaller.msi
```

- `scripts\Deploy-Local.ps1` and `scripts\Deploy-Local.cmd` are available for developer-only local deploys, not as substitutes for MSI or in-app upgrade publish validation
- `Smoke-Test-Release.ps1` launches the built bundle and the MSI-installed app copy, waits 30 seconds for each, and fails on new `.NET Runtime`, `Application Error`, or `Windows Error Reporting` events that mention `MeetingRecorder.App.exe`

If you want the packaged startup smoke test before publishing, run:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Smoke-Test-Release.ps1 -Runtime win-x64
```

For continuity changes, run the package-parity gate before the startup smoke:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Test-Continuity-Release.ps1 -Runtime win-x64
```

It refuses to run while Meeting Recorder is open, rejects a packaged continuity
trace sidecar, runs the synthetic continuity journey against the exact portable
`MeetingRecorder.Core.dll`, and requires that DLL to match the installed bundle.
It does not authorize publication or prove a real user meeting outcome.

## Publish To GitHub

1. Go to the repo releases page:
   - `https://github.com/shp847/meetingrecorder/releases`
2. Draft a new release.
3. Create or select the tag `v<version>`.
4. Upload:
   - `MeetingRecorderInstaller.msi`
   - `MeetingRecorder-v<version>-win-x64.zip`
   - `Install-LatestFromGitHub.cmd`
   - `Install-LatestFromGitHub.ps1`
   - `ggml-small.en-q8_0.bin`
   - `meeting-recorder-diarization-bundle-accurate-win-x64.zip`
5. Publish the release.

Important:

- upload the built installer ZIP asset, not only GitHub's automatic source ZIP
- the bootstrap flow and in-app updater depend on the GitHub release having a real `MeetingRecorder-v<version>-win-x64.zip` app ZIP asset; separately published `ggml-*.bin` and diarization ZIP assets are for model setup only and must not be selected as app updates
- the built-in Standard and Higher Accuracy options only work as downloads when all four curated assets are uploaded as release assets
- the MSI/ZIP payload no longer bundles Standard model payloads, so a successful install may still resume transcription setup at first launch when downloads are blocked
- `Build-Release.ps1 -UploadToGitHubLatestRelease` can automate the upload step when a GitHub token is available
- `Upload-ReleaseAssets.cmd` is the lighter-weight helper for uploading current assets; it can build missing assets from clean source when the selected package path and default publish output do not already exist
- `Upload-ReleaseAssets.cmd` skips the EXE and MSI by default unless you pass `-Installers`

## Smoke Test After Publishing

1. Confirm the latest feed returns release JSON instead of `404`:
   - `https://api.github.com/repos/shp847/meetingrecorder/releases/latest`
2. Download `MeetingRecorderInstaller.msi`
3. Run `MeetingRecorderInstaller.msi`
4. Confirm the app installs into `%USERPROFILE%\MeetingRecorder`
5. Confirm the MSI skips the license agreement page, shows the first-install `Choose model options` page, and makes it clear that `Standard` is always installed from the package
6. Confirm the first-install dialog lets you choose `Standard` or `Standard + Higher Accuracy download` for both transcription and speaker labeling
7. Confirm the completion screen offers `Launch Meeting Recorder`
8. Confirm `Meeting Recorder.lnk` shortcuts appear for the current user in Start Menu and on Desktop, and that they launch successfully
9. Confirm published outputs default to `Documents\Meetings\Recordings` and `Documents\Meetings\Transcripts`
10. Confirm the app launches and the `Setup` page is usable
11. Confirm a no-network or blocked-download MSI install still lands with `Standard ready` for transcription and speaker labeling
12. Confirm an install where `Higher Accuracy` is selected falls back cleanly when the download fails and surfaces a retry message that points back to `Settings > Setup`
13. Confirm the app does not immediately offer the same GitHub release again on first launch after the MSI install
14. Confirm the `Setup` page offers `Use Standard`, `Use Higher Accuracy`, `Import approved file`, and open-folder diagnostics for both transcription and speaker labeling
15. Confirm only the Higher Accuracy assets are shown as GitHub-backed downloads
16. Confirm a later CLI/in-app update preserves the current transcription profile, speaker-labeling profile, and speaker-labeling run mode while restoring missing bundled Standard assets if needed
17. If DirectML is available on the test machine, confirm `Settings > General > Test GPU` succeeds, immediately saves GPU acceleration as enabled, and reports the last GPU test separately from the last speaker-labeling provider
18. With background processing active, open `Settings > Updates`, confirm the primary action changes to `Queue Install When Idle`, and confirm clicking it downloads the ZIP immediately instead of waiting for the queue to drain first
19. Let background processing finish and confirm the queued in-app install starts automatically without requiring another manual click
20. Repeat the same scenario and confirm the queued state exposes `Install Now Anyway`, then confirm that override interrupts background processing and proceeds with the installer handoff
21. Start a live recording and confirm the in-app installer path still refuses to proceed even if an update ZIP is already downloaded
22. Confirm a republished same-version build still does not auto-install on its own without an explicit user queue request
23. Download `Install-LatestFromGitHub.cmd` and confirm the fallback path still works when the MSI is not used
24. Uninstall `Meeting Recorder` from Windows `Installed apps` / `Apps & features`
25. Confirm `%USERPROFILE%\MeetingRecorder` and the user-scope shortcuts are removed
26. Confirm `%LOCALAPPDATA%\MeetingRecorder` plus `Documents\Meetings\Recordings`, `Documents\Meetings\Transcripts`, and `Documents\Meetings\Archive` are preserved
27. Run `MeetingRecorderInstaller.msi` again as a fresh install
28. Confirm the app comes back with the preserved user data still available

## User-Facing Install Story

Once a release is published, the recommended user path is:

1. Download `MeetingRecorderInstaller.msi` from GitHub Releases
2. Run it directly
3. On the first-install `Choose model options` page, keep `Standard` for the most reliable setup or add `Higher Accuracy` when downloads are allowed on that machine
4. On the MSI completion screen, leave `Launch Meeting Recorder` checked if you want to open the app immediately

Backup path:

1. Download `Install-LatestFromGitHub.cmd`
2. Run it directly

Later updates can reuse the MSI or script bootstrap paths, with the script bootstrap still available as the lowest-friction fallback.
Existing installs keep their saved config values on update.
An MSI uninstall is also data-preserving by design: it removes the managed app files and current-user shortcuts, while leaving `%LOCALAPPDATA%\MeetingRecorder` and the published meetings folders in place for a later fresh install.
