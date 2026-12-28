# Meeting Recorder

Meeting Recorder is a Windows-first, local-first desktop app for capturing meeting audio, generating transcripts with local Whisper models, and publishing structured outputs for downstream automation.

It is designed for people who need practical local meeting capture with predictable install and update paths:

- local audio capture
- local transcription
- optional microphone capture
- optional local speaker diarization
- lightweight install and update paths
- automation-friendly output artifacts

Legal notice: You are responsible for complying with applicable recording, privacy, employment, and consent laws and workplace policies in your location. Tell participants when they are being recorded and obtain consent where required. This app is not legal advice.

## App Shell

The app now uses a task-first shell with two main destinations in one visible segmented navigation strip:

- `Home` for the recording console: editable title, client/project, and key-attendee metadata, a live recording timer, the live audio graph, start/stop controls, quick microphone/auto-detect settings, and a compact capture-status well for the active loopback path
- `Meetings` for the recent-and-published meetings library, cleanup review, and bulk-safe work queue; single-meeting reading and maintenance open in a separate detail window via double-click or `Open Details`
- Background activity appears in a compact queue chip and the Meetings activity panel. Stale status is checked in the background; the app does not ask you to refresh an old failure. Needs attention is reserved for a useful decision such as setting up the local transcription model.
- `Meetings` exposes a single persistent `Process This ASAP...` lane for one queued or in-progress meeting at a time. You can mark it to run next, optionally bypass the normal `Light` live-recording pause for that one run, then clear or replace the request from detail or the context menu. The same request stays active through transcript, publication, and eligible speaker-labeling work, with plain `ASAP: transcript`, `ASAP: publishing`, or `ASAP: speaker labels remain` status. It never stops active capture or preempts transcription; with no recording active, only the app-owned speaker-labeling pass can be restarted safely. `Clear ASAP` only releases future priority and never cancels current work.
- When backlog exists, the Meetings processing strip exposes `Rush Backlog...` to defer speaker labels for this backlog or for future meetings too. It never interrupts recording or transcription; it can only restart the active app-owned speaker-labeling stage when capture is idle, while retaining safe transcript output for publication.
Capability setup is still first-class, but it now lives inside `Settings > Setup` instead of the primary navigation.

`Key attendees` is intentionally stored separately from the full raw attendee list. That keeps it useful as a searchable, user-curated field in `Meetings`, while Outlook and Teams enrichment can still upgrade short partial names to fuller matches when better attendee names are discovered.

Startup prioritizes an interactive `Home` shell while preparing the Meetings library in the background.
When an auto-started meeting ends, attendee enrichment now happens in the background processing queue instead of blocking the foreground stop action.

Maintenance and support actions live in the header instead of the main navigation:

- `Settings` for Setup, Recording, Processing, Files & Updates, and Advanced, with a dedicated full-width section button strip instead of the older clipped tab headers
- `Help` for About details, setup/help links, logs/data shortcuts, and release entry points

## What It Does

- Records system audio and optional microphone audio on Windows
- Supports manual recording for Teams, Google Meet, Zoom, Webex, and other conferencing apps that use the normal Windows audio stack
- Uses assisted auto-detection for Microsoft Teams desktop, Google Meet browser meetings, and calendar-matched Zoom Web calls when you turn it on
- `Settings > Setup` now includes a Teams integration probe that captures the current local detector baseline, checks whether the Teams third-party API candidate exposes anything beyond manual controls on this machine, promotes that path only when readable meeting state is actually available, and otherwise keeps the current local Teams detector as the fallback
- Transcribes recordings offline with local Whisper models
- Publishes transcript artifacts in Markdown, JSON, and ready-marker form for automation
- Makes title, project, key-attendee, and attendee metadata searchable from the Meetings workspace
- Lets you rename meetings, regenerate transcripts, split meetings, edit project metadata, and edit diarized speaker names from a focused meeting detail window, while merge and other multi-selection actions stay in the Meetings library context menu
- Shows each meeting's artifact or processing status in the library, including scheduled retries and work that needs attention. Cleanup suggestions and processing controls are available in the activity and review panel.
- Keeps cleanup recommendations in the separate Review surface. Navigating to a recommendation never archives, deletes, or reprocesses a meeting without the existing review and confirmation flow.
- Groups the Meetings context menu by `Open`, `Fix`, `Organize`, `Processing`, and `Danger Zone`. Multi-meeting actions stay under `Selected meetings`, show eligible/selected counts and the first block reason, keep archive recoverable, and reserve typed confirmation for permanent delete.
- Meeting details opens on a readable transcript. Select a speaker label to rename that identified speaker throughout the meeting; select a passage to correct its speaker or split it at a text boundary. Split passages retain their source timing, so they do not claim word-level timestamps. Meeting tools contains speaker evidence, suggestions, merge, Organize & Fix, archive, and the Danger Zone. Background refresh preserves open edits and asks you to finish them before loading changed data.
- Automatic protected cleanup uses verified recovery copies and current input checks. The legacy startup repair no longer changes published meetings outside that workflow.
- Missing or damaged source audio is reported in the affected meeting instead of adding an unactionable item to Needs attention. Earlier cleanup outcomes remain available in searchable history.
- Recovery can reuse earlier staged transcripts or a sufficiently complete merged recording. When the original source cannot be verified, the recovered transcript says so; existing transcript files and edits are never replaced by automatic recovery.
- If recovery is interrupted while saving, it can continue from verified staged files after the app restarts. A changed or conflicting file is left untouched.
- If only portions of a recording are usable, the app publishes an incomplete transcript, describes missing portions, and keeps system-audio and microphone portions separate. Times marked with `+` are relative to that portion. Open the recovered audio portions from the meeting details.
- Recovery portions remain available from their meeting but do not appear as separate meetings or enter automatic cleanup. Previously generated fragment transcripts remain on disk and are removed from the list only when their recovery history proves their origin.
- Promising cloud recovery files are copied only on a confirmed unmetered connection. Recovery stages at most one file per cycle, limits each file to 128 MiB and the local recovery cache to 1 GiB, and checks for 20 GiB of free space plus the remaining copy and receipt space on the cache drive. A copy stops and retries later if space falls short; metered or unknown connections also wait. Copies are verified and originals remain in place.
- For an incomplete recovery, idle maintenance can remove a staged audio copy after checking its receipt, transcript, hold, and the matching published audio. A cloud-only published copy may be temporarily downloaded for comparison on an unmetered connection when disk space permits. Its previous unpinned setting is restored and retried after interruption. Windows and OneDrive determine when local space is actually freed. Unchanged recoveries needing review or retaining documented gaps are reassessed during idle maintenance after one day, or sooner when observed evidence changes; reassessment does not by itself authorize deleting original audio.
- When an imported recording's expected OneDrive source path is not present on this PC, idle maintenance can preserve its local transcript snapshot in `Unverified recovery snapshots` inside the configured transcripts folder. The Markdown file identifies the import work folder and recorded source name, and the JSON file preserves the original snapshot. These are unverified alternatives, not complete or confirmed transcripts; compare them with other material before relying on them. This backup does not delete or authorize deleting the staged audio. Existing files are never overwritten.
- Idle maintenance revisits eligible legacy import work copies up to 128 MiB, two per pass. When an eligible copy differs from a synced retained recording, the app can keep a lossless difference if it saves at least 20%; it verifies an exact reconstruction before removing the work copy. A later processing request restores the original bytes while the retained recording and difference remain available. Both meetings' holds and linked transcript checks apply. Pending recovery protects its source from cloud expiry; work needing review is checked again and remains protected for the 60-day review period.
- Earlier staged transcripts and snapshots follow the same cloud download rules. Temporary transcript recovery copies have a separate 1 GiB limit and keep the same free-space reserve.
- Interrupted merges are restored only when receipts and verified archived copies establish that source meetings were lost. Intentional archives, healthy merged results, and ambiguous historical records remain untouched.
- Repaired published meetings now derive their displayed duration from the repaired merged artifact payload when that payload no longer matches the original work-manifest timing for the reused stem
- Can ingest dropped audio files such as phone voice memos and queue them for automatic transcription
- Can download or import Whisper models from inside the app
- Guides model setup with a recommended Whisper download path and an optional speaker-labeling checklist
- Checks GitHub releases for updates, can queue a manual install while background processing is active, and can retry a deferred downloaded update after restart when the app becomes idle

## Current Release

The current documented release line is **v0.3**.

## Installation Options

### Recommended for most users

- `MeetingRecorderInstaller.msi`

This is the preferred Windows installer for the current release flow, especially when a per-user MSI is more appropriate than a custom bootstrapper. The MSI installs the binaries under `%USERPROFILE%\MeetingRecorder`, which avoids OneDrive-synced Documents roots, adds a user-scope Start Menu entry, and leaves writable runtime data outside the installed files. A fresh MSI install now tries the recommended Standard transcription and Standard speaker-labeling downloads first, then offers first-install Advanced options to try Higher Accuracy or skip speaker labeling for now.

### Other supported install paths

- `Install-LatestFromGitHub.cmd`
  - script-based fallback when MSI installation is blocked by local security policy
- `Install-LatestFromGitHub.ps1`
  - direct PowerShell fallback for environments that allow signed scripts more readily than MSI or extracted ZIP installs
- `MeetingRecorder-v0.3-win-x64.zip`
  - manual extract-and-run fallback

Current installer/update authority:

- `AppPlatform.Deployment.Cli` is the only engine that writes or updates the managed install tree
- `Install-LatestFromGitHub.cmd/.ps1` are the canonical interactive bootstrap/update path
- in-app updates stay CLI-only even when the app was first installed through the MSI
- in-app updates now skip shell-shortcut repair during the silent apply path and relaunch the installed `MeetingRecorder.App.exe` directly instead of shell-launching `Run-MeetingRecorder.cmd`, which reduces Explorer-coupled security prompts on managed Windows laptops
- v2 in-app updates preserve the already-installed stable apphosts (`MeetingRecorder.App.exe`, `AppPlatform.Deployment.Cli.exe`, and `MeetingRecorder.ProcessingWorker.exe`) and update the mutable DLLs, assets, scripts, and manifests around them
- update packages are downloaded and staged under `%LOCALAPPDATA%\MeetingRecorder\updates` instead of the user Downloads folder, then fully validated before the app is asked to shut down
- legacy single-file installs that do not have the v2 `bundle-layout.json` marker require a one-time MSI or bootstrapper reset before in-app updates resume
- current releases no longer ship the deprecated EXE launcher; MSI, ZIP, and the command/bootstrap scripts are the supported install assets
- the default self-contained release now ships the WPF shell as a loose apphost plus `MeetingRecorder.App.dll`, `.deps.json`, and `.runtimeconfig.json`; the deployment CLI, worker, scripts, and product manifest remain external sidecars in the bundle
- the portable/installer bundle now copies the full processing-worker publish output, including `MeetingRecorder.Core.dll` plus the worker `.deps.json` and `.runtimeconfig.json`, so queued sessions can still publish after restart instead of crashing on a missing sidecar dependency

## Runtime Model

Meeting Recorder supports two storage modes:

- Portable mode
  - writable data lives beside the extracted app bundle
- Managed per-user mode
  - the install is managed separately from writable runtime data
  - published outputs default to `Documents\Meetings\Recordings` and `Documents\Meetings\Transcripts`
  - config, logs, work artifacts, and models stay outside the installed app files
  - current managed runtime data lives under `%LOCALAPPDATA%\MeetingRecorder`
  - after a complete meeting publishes successfully, the app can prune redundant raw and processing files when a matching published recording exists. Incomplete and protected recovery sessions retain their source files and work artifacts.

For newer managed installs, the app can also migrate prior portable data forward on first launch when appropriate, so an install update does not appear to lose earlier recordings or transcripts.

## Core Features

### Recording

- Manual Start and Stop controls
- Auto-detection for Teams desktop, Google Meet, and calendar-matched Zoom Web calls, on by default for new installs and still reset off once for older configs that predate the security-prompt migration so existing users can opt back in deliberately
- Active-meeting continuity is identity-gated and title-owned: compatible local evidence continues the original session; unknown or different evidence receives one visible 90-second grace, then finalizes that original session without renaming it. A different specific meeting must remain stable for the normal 20-second admission window before it can start as a separate session. A manual stop remains final; post-publish review-only healing records a local expiring recommendation without changing meeting artifacts.
- Google Meet detection now relies on explicit browser titles plus endpoint render activity, so a visible Meet window can still be recognized without inspecting browser tabs or per-app audio sessions
- Windows render audio probing now also uses a short timeout and backoff window, so a hung Core Audio query cannot stall supported-call detection for minutes before an auto-started Teams meeting is noticed
- Teams render probing now gives each scan up to `1.5 s` and retries after a `15 s` cooldown when one pass is slow, while avoiding per-app session attribution on endpoint-protected machines
- Windows audio-session probing now merges both the default multimedia and communications render endpoints, so Teams auto-start can recover when meeting audio moves onto a Bluetooth headset or other communications-only output after the original speaker path drops
- Windows render audio probing now reads endpoint peak levels only and does not enumerate per-app Core Audio sessions, reducing endpoint-protection prompts from service-hosted Windows audio sessions such as `svchost.exe`
- Window-based meeting detection now avoids resolving visible-window process names; it uses supported window classes and titles instead of cross-process PID lookups, so service-hosted browser or Teams shell windows cannot trigger protected `svchost.exe` process-memory prompts
- Recording start now checks for at least `1 GB` free on the work drive before opening audio chunks, and app/worker logging is bounded and non-fatal so low disk space surfaces as a controlled recording warning instead of escalating into Windows Error Reporting
- Live recording loopback capture now also prefers the active communications render endpoint when meeting playback is routed there, so recorded meeting audio is less likely to flatten out while only microphone room pickup remains
- Live recording now keeps a readable capture timeline that records which loopback endpoint was selected, when the app swapped endpoints, and whether a loopback fallback or swap failure happened during the session
- While a recording is live, the app keeps reevaluating the preferred render endpoint and can hot-swap loopback capture in place when Windows moves meeting playback to a better device, preserving earlier chunks and continuing the same session without a stop/start restart
- When a live loopback or microphone capture client dies unexpectedly, the recorder now closes the orphaned segment at the actual stop time, reopens capture in place on the best available endpoint, and avoids running the old and new Windows audio clients at the same time during a swap
- Auto-detection now treats active Windows render audio as endpoint-level evidence instead of attributing it to a likely process, meeting window, or browser tab
- Google Meet auto-start now prefers an explicit active `Meet - ...` browser window with render activity and no longer depends on browser render-session metadata
- Google Meet auto-start still begins immediately when active browser-family audio is present; quiet-start debounce requires audio attributed to Google Meet or an unavailable audio probe, so a silent stale `Meet - ...` window cannot create repeated sessions
- Specific quiet Teams desktop meetings can auto-start after the same named meeting window remains visible for 20 seconds only when audio is attributed to Teams or the audio probe is unavailable; generic Teams and Google Meet shells also require attributed app or tab audio even when unrelated endpoint audio is active
- When several different specific Teams windows remain visible, endpoint-wide audio alone no longer chooses one arbitrarily: idle auto-start is suppressed, while an already active Teams recording continues only while captured loopback audio remains active
- Teams auto-detection now also recognizes newer in-call window titles that only show the attendee or meeting name without a visible `| Microsoft Teams` suffix, so quiet one-on-one and newer Teams call surfaces can qualify for the same sustained quiet-meeting auto-start; an email-only Teams account shell still requires audio attributed to Teams and cannot borrow unrelated endpoint playback
- Teams session titles now omit the trailing organization and signed-in email that Teams adds to some call-window captions, while preserving `|` characters that are part of the meeting name
- Teams auto-detection now ignores unrelated browser pages that merely mention Microsoft Teams in the title, prefers a specific live call title over the generic `Sharing control bar` continuation shell, and no longer lets generic/search/sharing-control-bar live surfaces borrow a nearby Outlook calendar title during detection
- Zoom Web auto-detection requires an overlapping Outlook event with Zoom join evidence, an exact match between the event subject and a visible Chromium window title, and active endpoint audio; it does not inspect browser tabs, URLs, processes, or UI Automation trees
- A specific Teams desktop meeting with live Teams audio attribution now also outranks a stale Google Meet browser candidate that no longer has attributed Meet audio, so an old Edge Meet tab cannot steal auto-start after you switch the real call over to Teams
- Auto-started Teams recordings no longer treat a stale same-title quiet window as a forever-positive signal; instead they use a bounded quiet grace period before auto-stop, matching Teams shell/chat surfaces still need recent Teams render activity, and the pinned Teams sharing control bar is treated as a continuation of the already active specific meeting so live screen sharing does not fragment one call into repeated stop/start sessions
- When a validated official Teams path is enabled, stale same-title Teams shells also stop refreshing continuity once the official lookup reports that no current meeting is active, but a current official match can still preserve the bounded quiet grace period during real low-audio patches
- Google Meet continuity now normalizes title variants that share the same Meet code, so browser captions like `...and 1 more page`, `...Work - Microsoft Edge`, and `...Camera and microphone recording...` stay attached to one live call instead of being treated as separate meetings
- Named Google Meet continuity also ignores changing Edge tab-count and profile decoration, and endpoint-only Teams windows cannot replace an active Meet unless Teams-specific audio or official meeting evidence confirms the handoff
- Account-decorated `Sharing control bar` windows remain continuation-only surfaces: they can sustain an active Teams call but cannot start a standalone recording
- Google Meet continuity now also treats browser share-surface titles such as `meet.google.com is sharing a window.` as part of the active call when the session is already pinned to a specific Meet meeting, which prevents screen sharing from prematurely aging an auto-started recording into auto-stop
- Active Google Meet recordings tied to a specific Meet code or named `Meet - ...` title now get a bounded auto-stop grace period when the Meet window is temporarily obscured and detection only sees a weak Teams chat or navigation surface, including up to three minutes when the current audio probe is silent, without resetting the positive-signal clock forever
- When microphone capture is enabled, the publish pipeline now reduces low-level mic bleed, short-lag correlated speaker bleed, and longer `80-400 ms` speaker pickup that shows up as delayed room echo when the mic can hear meeting audio from speakers
- When microphone capture is enabled, the app can now also hot-swap to a better default Windows microphone device during a live recording, preserving earlier mic chunks in the same session instead of requiring a manual stop/start restart after a headset or dock microphone change
- Microphone hot-swap now treats Windows default-role flips on the same physical input as the same active capture, so secure laptops do not repeatedly reopen WASAPI just because one microphone appears alternately as the multimedia and communications default
- If an auto-started recording is first classified from stale Google Meet browser evidence and a stronger Teams in-call window appears afterward, the app now reclassifies that live session in place instead of stopping and starting a second recording
- Manual recordings now keep assisted detection running in the background, so a session you started yourself can still reclassify in place when a stronger Teams or Google Meet meeting window appears later without opting that session into auto-stop
- Manual recordings now also switch in place when a clearly different specific Teams or Google Meet call takes over later, even if the replacement audio attribution is only medium-confidence, and the stale old title draft is reset to the new detected meeting title
- Manual recordings now also adopt a quiet specific Teams meeting when the detector still has matched Teams audio-session evidence at `peak=0.000`, so a live Teams call can replace a stale manual title even before Teams render audio climbs back above the normal auto-start threshold
- If a live manual-to-meeting takeover signal is currently good enough to reclassify but the persisted session still has not switched yet, the `Home` pending stem now reflects the detected meeting platform immediately and the stop/live-metadata paths retry that reclassification before publish so the output does not stay stuck on `manual`
- An active auto-started Teams recording now ignores weak unrelated Google Meet browser candidates during quiet patches, so a stale Meet tab can no longer trigger repeated stop/start churn on the live Teams call
- Auto-stop when meeting signals disappear
- Auto-stop now surfaces a live countdown on `Home` for auto-started sessions and switches immediately into an `Auto-stopping` state when the timeout expires, so controls disable before background finalization finishes
- Once that countdown is visible, weak quiet-continuation signals no longer silently reset it; a real resumed meeting signal, or the same specific Teams meeting with current Teams audio attribution, clears the countdown and keeps the recording alive
- A quiet Teams meeting with the same specific title can now also preserve the current session when Teams attribution still points at that meeting, or when Teams audio attribution is temporarily unavailable because the audio probe timed out but recent captured audio activity still shows the call is live, reducing false session splits during one-sided speaking stretches and brief audio-probe hiccups
- Continuity handling for quiet patches, compact-view surfaces, and sharing-control surfaces in Teams
- Teams chat-thread playback surfaces are now deprioritized so recording playback is less likely to auto-start as if it were a live meeting
- Bare Teams shell or navigation titles such as `Chat | Microsoft Teams` and `Activity | Microsoft Teams` are now ignored safely instead of crashing the background detection loop
- Lingering Teams background processes or weak process-only signals no longer keep an auto-started recording alive after the actual meeting window disappears
- The hidden in-app activity feed now keeps only a rolling bounded view, disables its WPF undo stack, and skips scroll work while hidden, so frequent detection reclassification messages cannot destabilize the UI thread; the file log remains complete
- Live audio activity graph during active capture

### Transcription

- Offline Whisper transcription through a separate worker process
- Support for downloadable and imported local ggml Whisper models
- Determinate download progress when the remote asset reports size
- Re-generate transcript action for failed or stale sessions

### Meeting Management

- Meetings opens to all meetings, newest first, with search and `Processing` and `Needs attention` filters above the list. `View options` retains custom grouping and sorting; activity, imports, cleanup, and recovery are available in the activity and review panel.
- Meetings workspace now publishes the current list first, then loads cleanup suggestions and recent attendee backfill in the background so the tab stays responsive on larger histories
- Recent ended sessions that are still queued, processing, finalizing, or failed in the work queue now remain visible in `Meetings` even before publish artifacts land
- If the app restarts after a crash while a live recording manifest is still open or only captured the first chunk paths, startup now rediscovers recoverable raw chunks from the session folder, seals stale raw-chunk sessions, requeues them, and keeps them visible for normal processing instead of leaving the meeting hidden or truncated in the work folder
- Published audio/transcript artifacts now win over stale queued imported-source reprocessing manifests, so already-published meetings stay openable instead of regressing to false `Queued` / `Missing` rows
- Imported-source reprocessing manifests now also collapse back onto the original published-audio stem when they point at the same meeting, so `Meetings` does not show a second near-duplicate row just because a retry manifest used a slightly different title string
- Published meeting list with project tags, status, duration, compact local-time timestamps, compact artifact actions, and recommendation badges
- Grouped browsing now opens the first visible group by default, keeps other groups collapsed initially, and exposes quick `Expand All` and `Collapse All` controls
- Separate meeting detail window showing readable transcript paragraphs from JSON sidecars with Markdown fallback, while preserving raw JSON segments for structured processing, plus meeting facts, attendees, recommendation badges, transcript model metadata, speaker-label state, the persisted detected audio source summary, and collapsed capture diagnostics
- Recommendation badges for likely cleanup actions directly in the meeting list
- Dedicated cleanup recommendation review area for bulk apply, dismiss, and open-related flows without leaving the Meetings workspace
- Per-meeting context menu for opening details, artifacts, archive, delete, rename, retry, split, and speaker-label maintenance actions
- Rename published meetings while keeping artifacts aligned
- Merge multiple meetings into one queued transcript job
- Split one meeting into two queued transcript jobs
- Apply or clear a simple free-text project value for one meeting from the detail window
- Speaker-name editing for diarized transcripts
- Manual context-menu actions for archive, permanent delete, reprocessing, split, merge, and related meeting maintenance
- Suggests adding missing speaker labels when the diarization model bundle is ready and the transcript can be upgraded safely, and suggests repairing existing speaker labels when a published JSON sidecar shows an unusually large, fragment-heavy speaker distribution
- One-time historical review flow with `Review Suggestions` and `Apply Safe Fixes`
- Safe cleanup work uses a persisted scheduler ledger. It keeps the current worker limit, pauses during live recording, alternates one low-priority cleanup item after normal work during the day, and clears up to five-item bursts in the configured overnight window. The scheduler runs even when Meetings is not selected, but dispatches only from a current completed full refresh: fast, stale, canceled, or replaced scans can update the display but cannot make a change. Each item rechecks the current catalog and work-plan permission before it starts. The banner separates active, queued, retryable-failed, disabled, and manual-review work, then shows the latest batch capacity or blocker reason. Every active cleanup manifest is reconciled against the live queue; unreadable or missing manifests become explicit manual review rather than guessed completion. A configured local speaker-labeling bundle enables deferred speaker labels during the one-time migration; you can opt out in Settings.
- Explicit or cleanup-triggered `Add Speaker Labels` and `Repair Speaker Labels` jobs bypass `Deferred` or transcript-only scheduling for that one repair attempt, then return to the configured background policy
- Library/detail workflow where the Meetings tab stays focused on browsing, queue status, artifact shortcuts, and cleanup review, while the owned detail window handles transcript review and one-meeting maintenance

### External Audio Import

- `Add Audio Files` from the `Meetings` workspace for explicit import review before queueing
- Drag and drop supported audio files onto `Meetings`
- Edit the inferred title, local start time, and optional project before queueing
- Original source files stay in place by default
- Optional `Settings > Files & Updates > Import Inbox` scans one configured local folder for batch audio; it keeps sources in place by default and can archive queued or move terminally unreadable Inbox-receipted files only when separately enabled
- External audio enters only through reviewed Add Audio/drag-and-drop or opt-in Import Inbox intake
- No automatic scan of the configured recordings folder; published recordings never re-enter processing as imports
- Retry suppression for unchanged failed imports so the app does not loop forever on a bad file

### Updates and Deployment

- GitHub-backed release checks
- Manual update check and install controls in the app
- Idle auto-install support
- Automatic GitHub update checks on app startup and app shutdown when update checks are enabled
- Pending downloaded update retry after restart when the app could not install immediately
- `Settings > Files & Updates` can now download and queue a manual install while background processing is active, then surface `Install Now Anyway` as an explicit override; live recording remains a hard install block
- CLI-only update apply flow for MSI, EXE, script, and ZIP-origin installs
- In-app update asset selection now ignores bundled model and diarization ZIP assets on the GitHub release and only downloads the versioned `MeetingRecorder-v<version>-win-x64.zip` app bundle for apply-update handoff
- In-app update downloads now reject non-app release assets before download, validate the downloaded app ZIP name, size, and ZIP readability before persisting it under `%LOCALAPPDATA%\MeetingRecorder\updates`, clear stale pending-update config that points at missing or non-app assets, and preflight the ZIP again before asking the running app to shut down
- In-app updates now require the v2 `bundle-layout.json` marker and existing stable apphosts before self-update; legacy single-file installs show a one-time MSI/bootstrapper reset path instead of attempting a fragile self-rewrite
- `Settings > Files & Updates` now separates local install facts from release-package metadata: `Current Installation` shows the actual installed-on timestamp and install footprint from the local install, while installed package published-at and package size are shown when managed install provenance has trusted package metadata or after the first successful `UpToDate` GitHub check backfills those fields for an older or MSI-origin install that arrived without provenance
- In-app update handoff now resolves `AppPlatform.Deployment.Cli.exe` from the installed app directory via the running process path, and relocates legacy installs to `%USERPROFILE%\MeetingRecorder`
- Launch-on-login registration now also resolves `MeetingRecorder.App.exe` from the installed app directory via the running process path, so Windows startup targets the canonical managed install root
- Background publish processing now resolves `MeetingRecorder.ProcessingWorker.exe` from the installed app directory via the running process path, so queued sessions publish from the canonical managed install root
- Managed install repair now restores the required worker sidecar payload if any of those files are missing from an existing install, instead of only checking for the worker `.exe`
- CLI-driven updates now repair existing Desktop and Start Menu launch surfaces and quarantine both legacy `%USERPROFILE%\Documents\MeetingRecorder` roots plus the older `%USERPROFILE%\Documents\Meeting Recorder` alias, so stale launchers do not keep pointing at a missing apphost after update
- Same-version pending updates are only cleared when their published-at and asset-size identity matches the installed build, so rebuilt releases can still replace older binaries that report the same semantic version when you install them manually
- In-app update comparison now resolves the installed package published-at and asset-size identity only from trusted managed install provenance, so stale `%LOCALAPPDATA%` config cannot keep advertising a freshly reinstalled same-version build as newer
- Background auto-install and passive pending-update retry are limited to true semantic-version upgrades, while an explicitly queued manual same-version install can still apply once background processing becomes idle
- If the processing worker crashes inside optional speaker labeling, the queue now stamps that manifest with an internal skip-label override, retries it once without diarization, switches future speaker labeling back to `Deferred`, persists a durable per-session transcript snapshot before speaker labeling begins, repairs older stale post-transcription sessions on startup, and prioritizes those already-transcribed repaired sessions ahead of untouched queue items so audio and transcript publishing can still complete instead of leaving meetings stranded in the backlog
- If source-audio preparation cannot build a usable WAV, the worker now marks the manifest `Failed` instead of leaving it `Queued`; when microphone merging fails but loopback audio is still readable, the merge falls back to loopback-only audio so transcript publishing can continue
- `Settings > Advanced` now exposes `Background processing mode` (`Light`, `Balanced`, `Fast`, `Maximum`), `Speaker labeling mode` (`Deferred`, `Throttled`, `Inline`), and `Processing speed profile` (`Normal`, `Transcript only`, `Overnight transcript only`) so you can trade backlog drain speed against overall machine responsiveness. Each background-mode dropdown label includes the current PC's transcription and speaker-labeling thread budget.
- Background processing workers now launch at reduced OS priority in every processing mode so transcript jobs yield to foreground work. The default performance profile is `Light` plus `Deferred`, which also pauses new background queue work while a live recording is active, caps worker thread usage, and lets audio/transcript publish finish before optional speaker labeling. `Maximum` skips the live-recording pause and caps local work at up to 12 transcription threads and 6 speaker-labeling threads while still keeping worker processes below normal priority.
- `Settings > Processing` has five explicit backlog profiles. New installs start at `Normal` (one staged worker); `Transcript-only drain`, `Overnight acceleration`, `Idle-capacity acceleration`, and `Overnight + idle capacity` enable only their named future-admission behavior. Existing installs retain their prior combined behavior once. `Transcript only` skips automatic speaker labeling, publishes audio/transcript artifacts first, and allows up to two transcript-only workers at once. `Overnight acceleration` keeps transcript-first staged barriers, then runs eligible speaker-label work within the configured local window (up to three transcript workers and one later-stage worker). An Idle-capacity profile may allow up to two transcript workers only after three local aggregate CPU samples stay below 55% while verified AC power is connected; high use, battery/unknown power, recording, sampling failure, or no backlog keeps new staged launches at one worker. When an explicitly enabled and successfully tested DirectML label route also has three low opaque GPU-utilization samples, one additional diarization worker may run with a CPU-only per-worker config; the normal worker remains the sole possible DirectML job. Missing, busy, or invalid GPU counters keep the normal single-worker path. The sampler reads no adapter, engine, process, or user identity, persists no samples, sends no telemetry, and never stops an active worker. Optional speaker labeling runs in a bounded helper process: after 45 minutes only the native label pass is stopped, the existing transcript still publishes, and the meeting reports manual review instead of leaving the queue stuck. Repairable PCM WAV headers are normalized only in a temporary copy; source recordings are never rewritten.
- Experimental transcription and diarization replacement backends are available in `Settings > Advanced` as user-provided local CLI providers. The worker probes the configured executable with `--probe`, persists the result, passes prepared WAV/transcript files through `{audioPath}` and `{transcriptPath}` placeholders, expects current `TranscriptionResult` or `DiarizationResult` JSON on stdout, and falls back to built-in Whisper.NET or Sherpa providers until the selected CLI has a successful matching probe.
- `Deferred` publishes audio and transcripts first and leaves `Add Speaker Labels` for later. Legacy automatic speaker-labeling configs are migrated back to `Deferred` once to avoid endpoint prompts; after that migration, saving Settings preserves explicit `Throttled` and `Inline` opt-ins.
- The shell now exposes queue-state visibility for that throttled backlog: the header chip stays visible whenever backlog exists, and the Meetings processing strip shows pause reasons such as `Paused by live recording`, the active item, current stage, elapsed processing time, and approximate per-item plus overall queue ETAs. Native diarization writes content-free heartbeats with its selected route, candidate pass, input duration, and memory footprint; until it has a reliable completed-pass estimate, the UI shows `ETA learning` rather than a false countdown. When only persisted queued/processing rows are available, the shell still surfaces the backlog and labels the ETA as unavailable until the live worker snapshot reconnects.
- When one meeting is marked `ASAP`, that same header chip and Meetings strip call out the rushed title, whether it bypasses the live-recording pause rule, and whether an eligible speaker-labeling pass remains. The request stays persisted through transcript, publishing, and eligible labels, then clears only after completion, a terminal failure, an unavailable meeting, or an explicit clear. Neither ASAP nor `Rush Backlog...` stops capture or transcription; only an app-owned speaker-labeling pass may be restarted while no recording is active, and its saved transcript snapshot is retained for publication. `Clear ASAP` releases only future priority; it never cancels an active pass.
- Startup and pre-worker maintenance now clean up stale unlocked temp files under `%LOCALAPPDATA%\\Temp\\MeetingRecorderDiarization` and `%LOCALAPPDATA%\\Temp\\MeetingRecorderTranscription`, including a one-time more aggressive recovery pass after upgrade so orphaned worker temp files do not keep filling the disk
- Successful publishes now also normalize the session manifest onto the retained published audio, prune raw capture chunks from the work-session `raw` folder, and delete redundant bulky `processing` files when a matching published recording exists. Startup reclaims the same work-cache artifacts from older already-published sessions so `%LOCALAPPDATA%\\MeetingRecorder\\work` does not grow without bound.
- Startup now also archives superseded imported-source reprocessing work folders under `%LOCALAPPDATA%\\MeetingRecorder\\maintenance\\archived-imported-source-work` when the original published transcript artifacts already exist, so false backlog rows do not keep reappearing in `Meetings`
- Meeting detection now runs its heavy window/audio scan off the WPF dispatcher, skips overlapping scans instead of stacking them, and bounds both browser-tab inspection and audio-session probing so supported-call detection no longer freezes the shell or wait minutes for one stuck probe to finish
- Non-urgent Meetings refreshes are now coalesced while `Home` is active or a recording is still live, then caught up automatically when `Meetings` becomes visible again, so config saves and stop-time publish no longer interrupt typing or start/stop transitions
- The Home screen now uses a wider full-canvas recording layout that stretches across the available tab width, keeps the quick settings underneath the main console, and uses fixed toggle widths so the setting cards do not resize when states change
- A second launch now waits briefly for a winding-down prior instance before it reports that the app is still running
- MSI, ZIP, curated model downloads, and command bootstrap release assets

## Reusable Platform Layers

The repo now has a reusable app-platform slice that future desktop apps can consume before it is moved to its own repository:

- `AppPlatform.Abstractions`
  - neutral app manifest, release-channel, install-layout, shell-integration, settings, and about/support definitions
- `AppPlatform.Configuration`
  - generic config-store and live-config contracts for JSON-backed desktop settings
- `AppPlatform.Deployment`
  - reusable install/update orchestration, release-feed download logic, shortcut repair, bundle integrity validation, install provenance persistence, and bundle apply helpers
- `AppPlatform.Deployment.Cli`
  - canonical install/update command runner used by script wrappers and in-app update handoff
- `AppPlatform.Deployment.WpfHost`
  - shared WPF host layer reserved for branded installer/update shells
- `AppPlatform.Deployment.Wix`
  - reusable WiX packaging assets and per-user install conventions
- `AppPlatform.Shell.Wpf`
  - reusable shell resources plus shared Settings and Help host windows
- `MeetingRecorder.Product`
  - Meeting Recorder product adapter: manifest, shell registrations, about/support content, and install-layout ownership

Meeting Recorder still owns:

- product branding
- Home, Meetings, and Settings-hosted setup workflows
- app-specific config schema and defaults
- meeting-processing logic
- product-specific installer/release URLs and guidance

## Supported Inputs

### Conferencing apps

- Microsoft Teams
- Google Meet
- Zoom
- Webex
- Other conferencing apps that use standard Windows playback and microphone devices

Manual recording works more broadly than assisted auto-detection. Auto-detection supports Teams desktop, Google Meet browser heuristics, and Zoom Web only when an active Zoom calendar event exactly matches the visible browser title and endpoint audio is active.

### Imported audio

The external audio import flow accepts these source formats:

- `.wav`
- `.mp3`
- `.m4a`
- `.aac`
- `.mp4`

The recommended path is explicit import from `Meetings > Add Audio Files` or drag/drop onto the `Meetings` surface. File extension only permits review: Meeting Recorder accepts a source only after its local transcription preparation stack can read and normalize it. The dense review well shows source method, duration, status, source-retention promise, and next recovery step. `Queue Valid` snapshots only eligible rows; `Retry Selected` rechecks without changing its source; `Skip Duplicate` and `Remove Selected` remove only the review row; `Open Inbox` and `Open Settings > Setup` navigate to their owning surfaces. The read-only probe detects locked/changing, empty/short, unsupported-codec, decode, and resource failures before queueing; it never downloads a codec or changes the source. If transcription setup is not ready, Queue Valid still preserves its verified app-owned work copy and pauses it; after Setup is fixed, choose `Resume Blocked Imports`. No worker starts before that explicit action. Speaker labeling remains optional and never blocks transcript publication. Before an imported item reaches the processor, its app-owned staged copy and probe receipt are rechecked; the processor never falls back to the original file. On restart, verified queued work resumes once, while missing/changed work remains available for recovery and complete published artifacts do not reappear as backlog. Imported outputs use the edited date/title plus a stable session suffix so same-name imports stay distinct. For batch intake, `Settings > Files & Updates > Import Inbox` is disabled until you opt in; it scans only top-level supported files, never recurses, and leaves the original in place unless you separately enable its Inbox-only Archive or terminal-unreadable Error policy. Terminal Inbox failures remain locally suppressed for that unchanged observation; locked/changing sources retry with bounded backoff. The configured recordings folder is output-only and is never scanned for import.

The review notice states that copying is local, original files stay in place,
and the user remains responsible for recording consent. Screen-reader names
describe import actions and the selected row; keyboard focus moves to a newly
added review row. Full local paths stay out of review status and published
import provenance.

## Outputs

For a successful transcript run, the app publishes:

- final meeting audio
- Markdown transcript
- JSON transcript
- ready-marker file for automation

For newer managed installs, the default published locations are:

- `Documents\Meetings\Recordings` for final audio
- `Documents\Meetings\Transcripts` for Markdown transcripts
- `Documents\Meetings\Transcripts\json` for transcript `.json` and `.ready` sidecars

When available, the published transcript JSON now also carries durable meeting metadata such as:

- attendee names gathered from persisted meeting data, including Outlook calendar attendee metadata when a meeting can be matched to an appointment
- attendee names gathered live from the Teams roster UI during an active Teams recording when that roster is exposed through Windows UI Automation
- cached Outlook no-match results for unchanged historical meetings so repeated Meetings-tab opens do not rescan the full backlog every time
- an optional user-edited project name that is also persisted in the meeting manifest and Markdown transcript
- the compact detected audio source summary that won the meeting classification, including the app plus the matched meeting window or browser tab when available
- a persisted loopback capture timeline describing the chosen endpoint, endpoint swaps, fallback events, and stop-time capture summary
- the transcription model file name used for the transcript run
- whether speaker labels were present in the transcript

The ready-marker is the completion signal intended for downstream tools such as Power Automate.

Automatic cleanup tracks pending, queued, processing, completed, failed, and manual-review work in a durable ledger. High-confidence archive, merge, transcript regeneration and speaker-label actions require verified local backups and 512 MB of free space after copying. Interrupted archive and merge work is restored on startup; conflicting newer files are kept and originals are placed in the recovery folder. Use **Restore Automatic Backup** on Meetings to recover a saved copy. Recognized temporary failures retry after 1, 5 and 30 minutes, subject to safety checks; uncertain or exhausted work remains available for review. Historical summary work is excluded from cleanup counts.

Cleanup can discover and dispatch safe work while Home is open. It respects the configured worker limits, pauses for recording and recovery, and runs one cleanup item at a time during ordinary daytime use. Cleanup Review shows items needing attention by default; select **Show all suggestions and automatic work** to see the rest. Fixes with incomplete recovery files, and speaker-label suggestions with unreadable transcript segments, require review instead of entering the automatic queue. Automatic merge receipts use bounded, filesystem-safe identifiers.

At each idle opportunity, published-audio retention gets a turn before another cloud recovery copy can be queued. The rotating playback scan checks larger locally available files earlier, including recordings linked to work sessions, within its time budget, and verifies eligibility before requesting removal. Below 48 GiB free, it checks more often and can request local eviction of eligible recordings over 30 days old even if their transcripts were verified more recently; cloud copies follow the existing 120-day policy. When pressure starts, the scan can return to the start of its priority order at most once per day, then continues rotating. The work scan checks incomplete published recoveries earlier and still revisits other sessions. When the work drive has less than 20 GiB free, new optional automatic cleanup batches, cloud recovery copies, and staged audio-recovery retries wait while active work finishes; transcript-only recovery remains eligible. Deferred work resumes when the work drive has at least 20 GiB free. An unavailable work-drive measurement also pauses new automatic batches and recovery retries.

For an incomplete split recovery with a matching session manifest and verified transcript, retention can request local eviction of synced playback on the same schedule. Its cloud copy remains protected while the recovery has gaps. Holds and mismatched recovery coverage prevent that request.

Idle maintenance resumes an unfinished, bounded batch of proven duplicate recovery audio at the next eligible opportunity after one minute. It still checks the transcript, retained copy, and any holds before reclaiming each file; copies awaiting cloud availability keep the longer retry interval.

Eligible recordings blocked by disk space, the known missing-RIFF-header error, or the known partial-transcript timing error can retry during idle time using checkpointed audio parts. Recovery verifies its inputs and available space, preserves existing meeting files, and resumes completed parts after an interruption. A recording with missing or uncorroborated timing is labeled incomplete. Unknown manifest data or earlier unowned recovery work is kept for review rather than overwritten; an empty old recovery folder is left in place and does not block a retry.

If a tiny final capture file belongs to a malformed group just after the recorded end, the app keeps that file and marks the track timing uncertain instead of assigning the file a guessed time. Larger or otherwise inconsistent groups wait for review.

When failed audio reaches the low-space expiry threshold, a capture file created or modified after its review began keeps the whole batch. Published work audio is removed as a duplicate only when each removed file matches the retained playback; a matching merged file alone does not prove the original chunks match.

For eligible imported work, idle maintenance can compare a cloud-only retained source of up to 128 MiB on an unmetered connection when recovery space is available. It verifies the linked transcript and both meetings' holds, then keeps either an exact-copy receipt or a verified lossless difference so the staged input can be restored. It handles only one cloud source at a time and waits for OneDrive to return local allocation near its earlier level before admitting another. A later user pin, changed source, unavailable transcript, or interrupted operation is respected and retried or held for review. An unpin request is not a guarantee that OneDrive has freed the local bytes.

If an imported-work cleanup fails, the diagnostic log records the maintenance phase and numeric error codes without recording meeting names, file paths, or exception messages. If a protected comparison stops, its phase identifies the safety check that deferred it. A cloud comparison can continue if OneDrive clears the unpinned flag while loading the source, but stops for a later pin or unavailable pin state; the recorded unpin intent is restored afterward.

Split-meeting cleanup keeps the normal two-minute merge limit. It can bridge up to five minutes only for Teams fragments whose preserved manifests contain the exact same specific meeting title and window identity, with at least one fragment no longer than three minutes; longer recurring calls remain separate.

Meeting list refreshes, cleanup analysis, and dropped-audio import are metadata-first for OneDrive-backed folders: the app uses manifest end times when available and skips offline audio files so Files On-Demand placeholders stay dehydrated. OneDrive metadata checks temporarily expose Windows cloud-placeholder attributes on the checking thread, then restore its prior mode; synced and local-content checks still fail closed if placeholder state is unavailable. The meeting list does not open OneDrive audio solely to calculate duration; older recordings without an end time may show no duration.

The Meetings tab also exposes a separate manual `Delete Permanently` action from the meeting context menu. That path is irreversible, requires typing `DELETE` to confirm, removes the published audio and transcript artifacts, and also removes the linked session work folder when one still exists.

## Model and Diarization Notes

- A valid local Whisper model is required for transcript generation
- Diarization is optional and remains best-effort
- Speaker diarization now runs inside the local worker through `sherpa-onnx` using an optional diarization model bundle
- Speaker diarization automatically estimates anonymous speakers from voice embeddings. It starts with the default clustering threshold, retries lower thresholds when voices collapse below two supported speakers, retries progressively higher thresholds when clustering over-segments, and runs a merge rescue for acoustically similar over-split clusters before deciding an over-segmented catalog is unsafe. It still skips bad labels instead of publishing unusable speaker catalogs, and it drops tiny fragment-only speaker IDs from the published catalog. Already-published meetings with a suspicious speaker explosion can be queued for `Repair Speaker Labels`; the repair seeds the worker with the existing transcript text stripped of old labels so it re-runs diarization without full retranscription.
- `scripts\Analyze-Diarization.ps1` provides a local calibration loop for known examples: point it at a transcript JSON sidecar, pass `-ExpectedSpeakerCount 2`, and it reports safe label counts/run counts without printing transcript text or modifying manifests. The expected count is a test-pass condition for evaluation, not an input to normal diarization.
- `scripts\Test-DiarizationFixture.ps1` provides a faster no-deploy replay for tuning the cluster-merge stage against known examples. Pass the published transcript JSON, the matching work manifest when available, and an expected count used only as an assertion; the script runs one focused test and reports before/after speaker counts without launching the app, worker, installer, or mutating meeting files.
- `scripts\Test-DiarizationFullAudioFixture.ps1` provides the slower no-deploy end-to-end fixture probe for examples that do not already have speaker turns. It copies the persisted transcript snapshot into a temporary session, references the full source audio read-only, clears only the temporary skip-speaker-labeling override, writes recordings/transcripts under a `probe-output` folder, can hash protected published artifacts before and after the run, and can assert expected speaker names when `-EnableSpeakerNameMatching` is explicitly supplied.
- Optional local Voice Profile memory learns only from explicit confirmed Meeting Display Name corrections and stores embeddings under `%LOCALAPPDATA%\MeetingRecorder\speaker-profiles`. After a meeting publishes, compatible matches appear as local suggestions and require confirmation, including high-confidence matches. You can reject a suggestion without deleting or globally banning a profile. It never identifies speakers during capture or uses attendees, calendar details, filenames, titles, or speaker counts as identity hints. Diarization Labels remain anonymous meeting-local clusters; Voice Profile embeddings are never exported in transcript JSON.
- GPU acceleration for speaker labeling is modeled as an explicit DirectML opt-in. Meeting Recorder owns and ships the native dependency: release engineering builds the pinned DirectML-enabled Sherpa runtime with `scripts/Build-SherpaDirectMlRuntime.ps1`, stores it under `assets\native\sherpa-onnx-directml\win-x64`, and `scripts/Publish-Portable.ps1` bundles it into the installer payload. The app still falls back to CPU with a clear status if a managed device blocks DirectML.
- The shipped model catalog now defines two curated profiles for each capability: `Standard` and `Higher Accuracy`
- If the packaged `model-catalog.json` file is missing at runtime, curated Setup falls back to the built-in default catalog so `Use recommended` and `Use Higher Accuracy` still work
- `Standard` transcription (`ggml-base.en-q8_0.bin`) and `Standard` speaker labeling (`meeting-recorder-diarization-bundle-standard-win-x64.zip`) are bundled into the main app payload for offline-first installs
- `Higher Accuracy` transcription (`ggml-small.en-q8_0.bin`) and `Higher Accuracy` speaker labeling (`meeting-recorder-diarization-bundle-accurate-win-x64.zip`) remain separate GitHub release downloads
- The MSI can offer Higher Accuracy downloads during first install, but install still completes if downloads are blocked and `Settings > Setup` resumes transcription setup at first launch when needed
- `Settings > Setup` separates `Transcription` and `Speaker labeling` into dedicated sections. `Use recommended` downloads only the local Standard transcription model and shows approved-source size/progress, cancel, retry, import, and diagnostics states; it does not alter microphone capture, detection, hosted providers, or speaker labeling. `Use Higher Accuracy`, `Import approved file`, and `Skip for now` for optional speaker labeling remain explicit sibling choices.
- `Settings > Setup` now also exposes `When to run speaker labeling`, so an existing install can switch directly between `Deferred`, `Throttled`, and `Inline` without leaving Setup. Choosing or importing a speaker-labeling bundle keeps the current run mode instead of auto-promoting `Deferred` to automatic labeling.
- `Settings > Setup` now also includes `Teams integration`, where you can choose `Auto`, `Fallback only`, or `Third-party API`. Normal status stays compact (`Local detector active`, `Official integration available`, `Limited`, or `Blocked`); detailed probe baseline, metadata, and failure reason sit under `Advanced probe diagnostics`.
- Built-in automatic model and speaker-labeling downloads use GitHub release assets only
- Alternate public speaker-labeling download locations are curated links and may currently be unavailable
- The speaker-labeling help path opens the bundled local `SETUP.md` first and falls back to GitHub only when the local guide cannot be found
- Speaker-label editing works even after publication when diarized labels exist
- Speaker-name learning is local-only and user-controlled from `Settings > Processing`, with enable, disable, selected-profile delete, and confirmed delete-all controls. The name-review editor distinguishes Diarization Labels, Meeting Display Names, Voice Profiles, and unconfirmed Name Suggestions. It can use/reject suggestions, `Refresh Local Suggestions` without retranscribing or re-running diarization, and `Undo Profile Names` for only the current meeting while preserving explicit user edits. Revision-checked edits preserve drafts when processing changed the selected meeting. Applied corrections and profile-name undo write bounded local receipts after the transcript artifact succeeds, so a retried operation is idempotent; receipts retain only opaque operation, meeting, revision, attribution, and hashed prior-state metadata—never transcript text or audio. A failed local profile or receipt write never rolls back the confirmed meeting name. Profile changes affect future suggestions, never historical published names. Use `Repair Speaker Labels` only for suspicious diarization output; it is the heavier path that re-runs speaker labeling from the existing transcript snapshot. Voice-profile embeddings can be sensitive voice-derived data; review local policy before teaching names for other people.
- Speaker-name learning is local-only and user-controlled from `Settings > Processing`, with enable, disable, selected-profile delete, and confirmed delete-all controls. The name-review editor distinguishes Diarization Labels, Meeting Display Names, Voice Profiles, and unconfirmed Name Suggestions. `Rematch Names` is an explicit one-meeting, metadata-only pass over current local samples and profiles; it never opens audio, retranscribes, re-runs diarization, or changes explicit user names. `Selected meetings > Rematch Eligible Meetings` previews selected scope/exclusions, rematches serially, stores local outcomes for retry safety, and marks undispatched work as cancelled; it never rolls back a completed rematch. It can use/reject suggestions and `Undo Profile Names` for only the current meeting while preserving explicit user edits. Revision-checked edits preserve drafts when processing changed the selected meeting. Applied corrections and profile-name undo write bounded local receipts after the transcript artifact succeeds, so a retried operation is idempotent; receipts retain only opaque operation, meeting, revision, attribution, and hashed prior-state metadata—never transcript text or audio. A failed local profile or receipt write never rolls back the confirmed meeting name. Profile changes affect future suggestions, never historical published names. Use `Repair Speaker Labels` only for suspicious diarization output; it is the heavier path that re-runs speaker labeling from the existing transcript snapshot. Voice-profile embeddings can be sensitive voice-derived data; review local policy before teaching names for other people.
- Speaker Review can disclose up to three bounded local transcript cues for a diarization speaker. Cues are context only, never identity proof; remain in memory for the open detail revision; and are never logged, exported, summarized, or stored in Voice Profiles. Missing, stale, short, or fragmented context states explain the safe next route.
- The diarization bundle is a separate optional dependency from the main app installer and should include the segmentation model, embedding model, and bundle manifest together
- Long recordings use contiguous five-minute native diarization windows. Window-local labels are merged only through local voice embeddings, then normalized for the current meeting; no expected speaker count, name, transcript text, or remote service is used as a hint. Unmerged or unsupported clusters remain conservative rather than being presented as confirmed people.

## Configuration Highlights

The app exposes settings in the header-level `Settings` surface for:

- setup
- output locations
- work folder
- curated transcription and speaker-labeling profile selection
- diarization DirectML preference with bundled-runtime validation and CPU fallback
- microphone capture
- launch on login
- auto-detection behavior
- update checks and install behavior
- calendar-based title fallback
- attendee enrichment from Outlook and Teams when available
- audio threshold and meeting stop timeout

The app keeps only `Home` and `Meetings` in the primary navigation. `Settings > Setup` is where you make transcription, optional speaker labeling, and the Teams integration probe ready. The normal setup flow now stays on curated `Standard` vs `Higher Accuracy` choices plus approved-file import, while raw storage paths are read-only diagnostics in `Advanced`. `Settings > Recording`, `Processing`, `Files & Updates`, and `Advanced` separate daily behavior, storage/release behavior, and troubleshooting without discarding unsaved edits while navigating.

The `Home` console is intentionally minimal. It uses a wider full-width recording canvas, keeps `Microphone capture` and `Automatic detection` underneath the main panel in a compact side-by-side quick-settings row, treats `Client / project` and `Key attendees` as optional metadata next to the required title, keeps all three metadata fields editable during an active recording including manual starts, and shows a live elapsed recording timer while capture is active. One `Next Best Action` well mirrors the header exactly and only routes to its owning Settings or Meetings surface: capture risk first, then recording setup, recovery, queued work, and updates. It never starts/stops capture, downloads, installs, or changes a setting. `Key attendees` accepts comma- or semicolon-delimited names, stores them as separate attendee entries, and later reconciles them against richer Outlook or Teams attendee names when those are discovered. Microphone capture can also be turned on or off during an active recording, with the change applying from that moment forward while also updating the saved default.
If startup finishes resolving or switching to a healthy Whisper model a moment after the window first appears, `Home` now refreshes the manual `START` state immediately instead of waiting for a relaunch or another navigation cycle.
While a recording is active, edits to `Client / project` and `Key attendees` are now saved back into the live session shortly after you type instead of waiting until stop.
The live capture-status well under `Detected audio source` keeps the active loopback endpoint visible in plain language, separates `Live output`, `Fallback output`, `Static readiness`, `Degraded`, and `Unavailable` Home truth states, and lists the most recent capture events so users can tell when Windows moved the meeting onto a different playback device. Fallback appears only when an active fallback source is reported; no active source is `Unavailable`; a stale or changing capture state is `Degraded`. Microphone capture swaps are only shown for real input changes; Windows role-only flips for the same microphone stay quiet to avoid churn.
If a manual recording is later strongly reclassified to a supported Teams or Google Meet call, that session now also adopts meeting-end auto-stop behavior so it does not keep recording unrelated system audio after the call closes. If you manually stop a supported meeting while its tab or window is still open, the app now suppresses auto-restart for that same meeting until detection proves a different meeting context has taken over. If a clearly different specific supported call takes over later on the same platform while an already managed session is live, the app now closes the first session and starts a fresh recording for the new meeting instead of silently renaming the old one in place.
When automatic detection is turned off, the header status now switches into an explicit manual-mode state instead of continuing to imply that auto-detection is available.
The packaged startup launcher now stays quiet on normal success. If no Whisper model is installed yet, that remains an in-app setup state instead of printing a recurring startup console warning every time you launch the app.
Approximate queue ETA now also works for imported audio sessions that have not populated `EndedAtUtc` yet, as long as the merged WAV is available for duration inspection.

The `Settings` surface opens as a dedicated dialog from the header, keeps capability setup first under `Setup`, separates recording and processing by user intent, groups output paths and release behavior under `Files & Updates`, and tucks infrastructure and troubleshooting paths under `Advanced`. Legacy `general`, `files`, and `updates` links still route safely to their replacement section.

The header-level `Help` surface now opens as a dedicated dialog and owns About details, setup/help entry points, logs/data folder shortcuts, and release-page links.

Calendar title fallback is optional and soft-fail by design. Separately, attendee enrichment now defaults on and can merge Outlook appointment attendees plus best-effort live Teams roster names into meeting metadata when those sources are available. Outlook attendee enrichment now requires a reasonable meeting-identity match before it stamps names into the meeting, so a 1:1 recording does not inherit attendees from an unrelated overlapping calendar item. The Outlook lookup path now reuses a per-day in-memory appointment cache, coalesces concurrent same-day reads, only binds to an already-running Outlook session, performs the COM read on an STA thread, narrows the Outlook `Items` query to the relevant meeting window, cancels timed-out background reads instead of letting them continue, and enters a temporary backoff after short lookup timeouts or other Outlook failures. That keeps generic-title detection and attendee backfill from repeatedly reopening calendar automation work, reduces the chance of Outlook shared-resource warnings, and lets queue processing continue when Outlook is unhealthy. If Outlook access or Teams automation is unavailable, recording and detection continue normally.

## Retired summary generation

Meeting Recorder no longer offers LLM summary generation or provider setup. Existing summaries remain in saved transcript files and are carried forward when transcript sidecars are republished. Recording, transcription, and local speaker labeling do not require an LLM provider.

## Designed for Practical Windows Use

- No browser extension required
- No cloud transcription dependency required
- CPU-only local transcription supported
- Portable usage supported
- Script-based fallback install path supported
- External model import supported when direct downloads are blocked

## Known Limitations

- Zoom Web auto-detection requires a matching Outlook event and visible browser title; native, unscheduled, or title-mismatched Zoom calls still require manual start
- Transcript quality depends on the chosen local Whisper model and source audio quality
- Diarization is optional and not guaranteed for every workflow
- There is still no full transcript text editing interface
- Local security controls may still block unsigned installers or downloaded executables
- Apps & Features can continue to show the MSI's original version even after a later CLI-driven update installs a newer app build

## Documentation

For more detail, see the other docs in the repository root:

- `SETUP.md`
- `ARCHITECTURE.md`
- `PLATFORM_DEPLOYMENT_CHECKLIST_TEMPLATE.md`
- `PLATFORM_DEPLOYMENT_SNIPPETS.md`
- `PRODUCT_REQUIREMENTS.md`
- `RELEASING.md`

