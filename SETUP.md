# Meeting Recorder Setup

This guide explains how to run the current app, set up the Whisper model, validate the pipeline, and recover from failed transcription runs.

Legal notice: You are responsible to comply with all applicable recording, privacy, employment, and consent laws and workplace policies in your location. Tell participants when they are being recorded and obtain consent where required. This app is not legal advice.

## 1. Recommended Deployment

For most Windows installs, the recommended path is now the per-user MSI installer.

Recommended user flow:

- download `MeetingRecorderInstaller.msi`
- run it directly

That installer path:

- installs the app into `%USERPROFILE%\MeetingRecorder`
- keeps writable runtime data such as config, logs, models, work files, and install provenance under `%LOCALAPPDATA%\MeetingRecorder`
- tries the recommended Standard transcription and Standard speaker-labeling downloads into `%LOCALAPPDATA%\MeetingRecorder\models` during install
- shows a first-install `Choose model options` page where users can keep `Standard` or also ask setup to try one optional `Higher Accuracy` download for transcription and speaker labeling
- explains the tradeoff clearly: `Higher Accuracy` can improve transcript or speaker-label quality, but it uses a larger download and may lead to slower processing than the included `Standard` option
- keeps the install successful even if setup downloads are blocked, then tells the user to resume setup from `Settings > Setup`
- creates user-scope `.lnk` Start Menu and Desktop shortcuts that point to the safe launcher under `%USERPROFILE%\MeetingRecorder`
- repairs an existing pinned taskbar shortcut, if one already exists, so it points at the installed app executable and the installed `MeetingRecorder.ico` instead of a stale Windows Installer icon-cache path
- skips the stock license-agreement page so the install flow stays short
- shows a final completion screen so users can confirm the install succeeded
- offers a `Launch Meeting Recorder` checkbox on that final screen for first launch, checked by default
- uses an installed restart-aware launcher for that finish-screen action, so if Meeting Recorder is already open and idle the MSI can ask the running instance to close and then relaunch the updated app instead of only sending a second-launch activation request
- keeps writable runtime data outside the installed app files
- is built as a per-user MSI and the release pipeline stamps its MSI summary metadata for no-elevation installs, so normal installs should not require a UAC elevation prompt
- enables verbose Windows Installer logging in `%TEMP%` for direct MSI troubleshooting
- is the preferred release asset in the current build and release flow
- keeps shell integration limited to the current user rather than requiring per-machine shortcuts

If MSI is blocked, the fallback path is still available:

- `Install-LatestFromGitHub.cmd`
- `Install-LatestFromGitHub.ps1`

If `Install-LatestFromGitHub.ps1` is not already next to the command file, the command downloads that script from the latest GitHub release automatically. When the script is run from a packaged local installer folder and a sibling `MeetingRecorder-*.zip` is present, it now installs that local package instead of redownloading the remote release.

If you already have a downloaded release ZIP, you can still use the manual path:

- extract `MeetingRecorder-v<version>-win-x64.zip`
- run `Install-MeetingRecorder.cmd`

By default, the installers preserve existing user data on update so recordings, transcripts, logs, models, and config are not wiped. The thin script/bootstrap wrappers now delegate install and update execution to the bundled `AppPlatform.Deployment.Cli` helper instead of mutating app config themselves.
The portable bundle now ships with `bundle-integrity.json`, and the shared deployment CLI validates that manifest before it touches the managed install root.
The shared deployment engine also persists install provenance for diagnostics under `%LOCALAPPDATA%\MeetingRecorder\install-provenance.json`, including the last installed-on timestamp plus any trusted installed package published-at and asset size used by the in-app updater. MSI post-install provisioning now recreates that file when it is missing, and the app still keeps the startup repair as a safety net for older managed installs. If a fresh install still reaches the app without package metadata, the first successful `UpToDate` GitHub check now backfills the installed package published-at and asset size into `install-provenance.json` so the `Settings > Files & Updates` view and same-version comparison logic can recover durably instead of keeping those fields unknown.
The MSI uninstall path also preserves user data by design. Removing `Meeting Recorder` from Windows only removes the managed app files under `%USERPROFILE%\MeetingRecorder` plus the current-user shortcuts. It does not remove `%LOCALAPPDATA%\MeetingRecorder`, `Documents\Meetings\Recordings`, `Documents\Meetings\Transcripts`, or `Documents\Meetings\Archive`, so a fresh install can pick up your existing settings, models, logs, and published meeting outputs.
Published recordings are stored in the configured recordings folder. The work folder under `%LOCALAPPDATA%\MeetingRecorder\work` holds capture chunks and processing files used for recovery. Smart cleanup evaluates redundant work during idle maintenance and removes audio only when its safety checks pass.

Capture merges use a temporary workspace. If a merge fails or is canceled, the app removes its temporary files and keeps the original capture chunks and any earlier merged recording for recovery. A successful merge replaces the prior output only after the new WAV is complete.

Oversized captures are processed in ordered WAV parts of up to 30 minutes. The meeting appears once in the library and transcript timestamps use one timeline. **Open Audio** opens the playlist, and the meeting detail view can open the folder with individual parts. Any gaps found during recovery are listed in the transcript. Split processing currently publishes without automatic speaker labels or a summary and keeps the original audio until it qualifies for cleanup.

When Smart cleanup is enabled, idle maintenance reviews existing and new sessions in small batches and resumes its rotation after the app restarts. It protects transcripts, transcript metadata, and the files used to show the meeting in the library. A split recording with complete coverage and a matching publication receipt can release redundant source WAVs once retained audio and transcript files verify. A split recording with gaps or conflicting recovery metadata keeps its source and playback audio. Verification of large files runs in rate-limited, interruptible slices and skips files marked for cloud recall or identified as partially local cloud placeholders. When verified work audio needs multiple cleanup batches, the app defers its OneDrive eviction request until those batches finish.

Meeting Recorder can read transcript files that OneDrive has fully stored locally, including pinned cloud placeholders. Files that need cloud recall are not downloaded by background transcript checks.

While Meeting Recorder is running, Smart Cleanup evaluates recordings during idle maintenance. For compatible OneDrive playback files, the app requests local eviction 30 days after transcript verification. After 120 days, it requests cloud deletion by removing the local OneDrive file. OneDrive processes these changes separately; the app cannot confirm when the cloud copy is deleted. Files explicitly pinned in OneDrive, archives outside the active recordings folder, and recordings outside the configured OneDrive roots are excluded. Create an empty `keep-audio` file next to a session's `manifest.json` to exempt the entire session. Existing sessions are evaluated in normal maintenance. Meetings without work manifests are tracked separately under the work folder without adding a second meeting. Their retention clock starts at the first successful verification. A detected replacement starts a fresh clock. Multipart recordings require matching part metadata, and all parts must be eligible before expiry starts; interrupted expiry resumes in a later idle pass.

When the recordings drive has less than 48 GiB free, idle maintenance may request local eviction earlier for a meeting and playback files that are at least 30 days old. It verifies the transcript and OneDrive sync first. The cloud deletion clock still starts at transcript verification and remains 120 days. While the work drive is below 48 GiB, idle maintenance runs more often and checks more sessions per bounded pass so existing recordings are revisited sooner. On entering pressure, it can return to the start of its priority order at most once per day before continuing the rotation. It checks locally available larger playback files first, then rotates through the rest; size is an estimate, and transcript and sync checks still decide eligibility. The app log reports aggregate retention checks, cloud decisions, and errors so stalled maintenance can be diagnosed. It includes counts of OneDrive outcome codes and one file size and filesystem identifier, without meeting names or paths.

If an imported recording's expected OneDrive source path is not present on this PC, idle maintenance can preserve a locally available transcript snapshot under `Unverified recovery snapshots` in the configured transcripts folder. Each Markdown file identifies the import work folder and the recorded source name; the adjacent JSON file retains the original snapshot. The source association and transcript completeness are unverified. These files are kept out of the meeting catalog and cannot authorize audio deletion. Existing files are preserved. Backups pause when their combined logical size would exceed 512 MiB or the output drive has less than 5 GiB free; the work audio and snapshot remain protected. OneDrive synchronization is separate and may still be pending.

Idle maintenance also checks up to two eligible imported work copies per pass, each up to 128 MiB. It compares each copy with its synced retained recording and verifies the linked transcript and both sessions' holds. If their bytes differ, the app may retain a lossless difference when it saves at least 20%; it verifies an exact reconstruction before removing the work copy. Difference preparation pauses if the work drive's 20 GiB recovery reserve is threatened. A pending recovery holds its source against cloud expiry; a recovery needing review is retried and retains audio for the 60-day review period. After source expiry, an extra restored copy and its difference can be removed only after their receipts and transcripts are verified. Existing imports are revisited through normal maintenance; protected or unverifiable files stay in place.

Below 5 GiB free on the work drive, new capture waits for space. Maintenance may reclaim the app-owned WAVs for an explicitly terminal transcript failure after 60 days. It preserves active, queued, retryable, and ambiguous sessions, along with the failed meeting record. When terminal status or the failure date cannot be verified, the source remains available for review.

User-facing installer and updater rule:

- write a persistent diagnostic log under `%TEMP%\MeetingRecorderInstaller`
- suppress raw PowerShell web-transfer progress noise so the console focuses on installer status
- forward `--pause-on-error` into the deployment CLI so the final child console also stays open on any failed CLI command, not only thrown exceptions
- pause on error so users can read the failure and note the diagnostic log path
- do not wait forever on app shutdown during update apply; if the running app does not exit promptly, the updater should escalate the release sequence and then fail with a clear message instead of hanging indefinitely
- do not enumerate, close, or kill Meeting Recorder processes from installer flows; the installer should only request cooperative shutdown and then rely on normal file replacement or a clear retry message
- all actual install and update writes flow through `AppPlatform.Deployment.Cli`
- the MSI post-finalize `provision-models` handoff now stays on the compact alias form and the deployment CLI now parses those advertised aliases correctly, including `highAccuracy` for the Higher Accuracy options, so first-install provisioning cannot fail on an option-name mismatch or custom-action target overflow
- that MSI handoff now also passes the install root as `INSTALLFOLDER.` instead of a raw quoted trailing-backslash directory, so Windows command-line parsing cannot break the custom-action launch with `0x80070002`
- that MSI handoff now runs after `InstallFinalize` and is best-effort, so a provisioning launch or download failure no longer aborts the installer itself
- the MSI progress page uses plain-language action text for application file copy, registration, and shortcut creation so users do not see raw Windows Installer field placeholders such as `File: [1], Directory: [9], Size: [6]`
- if bundle validation fails, the shared deployment CLI should abort before touching `%USERPROFILE%\MeetingRecorder` and log the exact missing or mismatched file
- pinned taskbar repair is limited to an existing `Meeting Recorder.lnk` whose target is missing or already belongs to the current install root, so installer/update tests cannot repoint a healthy user pin to a temporary install folder
- app startup repairs a missing or malformed process `windir` before WPF creates the main window, so installer/update relaunches cannot fail inside WPF font initialization when the inherited environment is incomplete
- unexpected dispatcher UI errors close Meeting Recorder after logging instead of leaving a hidden primary instance that blocks future launches
- second launches are acknowledged only after the existing instance has surfaced a real main window; if no window can be surfaced, the hidden primary instance shuts down so the new launch can take over

For newer managed installs:

- published meeting audio defaults to `Documents\Meetings\Recordings`
- published transcripts default to `Documents\Meetings\Transcripts`
- transcript `.json` and `.ready` sidecars default to `Documents\Meetings\Transcripts\json`
- archived cleanup items default to `Documents\Meetings\Archive`
- config, logs, work artifacts, and models stay outside the installed app files

The app can also migrate older portable data forward on first launch when needed.

If you prefer not to install, the extract-and-run portable folder still works. In that case, run:

- `Run-MeetingRecorder.cmd`

The default portable bundle is `self-contained`, so most laptops do not need a separate .NET Desktop Runtime install.
That default self-contained bundle now publishes the WPF shell as a loose apphost plus `MeetingRecorder.App.dll`, `.deps.json`, and `.runtimeconfig.json`, while `AppPlatform.Deployment.Cli`, the full `MeetingRecorder.ProcessingWorker` publish output, scripts, and `MeetingRecorder.product.json` remain as external bundle files.

If you are rebuilding from source locally, note the difference between artifacts and the live installed app:

- `.artifacts\publish\win-x64\MeetingRecorder` is only the freshly published bundle output
- `%USERPROFILE%\MeetingRecorder` is the canonical managed install root that the Start Menu and live app should use; legacy roots migrate transactionally after validation
- `scripts\Deploy-Local.ps1 -BuildFirst` can refresh the managed install root for local development by publishing the portable bundle and delegating to `AppPlatform.Deployment.Cli install-bundle`; use the MSI install path or release bootstrap scripts for publish validation

## Retired summary generation

Meeting Recorder no longer offers LLM summary generation or provider setup. Existing summary content remains in saved transcript files and is carried forward when transcript sidecars are republished.

## 2. Data Layout

### Managed installs

For newer managed installs, the default writable layout is split between published outputs and app-managed runtime data.

Stopping a long recording can still take time while the capture devices and chunk writers finish closing, but the app should remain responsive instead of appearing frozen. Auto-started sessions now show a visible `Home` countdown before timeout and switch into `Auto-stopping` immediately when the timeout expires, while attendee enrichment continues in the background queue.

Published outputs:

- `%USERPROFILE%\Documents\Meetings\Recordings`
- `%USERPROFILE%\Documents\Meetings\Transcripts`
- `%USERPROFILE%\Documents\Meetings\Transcripts\json`
- `%USERPROFILE%\Documents\Meetings\Archive`

App-managed runtime data:

- `%LOCALAPPDATA%\MeetingRecorder\config`
- `%LOCALAPPDATA%\MeetingRecorder\logs`
- `%LOCALAPPDATA%\MeetingRecorder\work`
- `%LOCALAPPDATA%\MeetingRecorder\models`

Before a new recording starts, Meeting Recorder checks that the work-drive root has at least `1 GB` free. If the drive is below that floor, recording does not start and the app shows a disk-space message instead of opening partial audio chunks.

### Portable mode

In portable mode, the app keeps its data under the app folder.

For a raw extract-and-run folder, the layout exists under that extracted app folder:

- `<AppFolder>\data\config`
- `<AppFolder>\data\logs`
- `<AppFolder>\data\audio`
- `<AppFolder>\data\transcripts`
- `<AppFolder>\data\transcripts\json`
- `<AppFolder>\data\work`
- `<AppFolder>\data\models`

The portable behavior is activated by the `portable.mode` marker file shipped with the bundle.
The `bundle-mode.txt` file records whether the bundle is `self-contained` or `framework-dependent`.

The portable bundle also includes:

- `Check-Dependencies.ps1`
- `Install-Dependencies.cmd`
- `Install-Dependencies.ps1`
- `SETUP.md`

## 3. First Launch Checklist

1. Install with `MeetingRecorderInstaller.msi`, `Install-LatestFromGitHub.cmd`, `Install-MeetingRecorder.cmd`, or run `Run-MeetingRecorder.cmd` from the portable folder.
2. If the dependency checker reports a missing runtime, run `Install-Dependencies.cmd`.
3. Open `Settings` from the header and review `Setup`.
4. In `Settings > Setup > Transcription`, choose `Use recommended` for the supported local Standard model. It shows approved-download progress and size, can be canceled, and changes only transcription. It does not enable microphone capture, meeting detection, hosted services, external providers, or speaker labeling.
5. If the installer reported that a download did not finish, open `Settings > Setup` after launch. Recording stays blocked until transcription is ready, while speaker labeling can stay optional.
6. If you plan to rely on Teams auto-detection, open `Settings > Setup > Teams integration`, choose the preferred mode, and run the Teams probe. Normal status reports only `Local detector active`, `Official integration available`, `Limited`, or `Blocked`; baseline, failure reason, and probe metadata remain under `Advanced probe diagnostics`.
7. Confirm `Speaker labeling` shows either `Standard ready`, `Higher Accuracy ready`, `Deferred`, or your preferred custom import state if you plan to use diarization.
8. Keep `When to run speaker labeling` on `Deferred` for the safest managed-laptop behavior. If you explicitly want new transcripts to include labels automatically, set it to `Throttled` or `Inline`; choosing or importing a speaker-labeling bundle no longer auto-promotes `Deferred`.
9. If the output folders are not acceptable, review `Settings > Files & Updates`.
10. If you need a custom approved model or bundle instead of the curated profiles, use `Import approved file` from `Settings > Setup`.
11. Record a short manual test.

If no Whisper model is installed yet, the app can still launch normally. The packaged launcher now keeps that as an in-app setup reminder instead of printing a startup console warning on every launch.

The dependency checker currently verifies:

- the app launcher expects `MeetingRecorder.App.exe` to be present in the managed install root
- the transcription worker payload includes `MeetingRecorder.ProcessingWorker.exe`, `MeetingRecorder.ProcessingWorker.dll`, `MeetingRecorder.ProcessingWorker.deps.json`, `MeetingRecorder.ProcessingWorker.runtimeconfig.json`, and `MeetingRecorder.Core.dll`
- the .NET 8 Desktop Runtime is installed when the bundle is framework-dependent
- whether a configured local Whisper model is present

## 3.1 In-App Navigation

The app now keeps the main workflow in two primary destinations inside one visible segmented top navigation strip:

- `Home` for the current recording console: separate `Title`, `Client / project`, and `Key attendees` fields, detected-audio and capture status, live audio graph, start/stop controls, a single `Next Best Action` well, and quick settings for microphone capture and auto-detection
- `Meetings` for the recent-and-published meetings library, visible search, intent presets, queue status, cleanup review, artifact shortcuts, and `Open Details` for single-meeting transcript review and maintenance
Capability setup now lives in `Settings > Setup` when you need to make transcription or optional speaker labeling ready. The default setup path is `Use recommended`: it downloads only local Standard transcription and leaves microphone capture, detection, hosted services, external providers, and speaker labeling unchanged. `Use Higher Accuracy` and `Import approved file` are explicit alternatives; `Skip for now` leaves optional speaker labeling off without blocking transcription. `Speaker labeling` now also includes a direct `When to run speaker labeling` selector so you can move between `Deferred`, `Throttled`, and `Inline` without leaving Setup. Recording and auto-detect stay blocked until transcription is ready.
When you open `Meetings`, the list starts with all meetings, newest first, and an empty search. Use `Processing` or `Needs attention` to narrow it, and `View options` for saved custom grouping and sorting. Selecting a scope or changing search clears rows that leave scope, so hidden rows cannot remain selected for bulk actions. The app fills in cleanup suggestions and recent Outlook attendee backfill in the background. Repeated opens reuse cached no-match results for unchanged historical meetings so large libraries stay responsive.

Each row shows its artifact or processing status. Scheduled automatic retries remain under `Processing`; exhausted retries and work requiring a person appear under `Needs attention`. Open activity and review for queue details, cleanup suggestions, imports, and recovery. A dismissed low-risk recommendation is stored only by its fingerprint, rule version, and time; it returns when the underlying recommendation changes or the dismissal expires, and cannot hide failed transcript recovery.

The Meetings context menu groups actions by outcome: `Open`, `Fix`, `Organize`, `Processing`, and `Danger Zone`. Multi-meeting commands are separate under `Selected meetings`; their labels and tooltips state how many of the selected meetings are eligible and name the first blocked condition before any command runs. Archive remains recoverable and distinct from cleanup review. Permanent delete stays isolated and requires the existing typed `DELETE` confirmation.

`Open Details` opens a transcript-first workspace. Consecutive passages from the same identified speaker appear as one paragraph, with the block's start time. Select words to see their original passage times, choose `Correct selected speaker`, then choose or enter a speaker and apply the selection. The selection can cross original passages in that block; `Undo speaker correction` restores the whole change. Search shows complete matching blocks and highlights matching text. Split parts keep their source timing. A generic unassigned label cannot rename unrelated speakers, but selected text can be corrected when its passages have stable segment IDs. Undo later corrections before undoing a split.

Select an identified speaker label, enter a name, and save to rename that speaker throughout the meeting. While the detail window remains open, `Undo name change` restores the previous meeting name; it does not remove learned samples from local Voice Profiles. `Meeting tools` contains Speaker Review, suggestions, evidence, merge, and maintenance. Evidence clips remain local and are blocked during recording or another meeting action. Background refresh preserves open edits and asks you to finish them before reloading changed data.
Recent sessions that have stopped recording but are still finalizing, queued, processing, or failed in the work queue now stay visible in `Meetings` even if their publish artifacts have not landed yet.
Imported recordings start from `Meetings > Add Audio Files`, drag/drop onto the `Meetings` surface, or the separate opt-in Import Inbox. The review tray shows inferred title, local start time, duration, method, status, source retention, and next step before anything is queued. `Queue Valid` snapshots ready rows; `Retry Selected` rechecks a retryable row; `Skip Duplicate` and `Remove Selected` only remove a row from review; `Open Inbox` and Setup routes do not apply settings. A listed extension is not a promise: local preflight must decode and normalize the file with the same preparation stack used by queued work. Locked/changing files wait, while empty/short/unreadable files explain recovery without changing the source. When transcription setup is missing or invalid, Queue Valid stores the verified work copy as paused; complete Setup and choose `Resume Blocked Imports` to begin it. That action is explicit, and speaker-label assets remain optional for transcript publishing. At worker admission, Meeting Recorder rechecks the staged work copy against its local receipt and never reads the original file; a changed or unavailable staged copy stays recoverable instead of silently substituting the source. The processed output retains the edited date/title with a stable per-session suffix, so two imports with the same display name remain distinct. You can adjust the title, time, and optional project there, and the original source file stays in place by default. The configured recordings folder is output-only and never scanned as an import source.

The import review notice states that copying is local, originals stay in place,
and you remain responsible for recording consent. Screen-reader names describe
the import actions and selected row, and keyboard focus moves to newly added
review rows. Full local paths are not shown in review status or published
import provenance.

For batch drops, use `Settings > Files & Updates > Import Inbox`. It is off until you save the explicit opt-in. The app scans only supported audio placed directly in that folder, copies queued work into managed storage, and keeps the original Inbox file by default. Terminal codec/decode/empty/short failures stay suppressed for that unchanged local observation; locked, changing, missing, offline, and storage-like blocks retry with a bounded delay. The separate Archive checkbox applies only to receipt-backed Inbox files after their queued work copy commits; the Error checkbox applies only to terminally unreadable receipt-backed Inbox files. If either move cannot finish, the source remains in place for a later retry. Do not use the published recordings or transcripts folders as a raw-audio Inbox.
If the app restarts after a crash while a live recording manifest is still open or only captured the first chunk paths, startup now rediscovers recoverable raw chunks from the session folder, seals stale raw-chunk sessions, requeues them, and keeps them visible for normal processing instead of leaving the meeting hidden or truncated in the work folder.
When the backlog includes repaired sessions that already finished transcription, startup now resumes those publish-ready items before fresh untouched queue work so the visible queue can shrink faster after a crash backlog.

Secondary maintenance and support actions live in the header:

- `Settings` for Setup, General, Files, Updates, and Advanced, surfaced through a dedicated section button strip so labels stay readable at the default window size
- `Help` for About details, setup/help links, logs/data folder shortcuts, and release notes entry points

`Settings > Advanced` separates what the app may process from how much of the PC it may use:

- `What gets processed`
  - `Backlog acceleration profile` controls only future staged-worker admission. `Normal` (the default for new installs) keeps one worker; `Transcript-only drain` publishes transcripts first; `Overnight acceleration`, `Idle-capacity acceleration`, and `Overnight + idle capacity` opt into their named bounded policies. Existing installs retain their prior combined behavior once, rather than being silently slowed.
  - `Initial processing strategy` is either `Use configured stages` or `Transcript first`. Transcript first publishes audio and transcripts before optional labeling.
  - `Incremental work plan` explicitly selects queued recordings, deferred speaker labels, and safe cleanup fixes. Selected items can run whenever the queue is idle and receive bounded five-item bursts during the configured overnight window. New installs, and existing installations with a configured local speaker-labeling bundle, select deferred speaker labels by default; clear the checkbox to opt out.
- `Resource usage`
  - Each dropdown label shows the local thread budget, for example `Fast (8 transcription / 4 labeling)`.
  - `Light` (default): pauses new background queue work while a recording is active, lowers worker priority, and uses the smallest CPU budgets.
  - `Balanced`: keeps background work moving with moderate thread budgets.
  - `Fast`: favors queue throughput over responsiveness with larger thread budgets, while keeping the worker process below normal OS priority.
  - `Maximum`: skips the live-recording pause, uses up to two workers, and caps local work at 12 transcription threads and 6 speaker-labeling threads while keeping worker processes below normal priority.
- `Speaker labeling mode`
  - `Deferred` (default): publish audio and transcript first, skip labels in the primary pass, and leave `Add Speaker Labels` for follow-up. An explicit or cleanup-triggered add/repair action bypasses this setting for one speaker-labeling attempt, then normal scheduling resumes.
  - `Throttled`: run speaker labeling automatically after transcription while the selected background processing mode controls thread budgets.
  - `Inline`: keep speaker labeling in the primary pass for labeled output sooner, with processing speed controlled by the selected background mode.
  - Settings and Setup saves mark the one-time legacy safety migration as applied, so explicit `Throttled` and `Inline` choices survive later app restarts and in-app updates.
Background workers always launch below normal OS priority. The responsive defaults add smaller thread budgets and live-recording pauses so the app prioritizes keeping the machine usable during active work over draining the backlog as quickly as possible. Only an Idle-capacity profile samples aggregate local CPU every 30 seconds while a daytime staged-backlog decision is needed. It may allow a second transcript worker only after three samples below 55% and verified AC power; two samples above 70%, battery/unknown power, recording, a clock/sample error, or no eligible backlog return new launches to one worker. If DirectML was explicitly enabled and tested, three low opaque GPU samples can add one CPU-only diarization companion beside the single possible DirectML job. This is local-only, stores no sample history, does not inspect other processes or device identities, and never stops a running worker.
That same responsiveness rule now applies to the shell: supported-call detection runs off the foreground thread, and routine Meetings refreshes can wait until `Meetings` is visible instead of interrupting editing or start/stop flows on `Home`. `Home` and the header use one read-only, navigation-only state: active capture risk first, then recording setup, selected-meeting recovery, current-task setup, queue work, updates. No recommendation starts, stops, downloads, installs, or reconfigures anything.

For one urgent meeting, use `Process ASAP` from the meeting detail window or `Process This ASAP...` from the context menu. For a whole backlog, use `Rush Backlog...` in the Meetings processing strip. The prompt offers `This backlog — defer labels`, `This + future — defer labels`, and `Cancel`; the future option also saves `Speaker labeling mode` as `Deferred`. Queue status uses plain states (`Processing`, `Paused`, `Needs setup`, `Needs decision`, `Failed`, or `Status needs refresh`) and only shows a measured ETA while live status is fresh. A stale or saved-only backlog asks you to refresh instead of claiming idle or completion. The normal strip never exposes worker logs, paths, or transcript content; it provides a safe review action for recovery. A single ASAP request persists through transcript, publishing, and eligible speaker labeling and names the current state as `ASAP: transcript`, `ASAP: publishing`, or `ASAP: speaker labels remain`; it clears only after completion, terminal failure, an unavailable meeting, or an explicit clear. Clearing ASAP releases only future priority and never cancels active work. ASAP and Rush Backlog never interrupt active capture or transcription. Only when no recording is active may Rush restart an app-owned speaker-labeling pass, requeue it, and reuse the saved transcript snapshot for publication.

For large backlogs or low-value meetings, use `Transcript only` instead of high-accuracy/custom models plus automatic enrichment. Optional speaker labeling now also has a 45-minute per-meeting cap, and DirectML over-segmented speaker clusters publish without a second CPU retry when the automatic speaker count is already outside the supported range.

Experimental processing backends live in `Settings > Advanced`. `External CLI` transcription uses `transcriptionCliPath` plus optional `transcriptionCliArguments`, passes a prepared 16 kHz mono PCM WAV to `{audioPath}`, and expects the current `TranscriptionResult` JSON shape on stdout. `External CLI` speaker labeling uses `diarizationCliPath` plus optional `diarizationCliArguments`, passes prepared audio at `{audioPath}` plus transcript segments at `{transcriptPath}`, and expects the current `DiarizationResult` JSON shape on stdout. Labeled diarization results must include speaker turns, speaker catalog, and metadata; skipped labels must include a safe diagnostic message or metadata diagnostic.

Use the `Test` button beside each external provider before relying on it. The worker runs the configured executable with `--probe` and expects stdout JSON shaped as `{ "ok": true|false, "message": "safe text" }`; the result is saved with the executable path and last probe time. Selecting `External CLI` without a successful probe for the same path is allowed, but worker startup falls back to the built-in provider until the matching probe passes. Runtime CLI failures after a provider has been selected fail that processing stage instead of silently switching providers mid-meeting.

For diarized meetings, keep four concepts separate: a **Diarization Label** is an anonymous, meeting-local cluster such as `Speaker 1`; a **Meeting Display Name** is the readable name shown for that label in this meeting; a **Voice Profile** is local reusable embedding data; and a **Name Suggestion** is an unconfirmed local profile match. Speaker Review shows a local structural quality check and one recommended route: name, rematch, repair, or wait for setup/processing. `Add Speaker Labels` applies only when labels are missing. `Repair Speaker Labels` is the heavier action for suspicious label fragmentation and re-runs labeling from the existing transcript snapshot when the meeting is eligible; queue acceptance is not repair completion. Before a user queues repair, the app rechecks current metadata and explains that prior user/profile names are not copied to new speaker clusters and need review; audio and transcript words are not retranscribed. `Use suggestion`, `Reject suggestion`, `Apply Name Changes`, `Refresh Local Suggestions`, and `Undo Profile Names` belong to name review instead.

For ordinary duplicate clusters, select two or more rows in Speaker Review, choose the canonical cluster, and confirm `Merge Selected Speakers`. The merge retains every original diarization ID, transcript word, timestamp, speaker record, and local voice-profile sample; it changes only effective transcript/review labels through an auditable current-revision mapping and never teaches a profile. `Undo Latest Merge` is available only for the newest merge. It uses the same revision-checked manifest/JSON/Markdown transaction to restore source labels; later merges, explicit name corrections, and profiles remain untouched. Use `Repair Speaker Labels` rather than merge for fragmented or suspicious labels.

Name edits validate the current Diarization Label IDs and meeting artifact revision before writing. If background processing or another editor changed the meeting, the draft stays visible and the app asks you to reload rather than applying an old map to new labels. After a transcript artifact succeeds, each correction or profile-name undo records a bounded local receipt with an opaque operation id, meeting/revision/speaker identity, attribution transition, hashed prior state, and learning outcome. A retry with that operation id is idempotent; receipts never contain transcript text, audio, or voice embeddings. A profile-store or receipt-store failure warns locally but never rolls back the confirmed meeting display name. `Rematch Names` is an explicit one-meeting pass that checks the current structured transcript metadata, stored local voice samples, and active local profiles; it does not open audio, retranscribe, re-run diarization, queue work, or overwrite explicit user-entered names. Under `Selected meetings`, `Rematch Eligible Meetings` previews the selected scope and exclusions before it serially rematches current eligible meetings. Its local receipt makes retry safe; cancel records undispatched meetings as cancelled and does not claim rollback. `Undo Profile Names` removes only profile-sourced attribution for this meeting, preserves explicit user-entered Meeting Display Names, and records scoped feedback so the same profile is less likely to be offered again for that meeting speaker.

`View evidence` shows up to three short, local transcript cues for the selected diarization speaker. Cues are review context, never identity proof; they do not leave the open detail window or enter logs, summaries, profiles, or published artifacts. The app explains when context is unavailable, too short, stale, or likely fragmented. `Show in transcript` filters the existing reader by cue timestamp without changing name drafts. Markdown-only transcripts are marked as a fallback source and are used only when their timestamps parse cleanly.

When auto-detection is on, the app now also tries to attribute active Windows render audio to a likely process, meeting window, or browser tab when Windows exposes enough metadata. The compact summary appears on `Home`, and `Help` includes the current app/window/tab match plus confidence when attribution is available.
For Google Meet, the detector still tries to prove audio belongs to the Meet tab first, and an explicit active `Meet - ...` browser window can auto-start from active browser-family audio even when browser session metadata is too weak to name the exact tab. Generic browser shells such as `Google Meet and 1 more page` require audio attributed to the Meet tab instead of borrowing unrelated endpoint playback. Quiet-start debounce requires audio attributed to Google Meet or an unavailable audio probe, so a silent stale Meet window cannot create repeated fragments.
For Google Meet recordings that are already active and tied to a specific Meet code or named `Meet - ...` title, a brief switch to a Teams chat, calendar, or search surface no longer immediately ages the Meet into auto-stop while captured system audio is active or while the current audio probe is silent; the app uses a bounded grace period of up to three minutes so short focus changes do not fragment the same call.

Named Meet titles remain one meeting when Edge changes only its `and N more pages` or Work/Personal profile decoration. A visible Teams window using only endpoint-wide audio cannot replace that active Meet; Teams-specific audio or official meeting evidence is required. `Sharing control bar` variants can continue an existing Teams recording but never start one by themselves.
For Teams, an active auto-started call now stays alive through weak stray Google Meet browser detections during quiet patches, so an unrelated open Meet tab should not keep stopping and restarting the live Teams recording.
When you run the Teams probe in `Settings > Setup`, the app records what the local Teams detector would do right now and whether the Teams third-party API candidate exposed anything beyond control actions. If the third-party path cannot prove readable meeting state, the local Teams detector remains the active fallback. No Microsoft Entra app registration or Graph sign-in is required for this flow.
When an auto-started session loses strong meeting signals, `Home` now shows the auto-stop countdown directly in the recording console instead of only writing it to logs.
Continuity uses local, versioned identity evidence: a verified same meeting continues its original record; weak, missing, or different evidence gets one 90-second identity-loss grace and then finalizes that record without changing its title. A different specific meeting can start only as a separately stable successor after the normal 20-second admission window. An explicit Stop always wins. If post-publish review identifies a likely split, Review-only mode records an expiring local recommendation without changing artifacts; it is the safe immediate fallback for a suspected false merge.
When attendee enrichment finds fuller Outlook or Teams names, the app now merges those into `Key attendees` with reasonable partial-match promotion so a short typed name like `Pranav` can become `Pranav Sharma` instead of duplicating both.

## 4. Dependency Installer

`Install-Dependencies.cmd` opens:

- this `SETUP.md`
- the official .NET 8 download page
- the official Microsoft Visual C++ x64 redistributable installer

For the default self-contained portable bundle, the .NET download is usually not required, but the helper remains useful for fallback troubleshooting on Windows systems that still need the runtime helpers.

## 4.1 Installer Options

`Install-MeetingRecorder.cmd` and `Install-LatestFromGitHub.cmd` can both forward PowerShell arguments to the thin wrapper script when you need a custom location or behavior.

`MeetingRecorderInstaller.msi` is the preferred install path for current releases. It now ends on an explicit success screen instead of closing silently, and that screen can launch the app immediately after a fresh install. Current releases no longer ship the deprecated EXE launcher, and the script installers remain the canonical bootstrap path when MSI is blocked or a user wants a more explicit script-based install.

The MSI welcome flow now skips the license-agreement screen entirely and goes straight from welcome to ready-to-install.
If the MSI launches the app immediately after an install or update while the previous app instance is still open, it now launches through `Launch-MeetingRecorder-AfterInstall.vbs`. That wrapper writes a short-lived relaunch marker under `%LOCALAPPDATA%\MeetingRecorder`, lets the app request a cooperative installer shutdown of the running instance, waits for the primary-instance lock to clear, and then starts the fresh app instance. If the app is still busy recording or processing, the restart request is deferred and the current instance stays alive.
On first app startup after any installer or updater relaunch, Meeting Recorder also verifies the inherited Windows font environment and restores `windir` from `SystemRoot` or the Windows system folder before WPF window creation.
If a startup or dispatcher UI error still occurs, Meeting Recorder logs the error when possible and closes instead of staying alive without a window. A later launch is only acknowledged by the running app after its main window is visible. App and worker logs are bounded and logging failures are non-fatal, so a full disk should not turn the error handler itself into a second crash.

Examples:

- install to a custom folder:
  - `Install-MeetingRecorder.cmd -InstallRoot "D:\Apps\MeetingRecorder"`
- skip auto-launch after install:
  - `Install-MeetingRecorder.cmd -NoLaunch`
- skip Desktop shortcut creation:
  - `Install-MeetingRecorder.cmd -NoDesktopShortcut`

Current limitation:

- the thin wrapper scripts no longer change launch-on-login during install
- if you need launch-on-login, change it from `Settings > General` after the app is installed

## 4.1.1 MSI Uninstall And Fresh Reinstall

Use this path when you want to remove the installed app but keep your meeting data.

Uninstall with preserved data:

1. Close Meeting Recorder if it is running.
2. Open Windows `Settings > Apps > Installed apps` or `Apps & features`.
3. Find `Meeting Recorder`.
4. Choose `Uninstall`.
5. Let Windows remove the app.
6. Keep `%LOCALAPPDATA%\MeetingRecorder` and your `Documents\Meetings\...` folders in place. Those contain the preserved config, logs, models, transcripts, and recordings that the app can reuse later.

Expected result after uninstall:

- `%USERPROFILE%\MeetingRecorder` is removed
- current-user Start Menu and Desktop shortcuts are removed
- `%LOCALAPPDATA%\MeetingRecorder` remains
- `Documents\Meetings\Recordings` remains
- `Documents\Meetings\Transcripts` remains
- `Documents\Meetings\Archive` remains

Fresh reinstall:

1. Run `MeetingRecorderInstaller.msi`.
2. On a first install, choose whether to keep `Standard` only or also ask setup to try the optional `Higher Accuracy` downloads.
3. Finish the MSI install.
4. Launch the app.
5. Confirm `Settings > Setup` shows the expected transcription and speaker-labeling readiness state.
6. Confirm your prior meeting outputs and config-backed preferences are still present.

## 4.2 GitHub-Based Updates

The same GitHub bootstrap path can be used later for updates.

If Meeting Recorder is already installed and you want to apply the latest GitHub release without manually moving ZIP files around, run the script fallback:

- `Install-LatestFromGitHub.cmd`
- `Install-LatestFromGitHub.ps1`

If an installer or updater console fails, copy the diagnostic log path shown in the console window before closing it. Direct MSI installs now also emit Windows Installer logs under `%TEMP%`.

The installer preserves the existing portable `data` folder during updates, so recordings, transcripts, logs, models, and config are kept.
The shared deployment CLI updates `%USERPROFILE%\MeetingRecorder` in place. When an automatic update starts from a legacy root, it stages and validates the new bundle, migrates managed data without overwriting current files, then retargets shortcuts.
In-place updates now keep the already-extracted app bundle as an immutable repair source, copy that validated source into a separate staging workspace, and only then move current install files aside. That keeps transient executable staging out of random sibling folders under `Documents` while still leaving a second validated copy available if endpoint protection removes freshly promoted `.exe` files.
Current v2 updates go further: the MSI/bootstrapper reset installs a `bundle-layout.json` marker and stable apphosts, and routine in-app updates preserve those existing apphost EXEs while replacing mutable DLLs, scripts, assets, and manifests. Legacy single-file installs without that marker are sent through a one-time MSI or bootstrapper reset instead of trying to rewrite themselves in place.
Managed install repair now also restores the required worker sidecar payload from the source bundle if any of those files are missing from an existing install, so queued sessions do not stay unpublished after restart because the worker cannot load `MeetingRecorder.Core.dll`.
The actual apply/install work is now delegated to the shipped `AppPlatform.Deployment.Cli` helper so the script layer stays thin and reusable.
That same CLI-first rule also applies after MSI-origin installs, so the app can update through the shared ZIP/CLI path without switching to MSI-based in-app patching.
The in-app updater now filters GitHub release assets down to the versioned `MeetingRecorder-v<version>-win-x64.zip` app bundle and ignores the separately published model or speaker-labeling ZIP assets, so `Install Available Update` cannot hand a diarization bundle to `apply-update`.
The in-app updater also validates that selected and pending update packages are real app ZIPs before persisting or applying them under `%LOCALAPPDATA%\MeetingRecorder\updates`. Wrong release assets such as `ggml-*.bin`, diarization bundles, MSI files, bootstrap scripts, missing pending files, and incomplete or corrupt ZIP downloads are rejected before the app is asked to shut down.
The in-app `Install Available Update` button now resolves that CLI helper from the installed `MeetingRecorder.App.exe` directory, so the updater stays rooted at the packaged managed install.
Same-version pending updates are now only cleared when their published-at and asset-size identity matches the installed build, so a refreshed `0.x` package can still replace an older binary instead of being skipped just because the display version text matches when you install it manually.
The MSI now also allows a refreshed same-version release asset to overwrite the already-installed app binaries on reinstall, so reinstalling an updated `0.x` package does not leave the previous apphost in place.
Automatic updates are still allowed, but the app refuses installer shutdown handoff while a live recording is active and also avoids automatically interrupting background transcript-processing work.
When only background processing is busy, `Settings > Updates` now softens the manual path: the primary action downloads the ZIP immediately as `Queue Install When Idle`, then applies it automatically once the processing queue drains. After that queue is in place, the page exposes `Install Now Anyway` as an explicit override that interrupts background processing and lets it resume on next launch.
Background auto-install and passive pending-update retry are still limited to true version upgrades, so a freshly MSI-relaunched app does not immediately kick off a same-version self-update loop just because the release was republished with a newer timestamp or asset size. An explicitly queued manual same-version install is still allowed to retry once background processing becomes idle.
The `Run-MeetingRecorder.cmd` launcher now waits briefly for `MeetingRecorder.App.exe` to reappear before it shows the missing-apphost error, which helps during short install or update handoff windows.
The EXE shell keeps the `Try backup CMD installer` action available after a handoff so you can still trigger the fallback path if the command window fails later.
The `Install-LatestFromGitHub.cmd` wrapper now preserves the real PowerShell/bootstrap exit code in its local-script path, so a successful install no longer prints a stale generic failure message afterward.
The Home screen now uses a wider full-canvas recording layout inside its dedicated scroll viewer, stretches to the full tab content width at startup, keeps the quick-setting cards underneath the main console, and uses fixed-width `On` / `Off` controls so the setting cards do not resize while you toggle them.
The Home graph now also stays on a lightweight timer only while the Home deck is actually visible and a live recording state is worth drawing, which reduces unnecessary UI churn while you are elsewhere in the app.
Normal in-app update installs do not use `Deploy-Local.ps1`; the repo-local shortcut is only for developer-managed install refreshes, while MSI and real upgrade paths stay the supported validation routes.
Startup now also performs a one-time higher-aggression cleanup of stale unlocked files under `%LOCALAPPDATA%\Temp\MeetingRecorderDiarization` and `%LOCALAPPDATA%\Temp\MeetingRecorderTranscription`, then falls back to recurring cleanup on later starts and before worker launches so orphaned temp data does not keep growing indefinitely. Published-session startup maintenance also prunes raw capture chunks and redundant work-cache processing WAVs after the matching published recording exists, leaving published recordings and transcripts intact.

## 5. Whisper Model Setup

App releases now keep Whisper models separate from the main installer bundle so installs and updates stay lighter.

`Settings > Setup` now opens as a dedicated guided surface with three sections:

- `Transcription`
- `Speaker labeling`
- `Teams integration`

Inside `Transcription`, the app presents guided readiness content first, then keeps alternate/manual paths available when you need a different model source or an existing local file.

Built-in automatic downloads in `Setup` use GitHub release assets only. If GitHub is blocked, use an approved local file instead.
If the packaged `model-catalog.json` file is missing on a given machine, curated `Use Standard` and `Use Higher Accuracy` still fall back to the app's built-in default catalog instead of failing Setup outright.

### Option A: Download from the current GitHub release

Use this on first install when the laptop can reach GitHub Releases.

1. Open `Settings`.
2. Open `Setup`.
3. Review `Transcription`.
4. Click `Download Recommended Model`.
5. Wait for the status message.
6. Confirm the `Transcription` section shows transcription as `Ready`.

Recommended order:

- `ggml-base.en-q8_0.bin` for most laptops
- `ggml-small.en-q8_0.bin` if you want more accuracy and can tolerate a larger/slower model
- `ggml-tiny.en-q8_0.bin` when you want the smallest possible download

### Option B: Use an already-installed local model

Use this when the model is already present under:

- `<AppFolder>\data\models\asr`

In `Settings > Setup`:

1. Review `Transcription`.
2. Select the model you want.
3. Click `Use Selected Model`.

### Option C: Import an existing file

Use this when local policy blocks the GitHub download or you have a model file from another approved source.

1. Acquire a valid ggml `.bin` file.
2. Open `Settings`.
3. Open `Setup`.
4. Review `Transcription`.
5. Click `Import Existing File`.
6. Select the `.bin` file.
7. Wait for validation to complete.
8. Confirm the `Transcription` section shows transcription as `Ready`.

### Manual fallback

If needed, you can place the model file directly at the configured path.

Default portable path:

- `<AppFolder>\data\models\asr\ggml-base.bin`

Default managed path:

- `%LOCALAPPDATA%\MeetingRecorder\models\asr\ggml-base.bin`

The app treats tiny files as invalid and will not accept an HTML or proxy error page saved with a `.bin` extension.

## 5.1 Speaker Labeling (Optional)

Speaker labeling is the optional diarization model-bundle path. It can group transcript text under speaker labels such as `Speaker 1` and `Speaker 2`, but normal transcription still works without it.

When speaker labeling runs, the local worker estimates anonymous speakers from voice embeddings, then assigns transcript segments to the speaker turn with the strongest time overlap. If the default clustering pass collapses voices into fewer than two supported speakers, the worker retries lower thresholds. If clustering over-segments, it retries progressively higher thresholds, then gives over-segmented candidates one merge-rescue pass using speaker embeddings before deciding labels are unsafe. The worker prefers compact automatic speaker counts, merges acoustically similar over-split clusters, and drops tiny fragment-only speaker IDs from the published catalog. If no valid range is found, the transcript still publishes without bad labels. If an older published JSON transcript already contains a speaker explosion, the Meetings cleanup tray and detail window can queue `Repair Speaker Labels` to reuse the existing transcript text and re-run only the speaker-labeling pass.

For local calibration, run `powershell -ExecutionPolicy Bypass -File .\scripts\Analyze-Diarization.ps1 -JsonPath <transcript-json> -ExpectedSpeakerCount 2`. The script reports speaker-label counts and contiguous speaker runs without printing transcript text or modifying manifests. The expected count is only an evaluation target for that known example; normal diarization does not require or consume a speaker-count hint.

For a faster implementation loop that does not deploy, launch the app, or re-run full diarization, run `powershell -ExecutionPolicy Bypass -File .\scripts\Test-DiarizationFixture.ps1 -JsonPath <transcript-json> -ManifestPath <work-manifest> -ExpectedSpeakerCount 2`. The focused replay uses the existing speaker turns and voice samples to exercise the production cluster-merge stage, reports before/after speaker counts, and treats the expected count as an assertion for that known fixture only.

For an example that has full audio and a persisted transcript snapshot but no stored speaker turns yet, run `powershell -ExecutionPolicy Bypass -File .\scripts\Test-DiarizationFullAudioFixture.ps1 -ManifestPath <work-manifest> -SpeakerLabelingProfile HighAccuracy -ExpectedSpeakerCount 2 -PublishedArtifactPath <published-json>,<published-md>`. This uses the full source audio instead of sampled windows, publishes only into a temporary `probe-output` folder, and verifies any protected published artifacts by hash before and after the probe. Add `-EnableSpeakerNameMatching -ExpectedSpeakerName "Name 1","Name 2"` only when evaluating a known local speaker-name fixture; those names are assertions against the output, not runtime hints.

For a repeatable local fixture corpus, copy `docs\diarization-fixtures\fixture-catalog.example.json` to the ignored private path `.artifacts\diarization-fixtures\fixture-catalog.local.json`, replace the placeholder paths, and run `powershell -ExecutionPolicy Bypass -File .\scripts\Test-DiarizationFixtureCatalog.ps1`. The catalog runner can mix stored-turn and full-audio fixtures, keeps expected speaker counts and names as pass/fail labels only, writes metadata-only reports under `.artifacts\diarization-fixtures\reports`, and verifies any listed protected artifacts by hash without retranscribing or rewriting published files in dry-run mode. Keep real meeting titles, names, audio paths, and transcript content out of committed catalogs.

For threshold calibration, copy `docs\diarization-fixtures\calibration-candidates.example.json` to `.artifacts\diarization-fixtures\calibration-candidates.local.json`, enable only the candidate sets you want to test, then run `powershell -ExecutionPolicy Bypass -File .\scripts\Test-DiarizationCalibration.ps1`. The calibration runner first records a `baseline-current-defaults` report, then reruns the same enabled fixtures with candidate-only environment overrides for diarization threshold search, speaker-duration filtering, speaker-cluster merge thresholds, or speaker-name recognition thresholds. Candidate reports are scored against the baseline, false auto-applies and protected-category regressions block promotion, and inconclusive evidence keeps the current production defaults unchanged.

Speaker names can improve over time when `Settings > General > Learn speaker names from my corrections` is enabled. The app stores local Voice Profile embeddings under `%LOCALAPPDATA%\MeetingRecorder\speaker-profiles\voice-profiles.json` (or the portable app `data\speaker-profiles` folder), and learns only from explicit confirmed Meeting Display Name corrections with usable samples. Future matches appear as Name Suggestions with a reason in the speaker-name editor. Every suggestion requires confirmation before it names a speaker.

Voice Profiles are local-only user data. The app stores embeddings/centroids rather than raw audio, does not upload them, and never puts vectors or audio paths in normal meeting UI or published transcript artifacts. After a new meeting publishes, the worker checks final local speaker samples once against active profiles; it uses no attendee, calendar, filename, title, or speaker-count identity hint. All local matches remain generic labels with a reviewable Name Suggestion until confirmed. Settings can enable, disable, delete one profile, or confirm deletion of all profiles. These choices affect future local suggestions only; historical published Meeting Display Names are unchanged. If the local profile store is unreadable, Settings reports the recovery and preserves a timestamped local backup; no existing meeting names are changed. In a meeting detail window, `Use suggestion` and `Reject suggestion` are enabled only when a Name Suggestion exists: use accepts a suggested name as an explicit correction, while reject remembers that profile was wrong for this meeting speaker. Missing samples, missing/disabled profiles, unavailable local storage, a missing labeling model, queued/running label work, or ineligible repair show a recovery target instead of reporting a completed profile or repair. Voice-profile data can still be sensitive because it is derived from a person's voice; review your local policies before teaching names for other people. Background reference: [sherpa-onnx speaker identification](https://k2-fsa.github.io/sherpa/onnx/speaker-identification/index.html) and [FTC biometric information warning](https://www.ftc.gov/news-events/news/press-releases/2023/05/ftc-warns-about-misuses-biometric-information-harm-consumers).

Built-in automatic speaker-labeling downloads use GitHub release assets only. Alternate public download locations, when shown, are curated links and may currently be unavailable.

`Settings > Setup` presents this as a guided checklist:

1. `Get the diarization model bundle`
2. `Install or import it`
3. `Confirm speaker labeling is ready`

Use `Local Help First` when you need the bundled instructions for an approved local bundle or matching supporting files.

Recommended path:

1. Open `Settings`.
2. Open `Setup`.
3. Open `Speaker labeling`.
4. In `Recommended model bundle`, click `Download Recommended Bundle`.
5. Wait for the status update.
6. Confirm the `Speaker labeling` section now shows speaker labeling as `Ready` or `Deferred`.
7. Keep `When to run speaker labeling` on `Deferred` for the safest managed-laptop behavior. `Deferred` publishes audio and transcripts first, then leaves `Add Speaker Labels` for later. If you explicitly want newly published transcripts to include labels automatically, set the mode to `Throttled` or `Inline`; choosing or importing a speaker-labeling bundle no longer auto-promotes `Deferred`.

If GitHub is blocked or no recommended bundle is loaded:

1. Open `Settings`.
2. Open `Setup`.
3. In `Speaker labeling`, click `Open local setup guide`.
4. Review `Alternate public download locations`.
5. If the list says `No vetted public mirror configured yet.`, use the local guide plus `Import Existing File` after you obtain an approved local diarization model bundle or matching supporting assets.
6. Use `Open Asset Folder` if you need to inspect or manage the installed files manually.

Advanced details:

- `Advanced` shows the configured asset folder path, DirectML/CPU acceleration status, and the raw readiness details
- the recommended bundle is preferred because it installs the segmentation model, embedding model, and bundle manifest together
- diarization labels begin as anonymous voice clusters; the app only predicts real names later from local profiles that you taught through speaker-name corrections
- the app looks for the bundled local `SETUP.md` first and only falls back to GitHub help when the local guide cannot be found
- `Alternate public download locations` can legitimately show `No vetted public mirror configured yet.` when no curated mirror is configured
- the alternative asset picker is mainly for cases where you already know you need a specific supporting file instead of the bundle

GPU acceleration:

- `Settings > General` exposes `Try GPU acceleration for speaker labeling (DirectML)` as an explicit opt-in
- new installs stay CPU-only by default, and legacy `Auto` configs are migrated to CPU-only once; after that, saving the GPU checkbox or a successful `Test GPU` preserves the user opt-in
- users do not install or build Sherpa themselves; Meeting Recorder ships the pinned DirectML-enabled Sherpa runtime under `assets\native\sherpa-onnx-directml\win-x64`, and `scripts\Publish-Portable.ps1` bundles those files into the app payload
- the processing worker refuses to mark DirectML available when the bundled native runtime only exposes CPU fallback; if a real DirectML speaker-labeling run crashes, the queue retries the same labels once with CPU before falling back to the no-label recovery path
- `Test GPU` validates whether the bundled speaker-labeling runtime can initialize DirectML with the installed assets only; it does not send transcript or meeting content, and a successful test immediately saves GPU acceleration as enabled
- During eligible daytime backlog work, three low opaque GPU-utilization samples can allow one CPU-only diarization companion beside the single Auto/DirectML-capable job. Missing, busy, or invalid counters keep the normal single-worker path. The sampler never reads or stores adapter, engine, process, or user identity, and sends no telemetry.
- the diarization `Advanced` panel records the last effective provider separately from the last GPU test result and any safe GPU fallback message reported by the worker

## 6. Settings

Open `Settings` from the header to review or change settings through these grouped sections:

- `Setup`
- `General`
- `Files`
- `Updates`
- `Advanced`

Use `Settings > Setup` when you need to make transcription or speaker labeling work. Use the other sections for recording behavior, meeting-file locations, updates, and troubleshooting.
Use `Settings > Setup > Teams integration` when you want the app to test a more stable Teams path before falling back to local heuristics. The probe can promote `Third-party API usable`, report `Third-party API available but control-only`, or stay at `Fallback only` while preserving any Teams policy block reason it can detect.

The simplified `Home` surface keeps only the title/project/attendee editor, live audio graph, start/stop controls, and quick toggles for microphone capture and auto-detection. Setup and maintenance flows now live in the header surfaces.
If you turn automatic detection off, the header status now switches into an explicit manual-mode state so it is obvious that supported meetings will not auto-start until you turn it back on.

Everyday recording and file settings stay visible first, while infrastructure and troubleshooting paths stay hidden until you open `Advanced`.

Installer and update flows now refuse to replace the app while an active recording or processing session is still running. Stop the live session first, then retry the install or update.

Settings available there include:

- microphone capture toggle
- auto-detection toggle
- audio threshold
- meeting stop timeout
- launch-on-login toggle
- calendar-based fallback title toggle
- attendee enrichment from Outlook and Teams when available
- audio output folder
- transcript output folder
- work folder
- model cache folder
- Whisper model path
- diarization asset path
- speaker-labeling DirectML preference, bundled runtime support, and CPU fallback policy
- update-check toggle
- auto-install toggle
- update feed URL

Use `Help` from the header when you need About details, the bundled setup guide, logs/data folder shortcuts, or the release page.

On `Home`, the active session title, `Client / project`, and `Key attendees` fields all stay editable during a live recording, including a recording you started manually.
If startup resolves or auto-switches the configured Whisper model just after the window opens, the manual `START` button now refreshes as soon as transcription readiness becomes healthy instead of staying stuck until you relaunch or navigate away and back.

For auto-started Teams recordings, the app can briefly tolerate quiet patches and reduced meeting surfaces such as compact view, sharing controls, or a matching chat/navigation surface. If the actual meeting window disappears entirely, a lingering `ms-teams` background process by itself is no longer treated as enough evidence to keep the recording running.
If the active Teams title stays on screen after the call ends, microphone-only activity is no longer treated as a forever-positive keep-alive. The session now needs recent Teams render activity to keep refreshing the quiet-call grace window, and an official Teams path can also veto stale shell continuity when it reports that no current meeting is active, so recordings stop instead of drifting into long post-call silence.
The pinned Teams `Sharing control bar` surface is now treated differently once a specific Teams meeting is already active: it counts as a continuation of that same live call even during a quiet screen-sharing stretch, which prevents one presentation from being chopped into multiple short fragments.

The detector treats a plain Teams content window cautiously when a matching `Chat | ... | Microsoft Teams` surface is present at the same time. A separate specific Teams meeting window can auto-start after it remains stable for 20 seconds only when audio is attributed to Teams or the audio probe is unavailable; generic shells such as `Microsoft Teams | Pinned window` and email-only Teams account windows require attributed Teams audio and cannot borrow unrelated endpoint playback.
Bare Teams shell titles such as `Chat | Microsoft Teams` or `Activity | Microsoft Teams` are also ignored safely now, so those navigation surfaces no longer crash the detection loop when automatic detection is enabled.

## 7. Recording Validation

After the model is ready:

1. Start a short meeting or test call.
2. If the call is in Teams or Google Meet, you can leave auto-detection on and let the app watch for it automatically, or click `Start Recording` manually. New installs now keep auto-detection on by default, and microphone capture is on by default too; older configs are still reset off once after the security-prompt migration so existing users can opt back in deliberately. Google Meet detection can now recover Meet identity from Windows render-session metadata even when the visible browser window is a shared Slides or Docs page, and the detector now uses Windows render-session ownership as a tie-breaker so a real Teams call can beat stale Google Meet browser titles. When browser render-session metadata is available, Google Meet auto-start now requires that metadata to look Meet-specific before browser audio is credited to the meeting, which helps prevent music or video playback in the same browser from triggering a false Meet recording. Bare Teams shell titles such as `Chat | Microsoft Teams` are now ignored safely instead of crashing the detection loop. When microphone capture is on, the published audio path now ducks both low-level mic bleed and delayed `80-400 ms` speaker pickup under strong loopback audio so speaker playback is less likely to create echo. If an auto-started recording is first labeled from stale Google Meet browser evidence and a stronger Teams in-call window plus audio source shows up afterward, the app still reclassifies that live session in place when it is the same underlying call. If you manually stop the current supported meeting while its tab or window is still open, the app now suppresses auto-restart for that same meeting until detection proves a different meeting has taken over. If a clearly different supported call replaces an already managed live session, the app now rolls over to a fresh recording instead of just renaming the earlier one.
3. Zoom Web can auto-start when the overlapping Outlook event contains Zoom join evidence, its subject exactly matches the visible Chromium window title, and endpoint audio is active. Native, unscheduled, or title-mismatched Zoom calls, Webex, and other conferencing apps still require manual start.
4. Optionally type a better meeting title, client / project, and comma- or semicolon-delimited key attendees on Home while recording.
5. Stop the recording, or let auto-stop trigger.
6. Confirm the final title is reflected in the published filename stem.

Expected outputs for managed installs:

- `<stem>.wav` in `Documents\Meetings\Recordings`
- `<stem>.md` in `Documents\Meetings\Transcripts`
- `<stem>.json` in `Documents\Meetings\Transcripts\json`
- `<stem>.ready` in `Documents\Meetings\Transcripts\json`

Expected outputs for portable installs:

- `<stem>.wav` in the audio folder
- `<stem>.md` in the transcripts folder
- `<stem>.json` in the transcripts `json` subfolder
- `<stem>.ready` in the transcripts `json` subfolder

If transcription fails, you should still see the final `.wav`.
If source-audio preparation fails before a `.wav` can be built, the meeting is marked `Failed` instead of staying in the queue. Sessions with usable loopback audio can still publish by falling back to loopback-only audio when microphone merge data is unreadable.

## 8. Retrying Failed Sessions

If a recording produced audio but no transcript because the Whisper model was missing or invalid:

1. Fix the model in `Settings > Setup` until it shows `Model status: ready`.
2. Open the `Meetings` tab.
3. Select the failed meeting.
4. Confirm the row status shows `Failed`.
5. Click `Re-Generate Transcript`.

Transcript regeneration works when:

- the session work folder and `manifest.json` still exist, or
- the app can synthesize a new work manifest from an existing published audio file

`Re-Generate Transcript` forces a fresh Whisper pass instead of reusing a saved `transcription.snapshot.json` from an earlier attempt. If auto-language detection produces an implausibly sparse transcript despite active audio, the worker retries with an English language hint and keeps the richer result.

## 8.1 Cleanup Recommendations

The Meetings tab now includes an ongoing cleanup recommendation system.

What it does:

- offers recommendations such as `Archive`, `Merge`, `Rename`, `Split`, `Retry Transcript`, `Add Speaker Labels`, or `Repair Speaker Labels` in review
- shows a lighter cleanup review tray for the current selection or the whole library
- offers a one-time historical review prompt with `Review Suggestions` and `Apply Safe Fixes`
- auto-applies current `Safe Fix` rows only after a completed, current full cleanup refresh when no other meeting action is running; fast, stale, canceled, or replaced refreshes may update the list but never dispatch a fix
- includes `Add Speaker Labels` as a safe fix only when the diarization model bundle is installed and the meeting has usable published audio plus a transcript that currently lacks speaker labels
- includes `Repair Speaker Labels` as a safe fix when a published JSON transcript already has labels but the speaker distribution looks like over-fragmentation, such as many fragment-only speakers in a short conversation
- flags unusually sparse published transcripts for manual review when a long recording produced very little transcript text

Important behavior:

- cleanup recommendations and safe automatic fixes never permanently delete meetings
- safe automatic fixes only apply high-confidence archive, merge, retry-transcript, add-speaker-label, and repair-speaker-label actions
- split-pair cleanup uses a two-minute gap by default; a Teams pair can extend to five minutes only when both preserved manifests match the exact specific meeting and window identity and at least one fragment is no longer than three minutes
- automatic cleanup uses a persisted ledger rather than treating queue acceptance as completion; it records the safe action, affected meeting identity, and metadata-only catalog revision before queue dispatch so restart recovery can reconcile worker evidence. It keeps the current worker limit, pauses during a live recording, and refreshes its catalog in the background while Home is open. It dispatches one low-priority cleanup item after normal work during the day, and up to five per burst during the configured overnight window. Each item rechecks the catalog and work-plan permission before its side effect. Items missing published recovery files, and speaker-label items without readable transcript segments, require review instead of automatic retry. Cleanup Review defaults to items needing attention; its checkbox reveals automatic work and optional suggestions.
- recognized transient failures retry after 1, 5 and 30 minutes when recovery remains safe; exhausted, uncertain or unprovable work needs review. The app verifies original files and recovery copies before high-confidence automatic work, keeps 512 MB free, and reconciles interrupted archive and merge work at startup. Use `Restore Automatic Backup` on Meetings to recover copies; newer conflicting files are retained.
- sparse-transcript recommendations stay manual so the app does not automatically spend time retranscribing long recordings that may contain unusable source audio
- split and lower-confidence actions stay manual
- automatic protected cleanup uses the verified Smart Cleanup workflow; the legacy startup repair no longer changes published meetings outside it
- speaker-label repair reuses the existing published transcript text by writing a fresh `transcription.snapshot.json` without the old speaker IDs or labels, then re-runs diarization from the published audio instead of forcing a full retranscription
- successful publishes now also normalize the work manifest onto the retained published audio, prune raw capture chunks from the session `raw` folder, and delete redundant work-cache processing WAVs when a matching published recording exists; startup reclaims the same artifacts from older already-published sessions so `%LOCALAPPDATA%\MeetingRecorder\work` does not keep growing without bound
- repaired merged publishes now show duration from the repaired artifact itself when the preserved original stem would otherwise point back to stale manifest timing
- dismissed recommendations stay hidden until the underlying meeting data changes enough to produce a new recommendation fingerprint

Archive output is user-recoverable. A manual archive writes a local receipt only after every published artifact moves into its timestamped `Documents\Meetings\Archive` folder; the receipt records artifact size and integrity evidence so a later recovery can reject missing, changed, restored, or colliding files rather than overwriting a newer publish. After any Meetings refresh, `Restore Latest Archive` appears only for the latest complete, intact manual receipt; it restores the published artifacts and states that its separate work-session folder was never archived. Repair and automatic archives never appear there. Archive and permanent-delete commands recheck each selected meeting immediately before mutation, continue independent rows after an ordinary failure, then show each `Succeeded`, `Skipped`, `Failed`, or `Cancelled` outcome in the Meetings command strip. Work-session folders are not part of manual archive or recovery. Current builds also treat older top-level folders such as `ArchivedRepairs`, `ArchivedFalseStarts`, and `ArchivedGenericCleanup` as legacy inputs that can be consolidated under the single `Archive` root. On Windows, archived artifacts are marked unpinned after they are written so OneDrive Files On-Demand can keep the recovery copy online without forcing the WAV backup to remain allocated on the local disk. Generated repair backup folders such as `published-meeting-repair-v*` and timestamped `*-echo-repair-*` archives are automatically removed after 14 days; manual meeting archive folders remain user-managed.

## 8.2 Meetings Library, Detail Window, and Context Menu

The Meetings tab prioritizes the meeting list, with search and filters above it and a compact selection command strip below. Queue status, folder links, import review, and cleanup are in activity and review. Single-meeting reading and maintenance open in one owned detail window.

`Activity and review` opens items that need your decision. Select an item to
review its meeting or suggestion; search narrows the list and shows both the
matching and total counts. Automatic work, optional suggestions, and history
are under the separate activity section. Some older records cannot be linked to
a meeting. You can acknowledge an unknown outcome after reviewing its evidence;
the record remains in history and returns to attention if new evidence appears.

Smart Cleanup retries older failed transcripts only when source audio and the
local Whisper model pass readiness checks. It preserves the previous failure
record and original audio, and does not overwrite an existing published
transcript. Damaged WAV files, audio too large for WAV processing, and audio
outside the configured meeting folders are identified for review instead of
being queued automatically. High-confidence protected cleanup requires verified recovery copies
and unchanged inputs; uncertain results need review. Recording pauses automatic
preparation, and transient safe failures have bounded retries.
The older automatic startup repair is retired; protected cleanup uses the
verified Smart Cleanup workflow.

Meetings workspace behavior:

- all meetings are shown newest first by default; `View options` provides saved grouping and sorting
- grouped browsing can now pivot by client / project and attendee as well as time, platform, and status
- grouped browsing opens only the first visible group by default and keeps the rest collapsed until you expand them
- `Expand All` and `Collapse All` appear when grouped browsing is active
- meeting timestamps in the list and detail window use the local system time zone with the current short date/time format
- one selected meeting enables `Open Details`, `Open Transcript`, `Open Audio`, and additional actions under `More actions`
- multiple selected meetings keep bulk-safe actions in the context menu
- cleanup recommendations stay in the library-level cleanup review panel instead of mixing with selected-meeting controls

What the detail window shows for the focused meeting:

- title
- project
- started time
- duration
- platform
- attendee list
- publish status
- cleanup recommendation badges
- transcript model metadata
- speaker-label state
- detected audio source and collapsed capture diagnostics
- readable transcript paragraphs built from the local JSON sidecar, with Markdown fallback for app-rendered transcripts; raw JSON segments remain available for structured processing

You can also right-click a meeting to open the context menu for common maintenance actions.

Single-meeting actions include:

- open transcript
- open audio
- open the containing folder
- copy transcript or audio paths
- apply the top recommended action
- rename and suggest title workflows
- re-generate transcript
- add speaker labels
- split
- archive
- delete permanently with typed confirmation

When multiple meetings are selected, the same context menu also exposes bulk actions such as:

- apply recommendations
- merge selected
- add speaker labels to selected
- archive selected
- delete selected permanently

The lower Meetings area is now intentionally library-level:

- the cleanup review area is for bulk review, apply, dismiss, and open-related actions
- the selected-meeting command strip handles the most common artifact and detail-entry flows without making the page longer
- meeting-specific metadata, transcript reading, project edits, rename, retry, split, speaker labels, archive, and delete live in the detail window

Separately, the Meetings tab context menu now includes a manual `Delete Permanently` action. That path is not part of cleanup recommendations, requires typing `DELETE` exactly to confirm, and irreversibly removes the published audio, transcript markdown, transcript JSON, ready marker, and linked session work folder when one still exists.

## 9. Power Automate Setup

Point your downstream flow at the transcripts sidecar folder and watch:

- `json\*.ready`

Use the shared stem to find:

- `<stem>.md`
- `json\<stem>.json`

The transcript JSON sidecar can also include persisted attendee names, including Outlook calendar attendees when appointment matching succeeds and best-effort Teams live roster names when the roster UI is exposed, the transcription model file name, whether speaker labels were present when the transcript was generated, and the compact detected audio source summary that won the meeting classification.
- `<stem>.wav`

`.ready` is created last and is the only supported completion signal for successful transcript output.

## 10. Troubleshooting

### No transcript was created

Check `Settings > Setup` first.

Common causes:

- Whisper model missing
- Whisper model invalid or too small
- network filtering replaced the download with an HTML or proxy page
- the work drive has less than `1 GB` free, which blocks new recordings before audio chunks are opened

Then inspect:

- managed install:
  - `%LOCALAPPDATA%\MeetingRecorder\logs\app.log`
  - `%LOCALAPPDATA%\MeetingRecorder\work\<session-id>\logs\processing.log`
- portable install:
  - `<AppFolder>\data\logs\app.log`
  - `<AppFolder>\data\work\<session-id>\logs\processing.log`

### The GitHub bootstrap installer failed before install started

Common causes:

- GitHub downloads are filtered by local network policy
- PowerShell web requests were blocked or the connection was closed early
- Windows certificate revocation checks against GitHub were blocked by the network

What to do:

- retry `MeetingRecorderInstaller.msi` if that path is allowed on the laptop
- if MSI is blocked, retry `Install-LatestFromGitHub.cmd`
- if that still fails, download the full `MeetingRecorder-v<version>-win-x64.zip` asset and run `Install-MeetingRecorder.cmd`

### The app says it is already running, but the existing instance did not respond

This usually means the previous instance is still winding down after a close or update handoff.

What the current app does:

- a new launch now waits briefly for the prior instance to finish exiting before it shows the warning
- if the existing instance owns the single-instance lock but does not answer the newer activation handshake yet, a new launch now also tries to find that already-running Meeting Recorder window and bring it to the foreground before it warns
- if the prior instance is still shutting down after an install or update handoff, a new launch now gives that shutdown a longer final grace window before it shows the warning
- if a recording or background transcript-processing job is active, the app now defers installer shutdown instead of letting an update forcibly close the current session
- if only background processing is active, `Settings > Updates` can now queue the download for automatic idle install or let you explicitly override and install immediately; a live recording is still a hard stop
- if queued transcript processing faults while the app is closing, shutdown now logs and ignores that queued-worker failure instead of leaving a headless background process behind
- if a previous app instance crashed while a recording manifest was still open, the next startup now stamps an end time from the newest preserved audio chunk, requeues that session, and lets the normal publish pipeline recover it
- the hidden in-app activity log now keeps a bounded rolling UI view and disables TextBox undo history, so repeated detection status changes during long-running sessions cannot grow WPF UI-thread state without bound; the disk log remains complete
- if older queue items were stranded in `Processing` after transcription had already finished, the next startup now repairs those stale manifests automatically, keeps the saved transcript snapshot, and requeues them once without speaker labels so the backlog can drain without manual manifest editing or repeated full retranscription
- when shutdown cleanup finishes, the app now explicitly tears down any header surfaces and requests full WPF application shutdown instead of relying only on the main window close path
- automatic update handoff now requests a full application shutdown instead of only closing the main window, so modeless header surfaces cannot keep the process alive after the window disappears
- app exit no longer blocks the UI thread waiting on the activation and installer-shutdown monitor tasks, which prevents a closed window from turning into a stuck headless background process
- app shutdown now bounds processing-queue drain to 15 seconds; if a worker or drain task fails to stop, it records the timeout and completes normal WPF exit instead of leaving an unusable process alive
- fresh and same-version MSI installs now always resolve `INSTALLFOLDER` to the per-user `MeetingRecorder` directory before costing, so upgrade repair cannot mistake its relative directory name for an unavailable network location
- callback-intent trace writes no longer resume through the WPF dispatcher, preventing a synchronous crash-recovery trace checkpoint from deadlocking the main window during startup
- startup reconciles recovery receipts before automatic cleanup, then scans the cleanup catalog in the background even while Home is open, without rebuilding the visible meeting list
- same-version pending updates are only promoted to the installed state when their release identity matches the installed build, so refreshed packages with the same version still get a real install attempt when you launch them manually
- background auto-install and passive pending-update retry only run for true version upgrades, while an explicitly queued manual same-version update can still install once background processing becomes idle
- launch-on-login registration now resolves the installed `MeetingRecorder.App.exe` path from the running process instead of persisting a temporary `%TEMP%\\.net\\...` extraction path
- update repair now rewrites existing Desktop and Start Menu launchers to the canonical `Documents\\MeetingRecorder` bundle, repairs an existing pinned taskbar shortcut to the stable installed app/icon paths without creating a new pin, and quarantines older `Documents\\Meeting Recorder` or `%LOCALAPPDATA%\\Programs\\Meeting Recorder` roots if they are still present

If you still see the warning:

- wait a few seconds and try again once
- check Task Manager for a lingering `MeetingRecorder.App.exe` process
- if it is clearly stuck, end that lingering process and relaunch the app

### Outlook calendar fallback did not add attendees

The Outlook calendar lookup is best-effort.

What the current app does:

- it can use a matching Outlook appointment as a fallback title source
- it can also persist attendee names from that appointment into the session manifest and published transcript JSON when the meeting can be matched successfully, including post-publish backfill for meetings that were listed without attendee metadata
- it only binds to an already-running Outlook session and keeps the lookup best-effort, so the app no longer tries to spin up extra hidden Outlook automation sessions on its own
- it runs that Outlook read on a short-lived STA-bound lookup with per-day caching, concurrent-read coalescing, a restricted time-window query, cancellation for timed-out background reads, and temporary backoff after timeouts or other Outlook failures, so queue processing and live detection can keep moving if Outlook is unhealthy
- if Outlook is unavailable or the appointment cannot be matched confidently, recording and processing continue without attendee metadata

### Teams live attendee capture did not add attendees

The Teams live attendee capture path is also best-effort.

What the current app does:

- it only attempts live attendee capture while a Teams meeting is actively being recorded
- it uses Windows UI Automation against the visible Teams roster surface
- it merges discovered names into the active session manifest over time so they flow into the published transcript JSON later
- the behavior is controlled by the `Capture attendees from Outlook and Teams when available` setting in `Settings`

Common reasons no live attendees are captured:

- the roster/participants pane was never opened in Teams
- Teams did not expose the relevant participant elements through UI Automation on that machine
- endpoint controls or Teams updates changed the accessible UI structure

If that happens, the recording and transcript still complete normally; you just may not get attendee metadata from the live Teams roster for that session.

### The meeting recorded speaker audio but not the mic

Make sure `Enable microphone capture` is turned on in `Settings > General` before starting the next recording. You can also change it during an active recording from `Home` or `Settings`; the change applies from that moment forward and also becomes the new default for future recordings.

### Will this work with Zoom, Webex, or another conferencing app?

Usually yes for manual recording.

- The app captures system output audio and optional microphone audio through the normal Windows audio stack.
- That means manual recording is not limited to Teams or Google Meet.
- Assisted auto-detection supports Teams desktop, Google Meet, and calendar-matched Zoom Web calls. Native, unscheduled, or title-mismatched Zoom calls, Webex, and other conferencing apps should be started manually.

### Retry is disabled

Transcript regeneration will be unavailable when:

- the selected meeting has no matching work manifest and no usable published audio file
- the published audio file is missing or unreadable
- the session is already complete instead of failed

## 11. Managed-Device Notes

- No admin rights are required for normal use.
- No browser extension is required.
- No OneDrive dependency is required.
- CPU-only machines are supported.
- Model import exists specifically because some managed networks block public model downloads.
- Apps & Features can keep showing the MSI's original version even after a later CLI-driven update installs a newer app build.
