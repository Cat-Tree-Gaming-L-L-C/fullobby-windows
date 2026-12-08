# Fullobby — Architecture

C# + WinUI 3 (Windows App SDK) desktop app for Hell Let Loose server seeding.
This document is the durable architecture reference.

## Solution layout

```
/src/Fullobby.App         WinUI 3 app — net9.0-windows10.0.22621.0, min 10.0.19041.0.
                             Views, ViewModels, App.xaml, custom Main (DISABLE_XAML_GENERATED_MAIN).
/src/Fullobby.Core        Class library — all non-UI logic (API, SSE, seeding engine, config,
                             DPAPI, process/Win32, autoseed, updater). No XAML deps; testable.
/src/Fullobby.Core.Tests  xUnit coverage (crypto, deep-link parse, autoseed time, config atomic
                             writes, seeding state, schedule XML, etc.).
/installer                   Inno Setup script (.iss) — unpackaged setup.exe.
/tools/Fullobby.MockApi   Local mock of the seeding API for offline UI/dev testing.
```

## Key choices

- **.NET 9** + **Windows App SDK 1.8.x**; **CommunityToolkit.Mvvm** (source-gen MVVM);
  **Microsoft.Extensions.Hosting + DI** — background workers (SSE, heartbeat, missed-autoseed
  poller, bootstrapper) are `IHostedService`s registered by `AddFullobbyCore`.
- **Deployment: UNPACKAGED, self-contained, Inno Setup `setup.exe`** (not MSIX). Preserves the
  self-update flow (download installer → SHA-256 verify → run), lets the installer write
  `fullobby://` protocol keys directly, and keeps toasts/tray working unpackaged.
- **App stays non-elevated** — toasts break when elevated and the HKLM Steam path is read-only.
- NuGet: `H.NotifyIcon.WinUI` (tray), WAS `AppNotificationManager` (desktop toasts),
  `System.Security.Cryptography.ProtectedData` (DPAPI, `dpapi:<base64>` format),
  `Microsoft.Extensions.Http.Resilience`/Polly (timeout + backoff), hand-rolled SSE over
  HttpClient streaming (reconnect + 60s polling fallback), `System.Text.Json` source-gen,
  **Serilog** (rolling daily logs, 7-file retention), `schtasks.exe` shell-out for Task
  Scheduler, `Microsoft.Windows.CsWin32` for P/Invoke.

## System overview

```mermaid
flowchart LR
    subgraph App["Fullobby.App — WinUI 3"]
        UI["Views + ViewModels<br/>5-tab shell, onboarding overlay"]
        Tray["Tray icon + toasts"]
    end
    subgraph Core["Fullobby.Core — no XAML deps"]
        Engine["SeedingEngine<br/>state machine"]
        Api["SeedingApiClient<br/>+ AuthHandler / AuthRefresher"]
        SSE["SseStreamClient<br/>+ 60s polling fallback"]
        Cfg["ConfigService<br/>DPAPI secrets, atomic writes"]
        Native["SteamLauncher · ProcessMonitor<br/>WindowFocus · Win11Input"]
        Auto["AutoSeedService<br/>+ ScheduledTaskService"]
        Upd["UpdaterService<br/>pinned-key ECDSA verify"]
    end
    UI --> Engine
    UI --> Cfg
    Tray --> UI
    SSE --> UI
    Engine --> Api
    Engine --> Native
    Auto --> Engine
    Api <--> SeedApi[("api.fullobby.com<br/>proprietary API")]
    SSE --> SeedApi
    Upd --> Feed[("updates.fullobby.com<br/>static GitHub Pages feed")]
    Native --> Steam["steam.exe -applaunch<br/>→ Hell Let Loose"]
    Auto --> Task["Windows Task Scheduler<br/>(schtasks)"]
```

The update feed is deliberately **not** behind the API — see the cross-repo
section below.

## Subsystem map

| Subsystem | Implementation |
|---|---|
| Seeding state machine | `Core.Seeding.SeedingEngine` (+ `SeedingState`, `SeedingEvent`) |
| API client | `Core.Api.SeedingApiClient`, `Models`/`ApiJson`, `RetryPolicy`/`ResilienceHandler`, `AuthHandler` + `AuthRefresher` + `AuthHeaders` |
| Seeding networks | Multi-tenant orgs (limited-beta gate): membership via `SeedingApiClient` (`PreviewInviteAsync`/`AcceptInviteAsync` for invite links — token read by `InviteLink.ParseToken`, also reachable via `fullobby://invite?token=` — and the legacy `JoinNetworkAsync`/`GetMyNetworksAsync`/`LeaveNetworkAsync`/`SetNetworkPrioritiesAsync`), state + hard gate in `AccountViewModel` (onboarding network step; re-armed portal on session restore with zero memberships or a `join_a_network` directive — fails open on fetch errors). Seeding status is per network (`NetworkSeedingStatus`); the seed board flattens/groups by network. Invite tokens and join codes are sent and forgotten — never stored client-side. |
| Live stats / SSE | `Core.Api.SseStreamClient : IHostedService` + `SseFrameParser`, `SseConnectionState`, `SeedingStatusCache`, `Core.Servers.LiveStats` |
| Config | `Core.Config.ConfigService` (STJ store, atomic temp+rename, 500ms throttle, DPAPI secrets, `icacls` hardening; no legacy-dir migration) + `Core.Security.DpapiProtector`, `Core.Config.AtomicFile`, `Core.Config.EfficiencyPreference` (per-game power-savings key `efficiency_mode.<gameId>`; one-time migration off the retired global toggle) |
| Steam / process | `Core.Native.SteamLauncher`, `ProcessMonitor`, `SteamPaths` |
| Window focus / input | `Core.Native.WindowFocus` (game window find/cache — by `WindowTitle` when the catalog knows it, else an `UnrealWindow` owned by the game's folder-verified process; PostMessage Esc/F13 splash bypass, AttachThreadInput force-focus), `Win11Input` (SendInput + UIA fallback) |
| Auto-seed / scheduling | `Core.Scheduling.AutoSeedService`, `ScheduledTaskService` (schtasks `/create /xml`), `AutoSeedSlot`/`AutoSeedTime`/`AutoSeedState`, `MissedAutoseedMonitor : IHostedService`. **Wake set (per-tenant scheduling, dormant):** auto-seed is a *set* of daily wakes — `WakePlanner` (pure) derives it from per-network windows when the backend sends them, else collapses to the single fleet-derived wake (today's behaviour), **plus one wake per server seed window** (installed games' boards only) read off the day boards (`ServerWindows` — `ServerDayStatus.WindowStartTs` is present all day for every windowed server, so this part is live now; without it a client woke at the network's opening, was told "all exhausted" while every remaining server was still gated on its own later window, and slept through it); the same helper drives the "Nothing to seed yet — next server window opens at HH:MM" messaging and the auto-seed re-arm + resleep in `SeedingViewModel`; one Task Scheduler task per wake, identity keyed by UTC time (`Fullobby-0600`, arg `--autoseed-0600`; `AutoSeedSlot.ForTime`); the set persists atomically under the `auto_seed_wakes` config key (`WakeStore`, legacy `auto_seed_time` adopted on first reconcile); `AutoSeedService.ReconcileAsync` diffs desired-vs-stored (triggered from app start, SSE status pushes, the 15-min config refresh, and the scheduled-pause resleep path) and only deletes a network-justified wake on *fresh* per-network evidence; the watchdog and `AutoSeedState.WasTriggeredToday` are per-wake, so a 06:00 seed doesn't eat the 22:00 wake. Design + as-built decisions: `docs/PER-TENANT-SCHEDULING.md`. **Onboarding gate:** the scheduled task lives in Windows Task Scheduler and outlives our config (reinstall, wiped config, auth reset re-arming the wizard), so every entry point refuses while `AccountViewModel.ShowOnboarding` is true — `App.StartAutoseed` (before the window is raised), `SeedingViewModel.RunAutoseedAsync` (before the desktop notification, and re-checked each countdown tick), and `MissedAutoseedMonitor.IsEligibleToFire` (on the persisted `ConfigKeys.OnboardingComplete`, checked before `RecordTriggered` so a seed still runs if onboarding finishes inside the missed window). A blocked `--autoseed[-HHMM]` launch removes the orphaned tasks (`AutoSeedService.RemoveOrphanedTasksAsync` — a prefix sweep via `schtasks /query /fo csv`, since a wiped config can't name the time-keyed tasks; after session restore settles so a crash-healed flag isn't misread) and then quits via `App.EndAutoseedLaunch` → `MainWindow.ForceQuit` — **not** `Application.Exit()`, which close-to-tray cancels into a hide. The uninstaller runs the same prefix sweep (root-folder `Fullobby`/`Fullobby-…` tasks, fixed names as fallback) and deletes the HKCU Run entry (`installer/Fullobby.iss` `[Code]`) |
| Backup / restore | `Core.Tools.HllConfigBackupService` (efficiency-INI swap + crash-recovery flag), `ManualBackupService` (hardlink-dedup backups) |
| Game catalog | `Core.Games.GameDefinition` + `GameCatalog` (plain data record — no per-game interface: join method, splash bypass, untested flag); `GameAvailability` (the API's games registry ∩ the catalog = offered; the player's "My games" opt-ins; persisted by `GameAvailabilityStore`); `InstalledGames` (offered ∩ opted-in ∩ Steam manifests → the launchable subset sent as the directive's `games=`). Design + as-built: `docs/MULTI-GAME.md`. Process identity is exe name **plus** the `steamapps\common\<InstallFolder>\` path segment (`ProcessMonitor.IsGameSteamPath`): both HLL titles ship `Launch_HLL.exe`, and "Hell Let Loose" is a prefix of "Hell Let Loose - Vietnam" |
| Tray / notifications | `App` `H.NotifyIcon` `TaskbarIcon` (in `MainWindow.xaml`), `App.Services.ToastService` (AppNotificationManager + `MessageBeep`), `App.Services.InAppToastService` |
| Deep link / single instance | `Core.Activation.DeepLinkParser` + `AppInstance` redirection, `Core.Activation.OAuthStateStore` |
| Startup | `Core.Platform.StartupRegistry` (HKCU Run `Fullobby`, data `"<exe>" --minimized`) — the flag (`Branding.MinimizedArg`) makes `App.OnLaunched` skip `_window.Activate()`, so a sign-in launch comes up in the tray with no window; not activating *is* the mechanism (a WinUI window is created hidden), so there's no show-then-hide flash, and what it defers is `RootGrid.Loaded` plus the unprotected-secrets dialog that already guards on a null `XamlRoot`. `UpdatePathIfNeeded` compares the whole command, so entries written before the flag existed are rewritten on the next launch. One entry, two writers: the Settings toggle and the installer's `startup` task (`installer/Fullobby.iss`), an **opt-out** pre-ticked on a first install only. `InitializeWizard` re-seeds the tick from the live Run value on a reinstall/update (the updater runs setup.exe interactively, so the tasks page appears on every update and must not resurrect a startup the user turned off); clearing the box deletes the value in `CurStepChanged`. The value data must stay byte-identical to `StartupRegistry`'s quoted exe path, which `UpdatePathIfNeeded` compares against |
| Updater | `Core.Update.UpdaterService` + `UpdateValidation` + `UpdateSignature` + `UpdateInfo` (mandatory pinned-key ECDSA P-256 signature over `(version, sha256)` — private key offline, signing runbook in the private `fullobby` repo; HTTPS + trusted-domain + ext + ≤500MB + SHA-256; launches Inno setup.exe; stable/beta `update_channel`). `AutoUpdateService` (hosted) checks the feed 2 min after start and every 6 h and raises `UpdateAvailable`; the App asks through a toast ("Install on next restart" / "Not now"). Accepting downloads + verifies into `%LOCALAPPDATA%\Fullobby\updates` and records `staged_update`; the next plain launch (not `--autoseed`, not a deep link) re-checks signature + hash and runs setup with `/SILENT /RELAUNCH=1 [/RELAUNCHARGS=--minimized]` before the host starts, and the installer's `ShouldRelaunch` [Run] entry brings the app back. Two failed launches drop the staged update; "Not now" is remembered per version (`update_declined_version`) |
| Power | `Core.Native.PowerStatus` (powercfg modern-standby/wake-timer warnings) |
| UI | `App.Views.*Page` + `App.ViewModels.*` (frameless 5-tab shell); onboarding is a 5-step overlay (sign-in → join network → link → nickname → done) occupying **row 1 only**, so the titlebar (version + DEV BUILD badge) and the toast row stay visible during first run; the credential-protection failure is a modal `ContentDialog` shown over the overlay before sign-in (`MainWindow.ShowSecretsUnprotectedDialogAsync`, once per session) rather than a toast; the seed surface is a `SplitButton` on efficiency-capable games and the auto-seed countdown resolves through a "Seed now?" dialog (Seed Now / Seed with Power Savings / Cancel), falling back to the remembered per-game choice when unattended |
| Keep-awake | `Core.Native.KeepAwake` (`SetThreadExecutionState` re-asserting thread; held while seeding) |

## WinUI 3 gotchas (load-bearing)

- **Frameless window:** `AppWindowTitleBar.ExtendsContentIntoTitleBar` + `SetTitleBar` + explicit
  drag regions (`InputNonClientPointerSource`); `OverlappedPresenter` for non-resizable.
- **Single instance:** `AppInstance.FindOrRegisterForKey("fullobby-main")` +
  `RedirectActivationToAsync`; the main instance handles redirected `fullobby://` activations via
  the `Activated` event.
- **Unpackaged protocol activation:** plain `"exe" "%1"` registry keys surface as **Launch** (not
  Protocol) activation kind — the app self-registers via `ActivationRegistrationManager` on startup,
  and there is a launch-args URI fallback. Cast activation `Data` via the **interface**
  (`IProtocolActivatedEventArgs` / `ILaunchActivatedEventArgs`), not the concrete class.
- **Close-to-tray:** cancel `AppWindow.Closing` and `Hide()`; a real quit sets a flag and
  **disposes the tray icon** (ghost-icon pitfall). `ForceCreate()` the icon on startup.
- **Threading:** hidden windows don't suspend, so background services keep running; marshal UI
  updates via `DispatcherQueue.TryEnqueue`. The seeding engine runs entirely off the UI thread; the
  Win11 `SendInput` fallback needs foreground-focus handling first.
- **MVVM source-gen:** `[ObservableProperty]` partial-property form needs `LangVersion=preview`
  (MVVMTK0045 suppressed, field form used) — revisit on the .NET 10 bump.

## ⚠ Cross-repo coordination (outside this repo)

These depend on the `seeding-api` backend / release infra and can't be verified from this repo:

- OAuth redirect target must be `fullobby://` (auth + provider-link callbacks).
- API base host `https://api.fullobby.com` (configurable via the `api_host` config key).
- **Update feed** is a static GitHub Pages site at `https://updates.fullobby.com`
  (`UpdateConfig.FeedBaseUrl`), **not** the API — so the backend is never in a position to strip the
  pinned-key signature. It serves `latest.json` (stable) / `latest-beta.json` (beta), each with the
  installer's `download_url` (`Fullobby-Setup-<ver>.exe`), matching SHA-256, the full-SemVer
  `version`, **and a populated `signature`**. The client refuses any manifest whose signature is
  missing/invalid. CI emits the manifest with `signature: null`; the maintainer signs `(version,
  sha256)` offline and publishes the finalized manifest to the feed (signing runbook + tooling live in
  the private `fullobby` repo). The offline signing rig itself — air-gapped Pi, barcode-scanner
  transfer of `(version, sha256)` across the gap, rack build, and the per-release operator steps — is
  designed in `docs/RELEASE-SIGNING-RIG.md`.
- **Seeding score** (planned): server-authoritative reward score — design in `docs/SCORING.md`;
  the scoring engine, CRCON score-delta polling, and streak tracking are backend work.
- **Per-tenant scheduling** (client shipped 0.3.0, dormant; backend pending): networks are
  independent tenants, but the schedule is single-tenant on the wire — `SeedingConfig.ActiveWindows`
  is one flat `List<TimeWindow>` for the whole fleet, so two networks with different windows have no
  representable answer. Two additive backend changes, independently shippable: **windows per
  network** (nullable `active_windows`/`daily_reset_hour_utc`/`missed_autoseed_window_hours` on
  `NetworkSeedingStatus` — the client models and reconciler are already live and light up as soon
  as these arrive; null = fleet fallback, empty list = always active) and a **network-scoped
  directive** (`network_id` request param + echo on `DirectiveTarget` — the client plumbs both but
  passes null and labels wakes by time until the backend supports it). Until the fields arrive the
  client keeps exactly one server-derived wake. Wire format, reconciliation rules, and the as-built
  client decisions: `docs/PER-TENANT-SCHEDULING.md`; the mock API serves the new fields via
  `POST /__mock/schedule`.
- **Multi-game generalization** (planned): game registry + per-user opt-in, Palworld first —
  product design in `docs/MULTI-GAME.md`, backend gap analysis in the API repo's
  `docs/MULTI-GAME.md`. Involves a coordinated breaking wire change (per-game struct fields →
  game-keyed maps in `SeedingStatusResponse`).
- Provider linking/sign-in for **Epic Games** and **Xbox** is stubbed (disabled) in Settings until
  the backend supports those providers and they're added to `ApiValidation.ValidProviders`.
- **Passkey-protected accounts confirm in the browser.** On an account with a passkey the API
  holds four of the app's calls (rotate API key, `link-init`, unlink a provider, delete account)
  with `403 passkey_required`. The app can't show a passkey prompt, so `PasskeyConfirmation`
  (Core) asks `POST /api/auth/passkeys/handoff` for a single-use link, opens it in the browser
  (only on the API's own site: `IsTrustedUrl`), polls `GET /api/auth/passkeys/handoff/{ticket}`
  until `confirmed`, and sends the call again. The link confirms that one call for two minutes.
  API side: the API repo's `docs/ACCOUNT-SECURITY.md`, "The desktop app".
- **Provider linking commits only on authenticated confirmation.** `link-init` (auth required)
  mints a single-use, HMAC-signed, user-bound link `state` (`link:{user_id}:{ts}:{sig}`, 2-min
  expiry) that the OAuth callback validates and *atomically consumes*. The callback then **stages**
  the verified identity instead of committing it: a fresh link's `auth/link-callback` deep link
  carries `provider` + a single-use `staged` code (10-min TTL), and the client commits it with
  `POST /api/auth/link-confirm` — which the API refuses unless the authenticated caller is the user
  who initiated the link (link-CSRF defense; an already-linked identity still arrives as the legacy
  committed `provider_id`/`linked=true` form). The client needs no extra confirmation dialog: its
  single-use *pending-link* marker (`OAuthStateStore.SetPendingLink`/`ConsumePendingLink`) proves it
  started the flow, and the server's user-match check is the real boundary. A forged deep link the
  client never initiated is dropped by the marker; a stolen staged code is useless without the
  initiating user's credentials.

### OAuth deep-link flow (sign-in)

```mermaid
sequenceDiagram
    participant U as User
    participant C as Client (single instance)
    participant B as Browser
    participant A as seeding API

    U->>C: Sign in (Discord / Steam)
    C->>C: mint state (OAuthStateStore)
    C->>B: open provider OAuth URL
    B->>A: provider callback
    A-->>B: 302 fullobby://auth/callback (token + state)
    B->>C: deep link (AppInstance redirect to main instance)
    C->>C: validate state, store token (DPAPI)
```

Provider *linking* differs: the sensitive action completes server-side and the
`auth/link-callback` deep link carries no token or state (see the CSRF bullet
above).

## Build & test

- `dotnet build src/Fullobby.sln -c Release` — build
- `dotnet test src/Fullobby.Core.Tests` — run tests
- Installer: build with Inno Setup against `installer/`.
- Manual end-to-end (needs real API + Steam + HLL): click Seed on a live server → HLL launches,
  joins, splash bypassed, heartbeat in logs, Stop kills the process.
