# Wasla Print Bridge

## Purpose and scope

This document describes the Windows Print Bridge client and how it talks to Wasla for receipt jobs.

It owns:

- Process boundary (separate Windows app)
- Desktop client structure (Core engine, desktop host, WebView2 desktop app)
- Setup fields (`ServerUrl`, device token)
- ProgramData paths and polling defaults
- Auth header and job API surface (high level)

It does not own receipt template HTML, order lifecycle, or full tenant UI for devices. The Windows Service that runs
the engine, the local IPC between it and the app, the data folder's permissions, crash recovery and the installer
handoff are in [print-bridge-service.md](print-bridge-service.md) (WAS-61); the installer, the WebView2 Runtime and the
app's start at sign-in are in [print-bridge-installer.md](print-bridge-installer.md) (WAS-62).

## Process boundary

Wasla Print Bridge runs on the restaurant's Windows computer as **two processes** (WAS-61): the Windows Service
`Wasla.PrintBridge.Service.exe` (`WaslaPrintBridge`), which runs the only engine, and the tray/WebView2 app
`Wasla.PrintBridge.exe` of each signed-in user, which is its client over a local named pipe
([print-bridge-service.md](print-bridge-service.md)).

- Web and Worker create `PrintJob` rows (or call existing print services). They do **not** print to Windows printers directly.
- The Print Bridge service polls the server, claims jobs, and submits them to local Windows printing. Closing or
  restarting the app does not stop it.
- Physical paper output is not guaranteed by spooler acceptance alone.

## Desktop client structure

Print Bridge is **Windows-only**. It has no macOS or Linux build.

```text
WebView2 desktop app (packaged HTML/CSS/JS): the only Print Bridge window
        │ narrow, versioned web-message contract
        ▼
Wasla.PrintBridge.exe (WinExe, per user and session): tray, app window and its native dialogs,
                            WebView2 Runtime notice, localization resources, protocol registration,
                            per-user single instance and setup-link forwarding (WAS-92)
        │ the app reads state through IPrintBridgeStatusSource and changes it only
        │ through ShellOperations → IPrintBridgeEngine (allowlisted, single-flight);
        │ IPrintBridgeEngine is PrintBridgeServiceClient: every call goes over the pipe
        ▼  \\.\pipe\WaslaPrintBridge.Service (protocol 4, see print-bridge-service.md)
Wasla.PrintBridge.Service.exe (Windows Service WaslaPrintBridge, NT SERVICE\WaslaPrintBridge):
                            engine lock, pipe server, PrintBridgeEngineHost
        ▼
Wasla.PrintBridge.Core (library): PrintBridgeRuntime (poll, claim, print, retry, mark-*, journal),
                            WaslaPrintBridgeClient (X-PrintBridge-Token), settings and token
                            persistence, local print history, receipt formatting,
                            setup-URI handling and setup links (PrintBridgeAutoSetupCoordinator),
                            Windows printer integration (winspool), the IPC contract (Ipc/)
```

| Project | Owns |
|---------|------|
| `Wasla.PrintBridge.Core` | Engine and integrations, `PrintBridgeEngineHost` (what the service exposes), the IPC contract. Must not reference WinForms, WPF or WebView2 (checked by `PrintBridgeCoreBoundaryTests`). Namespaces stay `Wasla.PrintBridge.*`. |
| `Wasla.PrintBridge.Service` | The Windows Service: `PrintBridgeAppServices` (the engine's composition root), the engine lock, the data folder check and `secure-data`, the pipe server |
| `Wasla.PrintBridge` | Desktop app: `TrayApplicationContext`, `WebShell/` (the WebView2 app window `PrintBridgeShellForm`, its native dialogs and `WebView2RuntimeNotice`), `ServiceClient/` (the pipe client), `Localization/` and `Resources/` (TR, EN, AR, RU), `Program` |

There is exactly one engine per computer, in the service. The app holds no runtime, HTTP client, printer or settings store (checked by `PrintBridgeUiCompositionTests`); several users' apps are clients of the one engine at the same time.

## Setup (canonical fields)

Canonical connection property: **`ServerUrl`** (not `BaseUrl`).

Also required: device agent token (entered in the desktop Settings UI; generated from tenant Web / CLI).

Rules enforced locally:

- Empty `ServerUrl` or empty token blocked before request (when changing a saved connection, an empty token keeps the saved one)
- Values trimmed before the check
- The candidate URL and token are checked against the server before anything is saved; only a verified connection is saved, so a rejected candidate never replaces or clears the saved token (see [Connection dialog](#connection-dialog))
- Manual setup remains available even when protocol-based auto setup exists

### Settings sections

The settings file (`appsettings.json`, see ProgramData) has exactly three top-level sections:

| Section | Options class | Holds |
|---------|---------------|-------|
| `Wasla` | `WaslaOptions` | `ServerUrl` and the device token (`AgentToken`) |
| `PrintBridge` | `PrintBridgeOptions` | Printer and its automatic cut (`AutoCutPrinterName`), polling, test mode and device identity |
| `Ui` | `UiOptions` | Language, start with Windows, minimize to tray |

- The connection is read only from `Wasla`. No other section is read, copied or written.
- The property name is **`ServerUrl`**. Do not introduce new `BaseUrl` aliases in docs or code.

**Re-pairing after WAS-135.** A settings file written before WAS-135 has no `Wasla` section, so the device starts unconnected and must be paired again (setup link or manual connection); printer and polling settings are kept. There is no migration. A settings file written by this version is not read by older versions: rolling back means reinstalling the previous package and pairing again.

## ProgramData

Canonical root (Windows CommonApplicationData):

`C:\ProgramData\Wasla\PrintBridge`

| Path | Role |
|------|------|
| `...\appsettings.json` | Runtime config (preferred over Program Files / repo), including the device token |
| `...\logs\` | Service logs, one file per day: `wasla-print-bridge-<yyyyMMdd>.log`. Log files with another name were written by earlier versions and can be deleted manually |
| `...\print-history.json` | Local print history store |
| `...\print-journal.json` | Only while a claimed job's last report is not confirmed (WAS-61, see [print-bridge-service.md](print-bridge-service.md#print-journal-and-crash-recovery)) |
| `...\pending-connection-change.json` | Only between the approval of a move to another restaurant and its saved result (WAS-91, see [Moving to another restaurant](#moving-to-another-restaurant-was-91)). Holds secrets like the settings file |

Source: `PrintBridgePaths`.

Only the service reads and writes this folder (WAS-61). `Wasla.PrintBridge.Service.exe secure-data` gives it to `SYSTEM`, administrators and the service only; `logs\` is also readable by local users. Before WAS-61 every local user could read the settings file and so the device token. The app logs per user to `%LOCALAPPDATA%\Wasla\PrintBridge\logs\wasla-print-bridge-app-<yyyyMMdd>.log`.

The WebView2 shell keeps its browser profile (cache only, never settings or tokens) per user in `%LOCALAPPDATA%\Wasla\PrintBridge\WebView2`.

**Isolated development instance.** Debug builds only: set `WASLA_PRINTBRIDGE_DATA_ROOT` to an absolute folder to run with its own settings, token, history and logs instead of ProgramData. Start the service as a console program in that environment (`dotnet run --project src/Wasla.PrintBridge.Service`) and then the app; both use the folder's own pipe and engine lock, and the app checks that the pipe belongs to the same user. Such an app does not register the `wasla-printbridge://` handler and does not listen on the setup pipe, so it cannot take over the installed client. Release builds ignore the variable (the service accepts `--data-root` instead, see [print-bridge-service.md](print-bridge-service.md#developer-validation)). Never point a development instance at a real printer or a real device token.

## Single instance and setup links between launches (WAS-92)

One engine runs per computer, in the service (WAS-61). A second launch of the app hands its setup link only to the app of its own Windows user in its own session.

- **The app's lock** (`SingleInstanceGuard`): the instance lock of this Windows user in this session, `Local\WaslaPrintBridge.Instance.{user SID}` (`PrintBridgeInstanceScope`). A lock counts as taken only when this launch created it. A lock that already exists, cannot be opened (another account's access rules) or names another kind of object is never read as free.
- **The engine lock** `Global\WaslaPrintBridge` moved to the service (`PrintBridgeEngineLock`): one engine polls and prints, whichever users run the app. An older app that still holds it keeps the service from printing until it exits, and an older app started while the service runs finds it held and starts no engine. `Message.RunningInAnotherSession` is gone: apps of several users or sessions run side by side as clients.
- **What a launch does.** This user's instance lock taken: it connects to the service and listens for setup links. This user's instance lock exists: it forwards its setup link (below); if the link is not delivered, or there is none, it shows "already running" and exits. A start at sign-in (`--startup`, the installer's Run entry, WAS-62) exits without the message.
- **Setup pipe** `WaslaPrintBridge.Setup.v1.{user SID}.{session id}` (`SetupInstanceChannel`). Pipe names are machine-wide and not secret, so neither end trusts the name:
  - The listener creates the pipe with `PipeOptions.FirstPipeInstance` and access for this user only. If the name already exists, it never joins that pipe: it logs once, retries every 2 seconds and logs again when it listens.
  - The forwarding launch connects with `PipeOptions.CurrentUserOnly` and allows identification only, never impersonation. After connecting, .NET compares the pipe's owner with this user's token owner and refuses a pipe that another account created before anything is written. A refused pipe, no pipe within 3 seconds, or a broken connection ends the launch with "already running"; the link is not kept. The write has the same 3-second limit, so a pipe that accepts and never reads cannot keep the launch alive.
  - The message contract is unchanged: one UTF-8 setup link, ended by closing the pipe. The listener drops a message over 8 KiB, invalid UTF-8, anything that does not start with `wasla-printbridge://`, and a client that has not finished within 5 seconds, and never logs the content.
- **Elevation.** `CurrentUserOnly` compares token owners, and an elevated administrator owns new objects as the Administrators group. A link is therefore not forwarded between an elevated and a non-elevated Print Bridge of the same user; the second launch shows "already running".
- **Not prevented.** Anyone who can sign in to the computer can create this user's setup pipe name first, which keeps setup links from reaching this user's app but never hands a link to that process. The app hands links to the engine only after checking that the pipe's server is the process the Service Control Manager runs for `WaslaPrintBridge` (WAS-61), so a process that took the service's pipe name or the engine lock can keep Print Bridge from printing, never receive a link or a token.

## Authentication

Header: **`X-PrintBridge-Token`**

Also sent by the client (where applicable): version, machine name, installation id, printer name.

Server middleware: `PrintBridgeAuthMiddleware` on Web and API for `/api/print-bridge` (setup exchange paths are exempt from token auth as designed).

Do not log full tokens. Mask tokens in UI by default.

**No redirects (WAS-191).** Device requests (health, polling, `mark-printing`, `mark-printed`, `mark-failed`, `mark-claim-lost` (WAS-342), reprint, device name and the connection dialog's check) use the named client `PrintBridgeApi`, registered in `PrintBridgeAppServices.AddWaslaApiClient` with `AllowAutoRedirect = false`. `HttpClient` keeps custom headers such as `X-PrintBridge-Token` when it follows a redirect, to any origin, and a 307 or 308 (for a `PUT` also 300 to 302) sends the body again. A 3xx answer therefore goes back to the client, and nothing is sent to the redirect's target. Whatever error code it carries, a redirect is a failed request (`RequestFailed`, "Connection.RedirectNotFollowed"): never a success, a rejected token or a removed device, so it never clears the token or stops polling. How each request handles it is in [Job flow](#job-flow) and [Connection dialog](#connection-dialog). Setup requests have their own client with the same rule (WAS-91, [Moving to another restaurant](#moving-to-another-restaurant-was-91)). The same registration redacts every header value in the factory's Trace logging (`RedactLoggedHeaders`); the app's logger already filters that category to Warning. A server that only answers on another address (for example `http://` redirecting to `https://`) is not reached until `ServerUrl` is the address the Web panel shows. `PrintBridgeDeviceApiRedirectTests` checks this over real loopback sockets.

**Error answers are not logged (WAS-191).** An answer that is not a success is read only to classify it. Its body and its error code (the `X-PrintBridge-Error-Code` header or the body's `error` field) are never logged, and `PrintBridgeConnectionException` does not keep them, so code that logs the exception cannot write them either: a server or proxy may echo what the request carried, such as the token, the setup code or a job report. The warning for a failed device request names the server, the endpoint, the status, the resulting issue and the error code only when it is one the Wasla server sends (`PrintBridgeAuthMiddleware`, `PrintBridgeSetupApiController` and `PrintBridgeSetupFailureReasons`); any other value is logged as `unrecognized`. A rejected setup exchange logs only its failure kind, and a refused move only a known error code. Classification, token handling and recovery are unchanged. A code added to the server is logged as `unrecognized` until it is added to `WaslaPrintBridgeClient.KnownServerErrorCodes`. `PrintBridgeDeviceApiResponseLoggingTests` checks this with answers that echo the request around fake secrets, at every log level.

## Polling defaults

Source: `PrintBridgeOptions` defaults.

| Setting | Default |
|---------|---------|
| Idle poll | 5 seconds |
| Busy poll | 1 second |
| Error poll | 15 seconds |
| Max jobs per poll | 3 |

Client clamps `MaxJobsPerPoll` to 1–10 when building the pending-jobs request.

## Job flow

Basic statuses: **Pending → Printing → Printed / Failed**, and **Pending → Cancelled** only for a receipt that was waiting when its order was cancelled (WAS-341, below). **Printing → Cancelled** happens only when Print Bridge reports that it never received the claim answer of such a receipt (WAS-342, below).

Do not create a second active receipt job while one is Pending or Printing for the same print semantics. First prints and reprints use the shared job pipeline. The automatic receipt on acceptance is the order's first receipt: it is created only while the order has no receipt job in any status (WAS-178, [../orders/synchronization.md](../orders/synchronization.md#new-order-automation-after-a-stop-was-178)).

Server contract (`PrintBridgeJobService`): a poll offers only Pending jobs, and each report is a conditional transition (`mark-printing` Pending → Printing, `mark-printed` and `mark-failed` Printing → Printed or Failed). A report for a job in another state is answered `skipped` and changes nothing, so the first final report wins and repeating `mark-printed` is safe. There is no claim lease or requeue: a job left in Printing is never offered again and blocks a manual print of that order until it is resolved.

**Receipts of cancelled orders (WAS-341).** A receipt that was waiting (printer, computer or network down) when its order was cancelled is not printed when Print Bridge comes back, so the kitchen does not prepare an order that no longer exists:

- `mark-printing` reads the order in the statement that claims the job. When the order is Cancelled and the job was created no later than the cancellation was recorded (`Order.CancelledAt`; when a late observation left that time unknown, the order's last change `UpdatedAt`, which is never earlier), the job is not claimed: it moves Pending → Cancelled, its `StatusVersion` grows, open order screens are told, and the answer is `skipped`. Every Print Bridge version already treats `skipped` as "do not print" and moves on, so no Print Bridge release is needed; its own History shows the job as skipped.
- A receipt created after the cancellation prints as usual. Only an operator's own print or reprint of the cancelled order creates one then: `ReceiptPrintJobService` never creates the automatic receipt for an order that is already cancelled, and settles its `FirstReceiptDue`.
- The claim and the cancellation of the job each apply only to a Pending job, so a job is claimed or cancelled, never both, and two devices never both claim it. A claim that committed before the order's cancellation stands, and that receipt prints, unless Print Bridge never received the answer to that claim (WAS-342, below): its repeated claim is then refused and the job is reported lost and ends Cancelled, so nothing is printed. A claim that meets an uncommitted cancellation of the order waits for it on SQL Server. Both times come from the same server clock; a receipt created while the cancellation was being written may count as created after it and print.
- The poll still offers such a receipt until a claim settles it, because a receipt left out of the poll would stay Pending and keep the order "in the print queue". While no Print Bridge asks, it stays Pending; nothing cancels it at the moment the order is cancelled.
- The Web shows the job as "Not printed (order cancelled)" (`PrintBridge.PrintJobStatusCancelled`) in the print history, on the order details and in the Live Screen detail, in all four cultures: one text, the owner's choice of 2026-12-24 (WAS-348). A receipt already printed or being printed is not recalled, and the kitchen is not told about a cancellation on paper or on the Live Screen ([../orders/live-screen.md](../orders/live-screen.md)).

What a report means (WAS-216). Print Bridge prints RAW through the Windows spooler, and no generic receipt printer tells Windows when paper came out. "Printed" on the server therefore means **sent to the printer**: Windows finished passing the data on. The Web shows it as "Sent to printer" (Print Bridge jobs) and "Receipt sent to the printer" (order details), and so does the app. Each receipt is handed over as one RAW job per copy, each with a document name unique to that submission (`Wasla Receipt <id> <copy>/<copies>`). Print Bridge follows only those jobs, never deletes, pauses or changes a queue job, and never treats a job id with another document name as its own (Windows reuses ids).

| What Windows can tell | Server | App | Then |
|---|---|---|---|
| The printer is offline, "use printer offline", paused, or reports an error (paper, door, jam, intervention), from the queue's status and attributes | job stays **Pending** (not claimed) | Printer: Offline / Paused in Windows / Reports a problem | Claimed and printed once Windows reports no problem. Otherwise the app says only "No problem reported": a queue that exists and a driver that reports nothing prove nothing about the printer. |
| No submission: the printer became unavailable between the poll and the claim (checked again right before submission), Windows created no job (`OpenPrinter`/`StartDocPrinter` failed), or a job was created, Windows took none of its data (no write was made, or every `WritePrinter` call succeeded and reported zero bytes) and Windows deleted it | **Failed** (`mark-failed`) | Failed (printer) | Wasla can print it again. |
| Submitted, still in the Windows queue (also across a restart of Print Bridge or the computer: the journal keeps each job's id) | **Printing** | Printing, "Waiting in the Windows print queue" | It can still print. The job's own cycle watches it for up to 10 seconds, then every polling cycle looks again. A manual print in Wasla is refused while the job is Printing. |
| Every copy's job left the queue normally, or Windows marked it printed or complete | **Printed** (`mark-printed`, repeated after a server or network failure, never printed again) | Sent to printer | Transport finished. Not proof of paper: a printer that buffers data reports nothing about its cover, paper or jam. |
| A reliable physical completion signal | — | — | Not available on this printing path: Windows' `JOB_STATUS_PRINTED`/`_COMPLETE` and a job leaving the queue only mean the data was sent (no TrueEndOfJob language monitor is involved for RAW receipt printers). Print Bridge does not claim more. |
| Unknown: Print Bridge stopped while a copy was being handed over, a job failed after data was written (`WritePrinter`, `EndPagePrinter`, `EndDocPrinter`; an abort does not prove that nothing printed), a `WritePrinter` call failed or reported an impossible count (even one reporting zero bytes: a failing call may already have passed data on), a job was seen being deleted or left the queue after being stuck without being seen printing, the printer was removed with the job, or only some copies were sent | **Printing** (never reported on its own) | **Needs checking**, counted on Overview | Never printed again. The person at the printer answers **It printed** (`mark-printed`) or **It did not print** (`mark-failed`, so Wasla can print it again). |
| The operator answers an unknown receipt | Printed or Failed | Sent to printer ("Confirmed printed by the user") or Failed | **It did not print** is refused while one of its Windows jobs is still in the queue (it could still come out next to the new one) or while the queue cannot be read completely (a copy whose job id was never recorded is looked for in a full listing of the queue; a failed, changing or truncated listing counts as unread); wait for it to leave or remove it in Windows, then answer. **It printed** creates nothing new and is always accepted. |

Stop and the engine (`PrintBridgeRuntime`, WAS-56):

- **Before a claim:** Stop (and a terminal connection issue or a connection change) ends polls and waits at once, and no new job is claimed afterwards. A job not yet claimed stays Pending and is printed after the next start.
- **After a claim:** the job is not cancelled. It is printed and reported to its end, bounded by its own limits: the 30-second HTTP timeout, the spooler call, watching its Windows jobs for up to 10 seconds (Stop ends that watch early and the journal keeps watching), and three `mark-printed` attempts. Stop waits for it for up to 10 seconds. If the job takes longer, Stop returns and the job finishes in the background; the next start polls only after it has finished, so two loops never process jobs at once.
- **Failures:** `mark-failed` is sent only when none of the receipt's data reached a Windows job (see the table above). Once any of it may have, Print Bridge never reports the job failed on its own. Once sent, the job stays sent locally and is never reported failed. After a server or network failure or a redirect (WAS-191), `mark-printed` is repeated to the same server (after 1 and 3 seconds); the server may already have stored it, and a repeat is answered `skipped`. If every attempt fails, the loop records the connection problem and the server keeps the job in Printing, which needs attention in Wasla but never leads to a second automatic print.
- **A claim without an answer (WAS-342):** the network failed, the request timed out, the server failed (5xx) or answered with a redirect, which is never followed. The server may or may not have claimed the job, so nothing is printed on such an answer:
  - Print Bridge records the job in the journal as `Claiming` before it sends the claim, so a lost answer, or a crash right after the claim, is never forgotten.
  - It repeats the claim to the same server after 1 and 3 seconds while it still holds the job. The server answers a repeat `claimed`, without changing the job, when the job is already Printing for this installation (`LockedByInstallationId`) and was claimed within the last 2 minutes (`PrintBridgeJobService.RepeatedClaimWindow`). The receipt then prints once.
  - Not after its order was cancelled by the rule above (WAS-341): Print Bridge has printed nothing yet, so the repeat is answered `skipped` and the job is left to the lost-claim report below, which cancels it. When the lost answer was the claim's own cancellation of a waiting receipt, the repeat is answered `skipped` and the receipt stays Cancelled. A receipt created after the cancellation (an operator's own print) is answered `claimed` as usual.
  - A refused claim (4xx, a rejected token) or a certificate failure claimed nothing: it is not repeated and leaves nothing in the journal.
  - If no attempt was answered, a later cycle (after one minute, or at once after a restart) sends `mark-claim-lost`. The server changes the job only while it is Printing for this installation, in one conditional update:
    - When its order is cancelled by the rule above (WAS-341), the job ends **Cancelled**, and the order and the print history show "Not printed (order cancelled)". Print Bridge itself reports that it printed nothing, so this is safe; it is the only move from Printing to Cancelled.
    - Otherwise the job ends **Failed** ("Print Bridge did not receive the answer to its claim; nothing was sent to the printer."). The Live Screen and the order then show it as not printed, and it can be printed by hand.

    Like the other reports, the change is announced to open order screens. A job still Pending is answered `skipped` and is claimed and printed once by a later poll. A job another device holds is left alone, so that device's receipt is not printed twice.
  - Nothing of the receipt reaches Windows before the claim is answered, so none of these paths prints a receipt twice.
  - A redirected poll or health check is recorded as a connection problem and polling continues at the error interval with the saved token.
- Cancelling a job between its claim and its last report used to report printed receipts as failed (`mark-printing → print → mark-printed → Stop → mark-failed`), which invited a duplicate reprint.

Connection changes and active jobs (WAS-58):

- **One decision.** `IPrintBridgeConnectionGuard.TryBeginConnectionChange` (implemented by `PrintBridgeRuntime`) decides whether the server URL and device token may change now. A job is active from just before its claim until its last report, including `mark-printed` retries and a job that still finishes after Stop returned at its 10-second limit. While one or more jobs are active the change is refused. Otherwise the caller gets a lease, and until it is released no new job is claimed. Both are decided under one lock, so a job and a change never both proceed.
- **Who asks.** The setup link (`PrintBridgeAutoSetupCoordinator`) and the app's connection dialog (`ApplyVerifiedConnectionAsync`). A refused setup link returns `PrintingInProgress` before the one-time code is exchanged, so the code is not used up. URL, token, device name, installation ID and the settings file stay byte-for-byte unchanged, and nothing is kept for later. The app window shows `Auto.PrintingInProgress` as a failed setup without reloading or re-verifying anything; without a usable WebView2 Runtime the same text is shown in a message box. Opening the same link again after printing has finished applies it normally.
- **One connection per job.** Each polling cycle takes one copy of the URL and token. Its health check, its poll, and every request of the jobs it claims (`mark-printing`, `mark-printed` and its retries, `mark-failed`) use that copy, never the current settings. A job offered by a poll whose connection has changed since is not claimed and stays pending on the server that offered it. A failure of a replaced connection is logged but not recorded as a problem of the new one. This also covers **Reset connection**, which is not refused (it does not move to another server): a job already claimed still finishes with the token that claimed it.
- **Not covered.** Editing `appsettings.json` by hand while Print Bridge runs is outside this guard. The running engine does not reload that file.

Closing the app (`TrayApplicationContext`, WAS-59; WAS-61 moved the engine out of the app):

- **Closing is not stopping.** The tray's **Close app (printing continues)** (formerly Exit) ends the app only: the engine is the service's and keeps polling, printing and reporting. Only **Stop** in the app stops printing, and that Stop is kept across service restarts and reboots until **Start** (`PrintBridge.PrintingStoppedByUser`). A crash or kill of the app has the same effect as closing it. The service's own stop, restart and crash recovery are in [print-bridge-service.md](print-bridge-service.md#lifecycle).
- **One shutdown.** **Close app** enters a shutting-down state at once. From then on no window, tray update, printer test or setup link starts; a setup link forwarded during shutdown is dropped and can be opened after a restart. A second or concurrent Exit joins the shutdown already running. The app window has no exit command of its own; closing it only hides it to the tray, and closing the runtime notice only closes the notice.
- **Order:**
  1. A move confirmation still open is closed as a refusal; a connection change or setup link not yet sent to the service is abandoned. A command already sent finishes in the service. The tray stops following the engine, and the tray icon and windows disappear. A tray update queued just before closing does nothing when it arrives.
  2. The app window (WebView2), the runtime notice and the tray icon are disposed. Closing writes no settings.
  3. The connection to the service is closed, the message loop ends and the process exits.
- **With an active print job:** nothing waits: the job belongs to the service, which prints and reports it once (`TrayShutdownLifecycleTests`).
- **Windows sign-out or shutdown** ends the app as before; the service stops at shutdown as described in [print-bridge-service.md](print-bridge-service.md#lifecycle).
- **Confirming the close:** the tray icon is gone, the app's log has "Print Bridge app close requested." and "Print Bridge app closed; printing continues in the Print Bridge service.". Task Manager (Details) shows no `Wasla.PrintBridge.exe`, and `Wasla.PrintBridge.Service.exe` still runs.

Typical client routes (relative to `ServerUrl`):

- `GET api/print-bridge/health`
- `GET api/print-bridge/jobs/pending?max=…`
- `POST api/print-bridge/jobs/{id}/mark-printing`
- `POST api/print-bridge/jobs/{id}/mark-printed`
- `POST api/print-bridge/jobs/{id}/mark-failed`
- `POST api/print-bridge/jobs/{id}/mark-claim-lost` (WAS-342: a claim whose answer never arrived; fails the job, or cancels it when its order is cancelled (WAS-341), only while it is Printing for the calling installation)
- Setup: `api/print-bridge/setup/exchange`, `api/print-bridge/setup/complete`
- Moving to another restaurant (WAS-91), on the server Print Bridge is connected to: `api/print-bridge/setup/transfer/preview`, `api/print-bridge/setup/transfer`

The health response (`PrintBridgeHealthResponse`) has the properties `success`, `tenantName` (the restaurant's name), `deviceName`, `serverTimeUtc`, `machineName` and `installationId`. A client older than WAS-135 reads no restaurant name (it is only logged) until it is updated.

Controllers exist on both **Web** (`PrintBridgeApiController`, setup APIs) and **API** (`PrintBridgeController`). Point `ServerUrl` at the host that actually serves those routes in your environment (often the tenant Web URL in local/dev samples).

## Automatic cut

Print Bridge sends receipts as RAW text, so a printer cuts only when the data asks it to; a cut set in the Windows driver does not apply to these jobs. The Printer tab's **Automatic cut** switch adds the cut.

- **Per printer queue, off by default.** The choice is saved together with the printer it is for (`PrintBridge:AutoCutPrinterName`) and applies only while that queue is the saved printer (`PrintBridgeOptions.CutsAfterEachCopy`, names compared without regard to case). Saving a printer always saves that printer's own choice, so selecting another queue starts with the switch off and never carries the old queue's choice over. The page shows the switch on only for the saved printer, and an unsaved choice stays with the printer it was made for: when the printer shown changes (another selection, or another window saving a different printer), the choice is dropped.
- **What is sent.** Each copy is its own Windows job, and its RAW data comes from one place, `ReceiptPrintData.Encode`, for every copy of an order receipt (first print and reprint, the "Invalid payload" receipt included) and for the test print alike. The text itself, its 32-column layout and its encoding (UTF-8) are unchanged.
  - With the switch on: the text, then a line feed if the text does not already end one, so the last line is printed in full, then ESC/POS `GS V 66 0` (`1D 56 42 00`): feed the paper to the cutting position and cut it partially. Each copy ends with exactly one cut, and nothing else is added.
  - With the switch off no printer command is sent and nothing cuts the paper. Only line ends move it: a receipt printer prints a line, and feeds the paper by that line, only when the line's end arrives. So the last line is ended if it is open, then plain CRLF line ends are added until seven empty lines follow the last printed line (`ReceiptPrintData.TearOffEmptyLines`). These added line ends feed the paper; on the printer measured, seven empty lines bring the last printed line past the tear bar. Empty lines already at the end count, whether they end with CRLF or a bare LF, and so do lines of only spaces or tabs, which print nothing. Nothing is removed: when seven or more empty lines already follow the last printed line, the only thing added is the line end of an open last line (one of only spaces or tabs). An order receipt, which ends with three empty lines, gets four more; the test print, whose last line is the time, gets that line's end and seven more.
- **Test print** uses the same choice and the same rule, so it shows whether the printer cuts and, with the switch off, whether a print tears off without pressing FEED. It sends three lines: `Wasla Print Bridge`, `Test print` and the time.
- **Printers.** The switch needs an ESC/POS printer with an automatic cutter. A printer without one, or one that does not understand ESC/POS, may ignore the bytes or print them as characters, which is why the switch is off by default.
- **Unchanged.** The job pipeline, queue tracking, the print journal and uncertain outcomes ("Needs checking") are unchanged; a claimed job keeps the printer and cut choice of the settings it was claimed with. 80 mm layout and character encoding are separate work.
- **Verification.** Three kinds, kept apart: what was seen on paper, a byte comparison that printed nothing, and automated tests that print nothing.
  - **Seen on paper**, on an HPRT TP80NB on USB (WAS-28, 2026-12-07):
    - Switch on (#189): two test prints and both copies of a two-copy order printed in full, each cut once, partially. Switching it off and on from the Printer tab, saving and reopening the tab showed the saved choice each time.
    - Switch off, test print: before the fix (dev `efecf5f5`) it came out almost blank. With three empty lines after the time line, two of its three lines stayed behind the tear bar; with six, the last line only just reached the tear bar; with seven it tore off complete every time, five prints in a row with the fix on `efecf5f5`. With the fix on `a201f0c1` it came out complete without pressing FEED; with the switch on, the same build printed it in full and cut it once.
    - Switch off, order receipt: on `a201f0c1`, which ends a receipt with three empty lines, only the total line (`TOPLAM`) of order YS-ORDER-44849 came past the tear bar; the dashed line and the thank-you line stayed inside. Printed again with seven empty lines in all (1165 bytes), it came out complete.
    - The rule as it is now, one helper for both prints, was not printed on paper.
  - **Byte comparison, not printed.** Run once, outside the automated tests, between the current code and the builds printed above, with the same time text in the test print on both sides. The test print with the switch off and with it on, and YS-ORDER-44849 with the switch off, give the same bytes, in length and content, as the prints seen on paper. YS-ORDER-44849 with the switch on was never printed on paper; its bytes are the same as #189's code gives.
  - **Automated tests.** The `ReceiptPrintData` tests compare the whole RAW data with the bytes expected: with the switch off, an open last line, zero to seven and more than seven empty lines, an open last line of spaces after seven or more empty lines, bare LF line ends, lines of only spaces or tabs, text that prints nothing, a formatted receipt and the "Invalid payload" receipt; with it on, the cut after an ended and after an open last line. The engine tests run the print paths against a fake spooler and compare the whole data of each receipt copy: two copies with the switch off and with it on, a representative order without customer data whose receipt text the test writes out in full (switch off and on), the "Invalid payload" receipt, and a choice left for another queue. The test print, whose last line is the current time, is matched against its layout anchored at both ends, with the switch off and with it on. One line end too many or too few fails each of these tests. Further tests cover saving and changing the printer, the page contract, the switch in the real page (WebView2) and the save across the real pipe to the service process.
  - **Not verified.** Two copies with the switch off; the "Invalid payload" receipt on paper; other printer models and paper widths; how much paper the added line ends take. `GS V 66 n` comes from the generic ESC/POS command reference, not from an HPRT manual.

## Device identity

- Device display name is managed from the Wasla Web panel / token identity.
- The Windows machine name is device metadata.
  - **Where it goes:**
    - The client sends it in setup requests (`machineName`) and in `X-PrintBridge-Name` on device requests.
    - The server stores it on the device (`PrintBridgeDevice.MachineName`) and returns it as `machineName` in the health response.
    - Engine log lines include it.
  - **Web panel:** the Wasla Web panel shows it on the device list, the device details and the reconnect step of setup.
  - **Desktop app:** the app never shows it. Its page receives only the server-assigned device name or "unknown device" (see [Security model](#security-model)). A device that setup creates without a name is named after the machine on the server (`NormalizeDeviceName`), and the app shows that name only as the device name.
- `InstallationId` is a stable local installation identity synced to the server for device binding.
- A setup link binds an installation to one tenant at a time (WAS-91). While it is registered (active or passive, not removed) to a device of another tenant, the ordinary exchange refuses it, for a new device and for a reconnect, with `installation_registered_to_another_tenant`; the Web panel explains it without naming the other restaurant. Only the approved move below, proven by that device's own token, or that tenant removing the device, frees it. A new InstallationId never stands in for that proof.
- **No device limit; the setup lock stays.** A tenant may have any number of active Print Bridge devices, whatever its plan (packaging decision of 2026-11-17, [billing.md](../architecture/billing.md#plans-and-packaging)). The 3-device limit of WAS-190 (`PrintBridgeDeviceLimits`, `PrintBridgeDeviceQuota`, the `device_limit_reached` refusal and its texts) is removed, and no numeric ceiling replaces it. The new-device exchange, a move, and the Web panel's create and reactivate still take the tenant's setup lock (`sp_getapplock`, `IPrintBridgeSetupTenantLock.AcquireNewDeviceExchangeLockAsync`) in their transaction before they write, the exchange and the move after the installation lock: the setup lock serializes them with the session's end and with the development tenant reset, which removes a tenant's devices under the same lock, and the installation lock with the cross-tenant registration read keeps one computer registered to one tenant. The CLI's `generate-print-bridge-token` takes neither lock (see Known gaps). The cross-tenant registration read uses `READCOMMITTEDLOCK` (see `PrintBridgeDeviceRowReads` below), so it takes no key-range locks. Under `Serializable` the former device count scanned every tenant's devices and held range locks up to the end of the clustered index, so two new-device exchanges of different tenants deadlocked on their inserts and one failed with `device_creation_failed` (deadlock graph: `RangeS-S` held and `RangeI-N` requested on the end of `PK_PrintBridgeDevices` by both); the count is gone and the registration read keeps the read-committed rule. Having no key-range locks is not a guarantee against every possible SQL Server deadlock; WAS-203 below was a different one. The registration read scans the table under read-committed locking, so it can wait for another tenant's uncommitted device row until it commits. `PrintBridgeDeviceConcurrencySqlServerTests` checks on SQL Server that restaurants adding devices at once all succeed, that two writers of one restaurant with more than three active devices wait for each other's setup lock and both add, and that one computer set up for two restaurants at once is registered to exactly one.
- **Device reads during setups and moves (WAS-203).** A move's source token check, the cross-tenant registration read and the active-device count read through `PrintBridgeDeviceRowReads`, which uses only the clustered index on SQL Server. A read through a secondary index keeps its lock on the index key while it looks up the row. A writer locks the row first and then the index key when it changes `RemovedAtUtc` or `TokenHash`, so when one move retired a device, another move's check could lose a deadlock (error 1205) and answer a server error. Reading one index holds one row's lock at a time, so the check waits until the writer commits, then sees the committed row. No migration is needed and nothing retries. `PrintBridgeTransferSqlServerTests` holds each of those reads against a writer of the same row. The app treats any 5xx from a move as "not known" and repeats its pending move, so an unexpected server failure never counts as a refusal. Measured on SQL Server 2025 LocalDB (WAS-205): these scans read about 43 pages per 1,000 device rows, 1 ms at 3,900 devices and 4.5 ms at 39,000 (median), and under 4,000 polls a second they waited a little longer on other restaurants' per-poll updates (4.8 ms instead of 3.4 ms at 19,600 devices). They run only during setups and moves.
- **Other device reads (WAS-205).** Device authentication on every request (`PrintBridgeAuthService`), the Web panel's device list, the setup status and Central Admin's tenant list read in two statements through `PrintBridgeDeviceRowReads`: the ids from one index alone (`IX_PrintBridgeDevices_TokenHash` or `IX_PrintBridgeDevices_TenantId_RemovedAtUtc`), then the rows by key alone. In one statement they sought a secondary index and looked up each row, the WAS-203 shape: on SQL Server with 2,000 restaurants, each lost a deadlock (1205) to a token regeneration or a device removal of a device it read, and real `RegenerateTokenAsync` and `RemoveDeviceAsync` against concurrent polls produced about 100 such deadlocks in 150 rounds each. The reader was always the victim: a failed poll, a failed devices page, or setup status showing printing as unknown. Now no statement holds an index key while it waits for a row, so these reads wait for the writer instead. The rows of the second statement are as of after the first, so authentication checks the token again on the row (a token revoked in between is rejected) and the tenant reads check the tenant and removal again. The second statement filters by key only: another predicate let SQL Server choose the secondary index again, which brought the deadlock back. Cost: one more round trip; at 39,000 devices authentication reads 3 + 3 pages (and 3 of `Tenants`) instead of 6 + 3, and a restaurant's device list 3 + 3 instead of 12. No migration: covering indexes would help only the rare scans above, and one covering the frequent reads would have to include `LastSeenAt`, which every poll writes. Central Admin's tenant detail reads one page of a restaurant's devices and the counts over all of them through the clustered index alone (`PrintBridgeDeviceRowReads.ByTenant`: `READCOMMITTEDLOCK, INDEX(1)`, the shape of the setup reads above), so it holds no secondary index key either, and it checks the tenant and removal on the row. The server orders and cuts the page and aggregates the counts: at most 50 rows and one row come back, and no list of device ids is read or sent, whatever the number of devices. The price is a scan of the device table in each of the two statements, which can wait for another restaurant's uncommitted device row, as the setup reads do (about 43 pages per 1,000 devices; measured for the setup reads at 4.5 ms with 39,000 devices). Reading the page from an index alone would need a covering index, a migration not made. `PrintBridgeDeviceReadSqlServerTests` holds each read against a writer of the same row; a deadlock fails the test.

## Moving to another restaurant (WAS-91)

Opening a setup link of restaurant B on a Print Bridge connected to restaurant A never replaces the connection silently. The user approves the move in Print Bridge itself; nobody has to remove the device in A's Web panel first.

**Server trust.** `PrintBridgeServerTrustPolicy` decides which servers a setup link may name. Release builds accept only HTTPS Wasla Orders hosts, classified by `WaslaHostClassifier` exactly as the server does: `wasla.tr`, `www.wasla.tr`, `app.wasla.tr` and `{slug}.app.wasla.tr`. Look-alike suffixes, extra labels, reserved names, credentials in the address and plain HTTP are refused. `localhost`, loopback addresses and `wasla.local` with its subdomains (HTTP or HTTPS) are accepted only by Debug builds. The earlier allowlist (`wasla.com`, `wasla.app`, and the development hosts in every build) is gone. A `ServerUrl` in a setup answer is saved only when it has the link's origin; otherwise the link's server is saved. Setup requests (exchange, preview, move and completion) go through `PrintBridgeSetupHttpClientFactory`, whose handler never follows a redirect (`AllowAutoRedirect = false`), so the token, the code and the generated credentials are sent once, to the server they were meant for. A redirect answers an exchange as a failed setup, a preview as `CurrentConnectionUnverified` and a move as an unknown result, which keeps the pending change for recovery. `PrintBridgeSetupRedirectTests` and `PrintBridgeConnectionTransferTests` check 300–308 over real loopback sockets. Device requests follow the same rule since WAS-191 (see [Authentication](#authentication)); the health check after a setup or move then leaves it saved but unverified, as any other failed check does.

**Flow (`PrintBridgeAutoSetupCoordinator`).**

1. The WAS-58 guard is checked first; a print job in progress refuses the link before any request.
2. Without a saved token, the ordinary exchange runs at the link's server (first setup, unchanged).
3. With a saved connection, its *own* server is asked (`transfer/preview`, read-only) with the saved token in `X-PrintBridge-Token` and the link's code and server. The token never goes to the link's server. A saved server that setup links cannot verify (for example an address typed by hand) gets neither the code nor any request.
   - Same restaurant → the ordinary exchange (same-tenant reconnect, unchanged, no question).
   - Saved token rejected (removed, disabled, revoked, other installation) → no verified connection to keep → the ordinary exchange, which the server still refuses while this computer is registered to another restaurant.
   - Unreachable, timeout, 404, 429 or 5xx → `CurrentConnectionUnverified`: nothing sent to the link's server, nothing changed.
   - Invalid or expired code, a link whose server is not the session's, a reconnect device that B turned off, a receipt still Printing for this computer at A (server recheck) or a conflicting registration → refused before asking.
4. Another restaurant → the native confirmation (`ShellConfirmDialog.ForConnectionTransfer`): "This application is currently connected to A. If you continue, this computer will stop printing A's orders and connect to B" (only this computer: A's other devices keep printing), with both restaurants (as the server verified them) and both server hosts, nothing secret. Cancel has the initial focus; Escape, Enter on that focus and closing the window cancel. The guard lease is released while the user decides, so A keeps printing; it is taken again after approval, and a job started meanwhile refuses the move before any request. A declined move sends nothing more and leaves the settings file byte-for-byte unchanged.
5. After approval, Print Bridge generates the destination token and a completion credential (32 random bytes, Base64Url, the server's own format) and writes them, with the saved token, the code and both servers, to `pending-connection-change.json` **before** requesting the move. If that write fails, nothing is requested.
6. `transfer` on the same (current) server. In one serializable transaction, under the installation lock and both tenants' locks (in a fixed order), the server checks both proofs again (A's device: valid token, active, not removed, bound to exactly this installation; B's session: unexpired, unused, created for the link's server) and conflicting registrations, then uses the code, creates B's device (named after the machine, never after A's name for it) or binds B's reconnect device, stores only the hash of the app's token, and retires A's device with the soft removal of the Web panel (`RemovedAtUtc`, inactive, token hash replaced). A's device keeps its record and A keeps its print history; it leaves A's list and active count. Nothing moves between tenant databases.
7. Print Bridge saves B's server and token in one settings write, deletes the pending change, checks health with the new token and reports completion, which also forgets the retired token's hash.

**Recovery.** The server keeps no plaintext secret, and the session records the retired device and its former token hash, so the identical request (same old token, code, installation, new token and completion credential) is answered with the same result and changes nothing, until the session is completed or for `TransferRecoveryWindow` (7 days). A duplicate that races the first request is answered as a repeat, whether it waited for the locks or its checks already saw the stored move (the code used, the source retired). Every other variation is refused. A pending change that cannot be read for the moment (another program holds it) is kept, never set aside; only content that is not a pending change is. A move finished while a different setup link is being opened is reported as such (`PreviousChangeCompleted`), and that link is not applied. A health check cut short after the move was saved reports "saved, not verified", never a failure.

| Interruption | Outcome |
|--------------|---------|
| Answer lost, timeout, 5xx, a redirect | Repeated after 1 and 3 seconds (never to the redirect's target); then `ChangePending`: the pending change is kept and tried again every minute and at the next start, and before any later setup link |
| Process exit or crash after the request | At the next start the pending change is repeated and its result saved |
| Settings file cannot be written | `ChangePending`; the old settings and the pending change stay; the next attempt saves the result |
| The request never reached the server and the code expires | The repeat is refused as invalid; the pending change is discarded and A's still valid connection stays |
| The connection was changed by hand meanwhile | The pending change no longer matches and is discarded without being applied |
| Refused by the server (code, source, printing, conflict) | Nothing was stored; the pending change is deleted |

While a move is pending, A's token either still works (the move was not stored, so A still owns the computer) or is rejected (it was stored), so no job of the wrong restaurant is ever printed, and there is never more than one usable binding.

**Concurrency.** The installation lock serializes every setup write that binds one installation; the cross-tenant registration check reads with `READCOMMITTEDLOCK` on SQL Server so that unrelated setups of different tenants take no key-range locks on each other's devices. `PrintBridgeTransferSqlServerTests` race moves of one computer to two restaurants, a move against an ordinary exchange of the same code, the same move twice, and two moves into one free place, and deleting the restaurant a move left.

**A move and an ordinary exchange of the same code (WAS-254).** The ordinary exchange marks its session with one autocommit compare-and-set and takes no setup lock before it, so the installation and tenant locks of a move do not keep it out. The move read the session with a shared lock, held to its commit: the exchange's update took the row's update lock beside it and waited for the move to finish reading, while the move's own write of the session waited for that update lock. SQL Server ended it as a deadlock (error 1205): usually the exchange was the victim and answered 500, otherwise the move answered `Failed`. Either way the code stayed single-use, but one side failed with a server error instead of a refusal. The move now reads its session with `UPDLOCK` on SQL Server (`SessionForUpdate`), held to its commit: an exchange that comes second waits holding nothing and then finds the code used (refused as invalid or expired), and a move that comes second waits and finds the code used (`InvalidOrExpired`). No migration, no retry. `PrintBridgeTransferSqlServerTests` holds a move right before its write until `sys.dm_exec_requests` shows the exchange waiting for the move's lock on the session row; without the update lock it deadlocks every time.

**Migration and rollback.** `20261107105613_AddPrintBridgeSetupTransfer` adds two nullable columns to `PrintBridgeSetupSessions`: `SourcePrintBridgeDeviceId` (a plain reference to the other tenant's retired device, deliberately without a foreign key, so deleting that tenant, which cascades to its devices, is not blocked) and `SourceTokenHash` (`nvarchar(88)`). Existing rows are not rewritten. Rolling it back drops only those columns; retired source devices stay removed. Roll back only when no move is pending: a Print Bridge with a pending change would then get 404 for its repeat and keep trying, and needs a new setup link. Deploy the server before handing out a Print Bridge build with this change: against an older server the preview answers 404 and a configured Print Bridge refuses setup links (`CurrentConnectionUnverified`) until the server is updated. Older Print Bridge builds against the new server keep working for first setups and same-restaurant reconnects; a link that would move them is refused (they show their generic "invalid or expired" text) instead of being applied silently.

## Devices page presence (Web panel)

- Connection status comes from `PrintBridgeConnectionStatusCalculator`: **Connected** while the last heartbeat is at most 60 seconds old, **Recently seen** up to 5 minutes, then **Disconnected**; an inactive device is **Inactive** and a device that never connected is **Never connected**. Connection status is separate from registration (active/passive), setup sessions and printer readiness.
- The `/print-bridge/devices` list shows Connected as **Online**. Recently seen, Disconnected and Never connected all show as **Offline** there, and a passive device's connection shows as **Unknown**; the device details page shows the finer status label.
- The Live Screen's warning (WAS-340) has its own threshold: it says Print Bridge is not connected when no active device made a request for 2 minutes. Between 2 and 5 minutes the device details page still says Recently seen while the Live Screen warns; the list already says Offline after 60 seconds.
- Where the restaurant sees a receipt that is not printing (WAS-340): the Live Screen header, for every Live Screen role, counts receipt jobs Pending for a minute, Printing for three minutes and Failed within two hours (while still the order's latest receipt), beside that device warning; the affected orders' cards carry a marker. The server cannot see the printer itself: a printer that is off, paused or out of paper leaves the job Pending (see [Job flow](#job-flow)), so it shows as a waiting receipt. See [../orders/live-screen.md](../orders/live-screen.md#receipt-printing-warning-header-and-cards).
- The list's initial state and `GET /print-bridge/devices/list` return the same read-only snapshot (`PrintBridgeDeviceSnapshot`, tenant-scoped, `CanManagePrintBridgeDevices`, not cached). The page reads it again every 15 seconds while the tab is visible, as soon as a hidden tab becomes visible, and after an active/passive toggle. Only one request runs at a time, an older snapshot never replaces a newer one, and a failed background refresh keeps the last state without a message.
- The snapshot carries `serverTimeUtc` and the calculator's thresholds. When a Connected device's heartbeat ages past the threshold by the server's clock, the page shows it as Offline without a reload and immediately asks the server to confirm.
- Every snapshot time is UTC with `Z`. The page shows times with `Intl.DateTimeFormat` in the current UI culture and the Türkiye time zone (`Europe/Istanbul`), as the Live Screen does; a missing or zone-less time shows the "never" placeholder.
- The refresh is a fallback; there is no push channel yet. A future SignalR consumer should call `window.WaslaPrintBridge.refreshDevices()` instead of rendering devices itself.
- The recent print-job history below the list reads `GET /print-bridge/print-jobs` every 3 seconds. Both regions keep the user's place (WAS-132): a region is rebuilt only when its markup changed. While text is selected in it, or the control with keyboard focus would not exist in the new markup, the update waits, so a refresh never moves focus into or out of the region. A waiting update is explained by the region's status line (`PrintBridge.UpdatesPaused`, a polite `role="status"` written once) and is applied as soon as focus moves or the selection ends, without waiting for the next refresh. Otherwise the same control (the same device's switch or details link, the same job's reprint button) gets focus back and the table keeps its scroll position. Polling intervals are unchanged.

## New device tokens in the Web panel

- A token issued on the setup page (manual setup) or by Regenerate token on the device details page is shown once, in a read-only field that starts masked. Show token / Hide token changes only the field's type; the field's value is the token's single copy on the page, and Copy works while it stays masked. Dismissing the details page's token box clears the value. The token is never written into an HTML attribute.
- The same rules are explained in the shared device topics (`_PrintBridgeDeviceTopics`), shown in the guided device guide and on Help.

## WebView2 desktop app (WAS-53, WAS-54, WAS-57, WAS-65, WAS-63)

The only Print Bridge UI. WAS-53 added the secure shell and a status view, WAS-54 the daily-use features, WAS-57 connection setup, operational settings and tray navigation, WAS-65 removed the earlier WinForms window and every route to it, and WAS-63 added controlled updates. The page renders host state and sends allowlisted commands; polling, claiming, printing, retries, history, settings and the device token stay in `Wasla.PrintBridge.Core`, and privileged desktop actions stay in the host.

| Area | Contents |
|------|----------|
| Header | Wasla logo and "Print Bridge" (the heading is named "Wasla Print Bridge"; below 36rem only the logo shows), compact connection status (text and dot), language picker |
| Overview | Connection state with a localized explanation and the next step for every problem (connect, reconnect, choose printer, check connection, start, show diagnostics); test-mode notice; printer and its state; listening state and device name; last contact; latest print job; today's jobs, failures and last print time |
| Printer | Printers the service can use (installed for all users of the computer; WAS-61), refresh, save, automatic cut for the selected printer (off by default; see [Automatic cut](#automatic-cut)), printer state (including "installed only for your Windows account"), test print, test-mode notice |
| History | Today / last 7 days / last 30 days, order search, pages of 20 rows (read from the service page by page), status labels, failure category (printer, server or other), reprint of printed rows after an inline confirmation; a receipt whose paper outcome is unknown after an interruption shows "Needs checking" with **It printed** / **It did not print** (WAS-61) |
| Settings | Wasla connection (state; **Connect**, **Reconnect** or **Change connection** opens the native connection dialog; check; reset with a native confirmation), printing behavior (test mode and the three poll intervals), language, theme note, updates (installed version, **Check for updates**, **Update** after a native confirmation, progress, **Cancel**; see [Updates](#updates-was-63)), diagnostics (app version, WebView2 Runtime version, listening state, last contact, last error category, printer, test mode, open log folder) |
| Action bar | Start or Stop, Test print, Check connection; always visible below the scrolling content |

Test print is single-flight and refused in test mode with the engine's localized message. Saving a printer accepts only a name the host listed from Windows, uses `PrintBridgeSettingsValidator` and the settings store, and replaces the options object, so a job that is already printing keeps the printer it was claimed for.

### Logo

Print Bridge shows the canonical Wasla logo owned by Wasla.Web (`src/Wasla.Web/wwwroot/images/brand/wasla-logo.svg`; see [../frontend/design-system.md](../frontend/design-system.md#logo)). The project links that file instead of keeping a copy, so both apps always ship the same bytes:

- `shell-ui/wasla-logo.svg` (copied on build and publish) for the WebView2 page header. It is served from the shell origin, which the page's `img-src 'self'` allows.
- An embedded resource for the native windows: `WaslaLogo` (`UI/WaslaLogo.cs`) fills the SVG's vector paths with GDI+, so it stays sharp at every DPI and keeps its aspect ratio. It is the brand mark of the connection and confirmation dialogs and of the WebView2 Runtime notice. If the drawing surface is mirrored by a right-to-left layout, it flips back, so the wordmark is never shown back to front.

`WaslaLogoTests` check that both shipped copies equal the Web asset, that the geometry and colour are read exactly, and the mirrored case. The tray icons (status dots drawn at runtime) and the executable have no Wasla logo; there is no dedicated icon artwork yet.

### Connection dialog

The server URL and device token are entered in a host-owned native dialog (`ShellConnectionDialog`) drawn in the app's palette (light or dark from the Windows app theme, the same orange accent, rounded border-first controls, the Wasla logo) and owned by the app window, so it reads as part of the app. The logic is in `ShellConnectionSetup`; it reuses `PrintBridgeSettingsValidator`, the setup-link paste guard, the API client and the settings store.

- The title and introduction follow why it opens: **first setup** (no token), **reconnect** (the token was rejected or reset) or **change** (a token is saved). The address field is prefilled with the saved address (not the built-in `localhost` default); the token field always starts empty and masked.
- **Show** reveals only what was typed in this dialog. The saved token is never loaded into it and cannot be shown again. In change mode an empty token keeps the saved one, which the dialog says without showing it.
- **Connect and save** validates locally first (empty or malformed URL, query or fragment, empty token, a pasted setup link). It then checks the candidate with `IPrintBridgeEngine.CheckConnectionAsync`, which calls the health endpoint with the candidate URL and token and changes neither the settings nor the engine state, so a rejected candidate never clears the saved token. Only after the check succeeds does `ApplyVerifiedConnectionAsync` stop listening, write the settings file (before the in-memory settings change, so a failed write changes nothing), clear the server-assigned device name when the token changed, record the verified contact and resume listening (always for first setup and reconnect; for a change only if it was listening). "Connected" is shown only after this.
- While a print job is in progress (from its claim, `mark-printing`, until its last report, `mark-printed` or `mark-failed`), the verified connection is not applied, so the job's remaining reports never go to the new connection. `ApplyVerifiedConnectionAsync` returns `PrintingInProgress` before anything is stopped or written, so the saved connection and printer stay as they were and the job finishes once on the saved connection. The dialog says that nothing was saved and keeps the input for another try. From that check until listening has stopped, the engine leaves new jobs pending; they are claimed after the change.
- Failures keep the typed input while the dialog stays open and show a localized, actionable message in an alert region, mark the field, describe it to assistive technology and move focus there: token rejected (token field), server unreachable, certificate error, wrong address or a redirect, which is not followed (address field), timeout after 30 seconds, disabled device or installation conflict.
- **Cancel**, Escape and the close button leave the saved settings byte-for-byte unchanged and cancel a check in progress. Once saving has begun the dialog stays open until it finishes. Repeated clicks do nothing while it works. Exiting the app from the tray abandons a change that has not been written yet.
- The page receives only the localized result (`operation.result` for `connection.openSetup`) and the refreshed snapshot, without a restart or reload. When the bridge is connected but no usable printer is chosen, the page is sent to the Printer tab.
- Keyboard: Tab follows the visible order (address, token, Show, Connect, Cancel), Enter connects, Escape cancels. Arabic mirrors the dialog; the address and token fields stay left-to-right.

### Operational settings

The Settings tab edits exactly test mode and the idle, busy and error poll intervals. The page sends one typed command (`settings.save`); there is no generic "write a setting" command. The host validates with `PrintBridgeSettingsValidator` (idle 1–300 s, busy 1–60 s, error 1–300 s, also sent to the page as ranges), writes the settings file and replaces the in-memory options. The engine reads these values for every poll and job, so they apply from its next check without a restart; a wait already in progress finishes first. The form shows the saved values unless the user is editing, marks unsaved changes and invalid fields, and keeps a draft only until the host reports those values as saved.

Turning test mode **on** needs a native confirmation, because in test mode new receipt jobs are not printed on paper but are still reported to Wasla as printed. The page alone cannot turn it on. Turning it off needs no confirmation.

### Updates (WAS-63)

The app's part of the design in [print-bridge-updates.md](print-bridge-updates.md); the service downloads, verifies and pauses printing. `ShellUpdates` (host) builds the Settings section from the service's update state and its own part, and `PrintBridgeServiceClient` is the app's `IPrintBridgeUpdates`.

- **Section.** Installed version, one status line in the user's words, a download bar (`<progress>`, labelled, with the percentage formatted for the language) and only the buttons the host offers: **Check for updates**, **Update** (**Try again** after a failed or unapplied attempt) and **Cancel**. A button stays visible and busy until its request is answered; when the focused button goes away, focus moves to the next one or to the status line. Progress and results are announced through the polite live region, failures through the alert region; download percentages are not announced.
- **Stages** (`ShellUpdateStages`): unavailable (no service), unsupported, idle, checking, up to date, available, downloading, checking the download, waiting for printing to finish, ready (an attempt this app did not start: cancellable, never opened from here), opening the setup, setup open, installing (the new version waits for Windows Installer's commit: not cancellable), updated, not installed (previous version still installed), cancelled and failed. **Cancel** is offered while downloading, verifying, waiting, ready and opening, not while the setup is open (it is cancelled in its own window) or installing.
- **Failures** are grouped (`ShellUpdateFailures`): download/network; verification (size, SHA-256, not signed, invalid signature, other publisher, other version, or the app's own check: "the download could not be verified and was deleted; nothing was installed"); printing in progress (try again shortly); interrupted; expired (the setup was not run in time); storage; unexpected version (contact support); setup (it could not be opened). The technical code goes to the app log only (once per attempt); the page never receives a code, a hash, a size or a path.
- **Unsigned copies.** When the service reports `Supported = false` (every development build), the section says that updates come with signed Print Bridge releases and that this copy is a development build; no button is offered and the commands are refused.
- **Check** asks the service (`update.check`) and remembers the newer version for this session. A check made after an attempt ended replaces that attempt's result in the section.
- **Start** shows a native confirmation owned by the app window (`ShellConfirmDialog.ForUpdate`, mirrored in Arabic with the versions left to right; Cancel has the initial focus and answers Escape and Enter). It names the installed and the new version and says that printing pauses while it installs, that the setup opens, Windows asks for administrator permission and Print Bridge closes. Declining sends nothing and shows nothing. Confirming asks the service to prepare exactly the version the last check found; the page never names one.
- **Opening the setup.** When the attempt this app started reports the verified setup ready, the app checks it again before it runs it: the path must be absolute and directly in `PrintBridgePaths.UpdatesDirectory` (full paths compared), the release built from the state (version, file name, size, SHA-256) must be complete, this app must be validly signed (`PrintBridgeAuthenticode.OfRunningExecutable`), and `PrintBridgeSetupVerifier.Verify` must pass with this app's publisher and version. Only then is it started once, unelevated and without arguments (`Process.Start` with `UseShellExecute`), so its full window opens and it asks for administrator permission itself. A refused check or a setup that cannot start cancels the attempt (printing resumes) and shows the failure; a refused permission prompt, or a setup that ends while the service still reports the same attempt ready with the installed version unchanged, cancels it and shows "not installed". The app never elevates and never exits on its own: an installing setup closes it.

### Navigation and tray

The WebView2 app is the only Print Bridge window (WAS-65). There is no other window, no setting that selects one and no fallback to one.

| Entry point | Opens |
|-------------|-------|
| Start without a usable connection (no server URL or device token saved: a new installation, or after **Reset connection** or a rejected token) | The app window on Overview, whose next step is **Connect**; it opens the native connection dialog in first-setup or reconnect mode |
| Start of a configured installation (server URL and device token saved) | Nothing: the tray icon only. Listening starts on its own when a printer is chosen as well |
| Tray Open, double-click | The app window (one instance), brought forward |
| Tray Print history / Settings | The app window on the History / Settings tab |
| Tray Printer test | Native message box with the result (no window) |
| Setup link (`wasla-printbridge://setup`) | Applied in the app window; result shown there, Printer tab when a printer is missing |
| Any of the above when the WebView2 Runtime is missing, too old or the app fails to start | The runtime notice (below); the tray and the engine keep running. A setup link is still applied and its result shown in a message box |

The tray menu has exactly Open, Print history, Printer test, Settings and Close app (printing continues), below a disabled line with the connection state. While the service cannot be reached, cannot print (another engine holds the lock, the data folder is not protected) or speaks another protocol version, the line and the app window say so (`RuntimeIssue.ServiceUnavailable`, `ServiceIncompatible`, `EngineHeldElsewhere`, `DataFolderNotSecured`) and no action is offered.

The app window keeps no settings of its own: it reads the settings the service reports each time it renders (never the token: only whether one is saved). The settings file's `Ui` section holds only `Language`, `StartWithWindows` and `MinimizeToTray`; the last two have no effect: the setup starts the app at every user's sign-in (`HKLM` Run entry, WAS-62), which a user can turn off in Settings → Apps → Startup. The language is the service's saved `Ui.Language`; until the app reaches the service it uses Turkish. Any other key in that section is ignored when the file is read and dropped the next time the settings are saved. Max jobs per poll has no UI and stays a settings-file value.

Not in the app on purpose: a live log viewer (log lines contain the server URL, machine name, printer names and file paths; **Open log folder** in Settings → Diagnostics opens them in File Explorer), the Windows machine name and the settings file path (secret boundary).

### Runtime dependency and recovery notice

The app window needs the Microsoft Edge WebView2 Runtime (Evergreen), version 120.0.2210.55 or newer (`WebView2RuntimeProbe`). It is checked each time a window is requested. When it is missing or too old, or the app window fails to start (runtime error, page failed to load, browser process exit), the tray shows `WebView2RuntimeNotice` instead:

- A small native window in the app's palette (light or dark from the Windows app theme, the Wasla logo) with a title, one message and a **Close** button: the window needs the Microsoft Edge WebView2 Runtime, which is missing or cannot be used; receipt printing continues in the background. On a computer Print Bridge's setup installed (WAS-62), the message says to choose **Repair**, which starts the installed setup's repair (`PrintBridgeInstalledSetup`: the setup's cached copy from its Installed Apps registration, `/repair`; Windows asks for administrator permission). The repair installs a missing or too old runtime; its last page opens the app again. If the setup cannot be started, the notice stays open and says where to repair it (Settings → Apps → Installed apps). Without the setup (a development or support copy) the message says to run Print Bridge's setup. Enter clicks Repair, Escape closes. Resource keys `RuntimeNotice.Title`, `RuntimeNotice.Message`, `RuntimeNotice.MessageRepair`, `RuntimeNotice.Repair`, `RuntimeNotice.RepairFailed` and `RuntimeNotice.Close`, in TR, EN, AR and RU.
- Arabic mirrors it right to left. It scales with the monitor's DPI, has a taskbar button (there is no owner window), and Enter, Escape and the button close it; the message is also its accessible description.
- One notice at a time: asking again (any tray entry, double-click, a setup link, a start without a connection) brings the open notice forward. After the app window failed to start, the notice is shown for the rest of the session.
- The tray, the engine, polling, printing, history and setup links keep working. A setup link is applied, and refused while a print job is being completed (WAS-58), exactly as with the app window; its result is shown in a message box. Manual connection setup needs the app window, so without the runtime a new device can be connected only through a setup link.
- The setup installs the runtime when it is missing, and its repair does again ([print-bridge-installer.md](print-bridge-installer.md#webview2-runtime)). Rollback is the previous signed package, never a second window in this one.

### Security model

- The page is served only from the packaged `shell-ui` folder through a synthetic origin, `https://shell.printbridge.invalid` (`.invalid` never resolves), mapped with `CoreWebView2HostResourceAccessKind.Deny`. No other folder is mapped.
- `index.html` sets a restrictive CSP: `default-src 'none'`, scripts and styles from `'self'` only, `connect-src 'none'`, no frames, objects, workers or forms, `base-uri 'none'`, and Trusted Types (`require-trusted-types-for 'script'`), so `eval` and string-to-HTML sinks fail. No remote scripts, fonts, styles or analytics.
- Every sub-resource request outside the shell origin gets 403 from the host (`WebResourceRequested`), in addition to the CSP.
- Top-level navigation is allowed only to `/index.html` on the shell origin. Frame navigation, new windows and popups, downloads, external URI schemes, basic authentication and every permission request (camera, location, notifications and so on) are denied. Certificate errors are cancelled.
- `ShellSecurityProfile`: host objects, default context menus, autofill, password saving, script dialogs, status bar, swipe navigation, external drops and SmartScreen lookups are off in every build. DevTools and browser accelerator keys are enabled only in Debug builds; Release builds disable them.
- The page has no access to the device token, server URL, installation id, Windows machine name or tenant identifiers: no host message has such fields, and nothing is stored in `localStorage`, `sessionStorage` or cookies. The device name is the one assigned in the Wasla Web panel, or "unknown device".
- The page has no credential fields. Credentials are entered only in the native connection dialog, which the page can open (`connection.openSetup` carries only a request id) but never read. Resetting the connection, turning test mode on and starting an update ask in a native dialog the page cannot answer.
- Privileged actions take nothing from the page: `IShellNativeActions` methods have no parameters, except the update confirmation, which is given the versions the host and the service know. Open log folder opens only `PrintBridgePaths.ProgramDataLogDirectory` in File Explorer; logs are never rendered in the page. The only program the app starts is the setup the service staged in its updates folder, after the app's own check (see [Updates](#updates-was-63)); the page cannot name a version, a path, an argument or an attempt. Native dialogs are shown from a posted callback, never inside the WebView2 message handler.
- Every state-changing command carries a request id. The host executes an id once (it remembers the last 256), runs at most one operation per group (engine, connection test, connection setup, reset, printer refresh, printer save, test print, reprint, settings save, update check, update start, update cancel) and answers a second request with `busy`. While the connection dialog is open, start, stop, connection checks and reset wait, and the reverse; an update check and an update start (its confirmation included) wait for each other. Busy state shown in the page comes from the host. Engine calls time out after 30 seconds; the connection dialog has no time limit, its server check does.
- Results are localized resource text. Exception text, server URLs, file paths and raw print errors never reach the page; an unexpected failure shows a generic message.
- History rows carry opaque per-session handles (`h` plus 16 hex digits). Only the host maps a handle to a job, so the page never sees job or order ids, receipt content or error text.

### Message contract (version 5)

Messages are JSON strings `{ "version": 5, "type": "…", "payload": { … } }`, at most 1024 characters from the page (`ShellMessageContract`, `ShellMessageParser`, `shell-model.js`). [Automatic cut](#automatic-cut) raised the version from 4: `printer.save` gained `autoCut` and the snapshot's printer gained `autoCut`, which a version 4 page or host would reject. WAS-63 had raised it from 3: `update.check`, `update.start` and `update.cancel` were added and the snapshot gained `update`, which a version 3 page would reject. The page and the host ship together in one package, so only version 5 is accepted on either side. WAS-57 had raised it from 2 (`connection.openSetup` became a tracked command, `settings.save` and `ui.navigate` were added, and the snapshot gained the operational settings). WAS-65 removed the page's command that opened the earlier WinForms window without raising the version: no remaining message changed its meaning, and the host rejects the removed type like any unknown type.

| Direction | Type | Payload |
|-----------|------|---------|
| page → host | `ui.ready` | `{}`; the host replies with a full snapshot, then any queued tab request or setup-link result, and lists printers once. Repeats are harmless. |
| page → host | `snapshot.request` | `{}` |
| page → host | `language.change` | `{ "culture": "tr-TR" }`; exactly one of `tr-TR`, `en-US`, `ar-SA`, `ru-RU` |
| page → host | `engine.start`, `engine.stop` | `{ "requestId" }`; start is refused while a reconnect is required |
| page → host | `connection.openSetup` | `{ "requestId" }`; opens the native connection dialog and is answered when it closes |
| page → host | `connection.test`, `connection.reset`, `printers.refresh`, `printer.testPrint`, `logs.openFolder` | `{ "requestId" }` |
| page → host | `printer.save` | `{ "requestId", "name", "autoCut" }`; `name` 1–256 characters, no surrounding spaces or control characters, must be an installed printer; `autoCut` is `true` or `false`, that printer's [automatic cut](#automatic-cut) choice |
| page → host | `history.query` | `{ "requestId", "range", "page", "search"? }`; `range` is `today`, `last7Days` or `last30Days`, `page` 0–1000, `search` up to 64 characters |
| page → host | `history.reprint` | `{ "requestId", "itemRef" }`; a handle from `history.result` |
| page → host | `history.resolve` | `{ "requestId", "itemRef", "printed" }`; a handle of a "needs checking" row and the user's answer (boolean). Added by WAS-61 without raising the version: the page and the host ship together |
| page → host | `settings.save` | `{ "requestId", "testMode", "idlePollSeconds", "busyPollSeconds", "errorPollSeconds" }`; a boolean and three whole numbers in 0–86400 (the host applies the real ranges and explains a refusal) |
| page → host | `update.check` | `{ "requestId" }`; the host asks the service for a newer release and remembers it for this session (WAS-63) |
| page → host | `update.start` | `{ "requestId" }`; the host asks in a native confirmation, then asks the service to prepare the version its last check found. Answered when the confirmation closes (declined: `cancelled` with an empty message) or the service accepted the attempt |
| page → host | `update.cancel` | `{ "requestId" }`; cancels the attempt shown, unless it is installing or the setup this app opened is running |
| host → page | `snapshot.updated` | Connection, engine, device, printer (with the installed list and `autoCut`, true only for the saved printer's own choice), activity, latest job, allowed actions, busy flags, diagnostics, test mode, operational settings (saved values and ranges), `update` (below), languages and localized strings |
| host → page | `operation.result` | `{ "requestId", "operation", "outcome", "message" }`; outcome `succeeded`, `failed`, `busy`, `rejected` or `cancelled` (a repeated request id gets no second answer). A setup-link result arrives as `connection.openSetup` with `requestId: null` |
| host → page | `history.result` | `{ "requestId", "history" }`; one page of rows |
| host → page | `ui.navigate` | `{ "tab" }`; `overview`, `printer`, `history` or `settings` (tray entries, or the Printer tab after connecting without a printer) |

Request ids match `^[A-Za-z0-9][A-Za-z0-9-]{7,63}$`; the page uses `crypto.randomUUID()`.

The snapshot's `update` (`ShellUpdateView`): `installedVersion`, `supported`, `stage` (one of `ShellUpdateStages`), `label` (localized, empty when there is nothing to say), `availableVersion` (from the host's last check, or null), `targetVersion` (of the current or last attempt, or null), `downloadPercent` (0–100 while downloading, or null), `progress` (that percentage formatted for the language, or null), `failure` (one of `ShellUpdateFailures`, exactly when `stage` is `failed`), `actions` and `busy` (`check`, `start`, `cancel`). It has no code, hash, size, path or attempt id.

Rules:

- The host accepts messages only from the shell document. It rejects unknown types, other versions, unknown or duplicate properties, non-object payloads, unexpected or invalid payload fields, malformed JSON and oversized messages, and logs only the rejection reason and length.
- Commands map to a fixed enum; no page string ever selects a host method, and no host object is exposed.
- The page renders what the host sends and never derives connection or print state. All host messages share one `sequence`; the page drops older or repeated ones. A command is shown as done only when its `operation.result` arrives; the page stops waiting after 45 seconds and then shows host state again (the busy flag of an open connection dialog keeps its button busy). Language changes are applied by the host (saved as `Ui.Language`) and confirmed by the next snapshot.
- The app reads the engine through `IPrintBridgeStatusSource` and changes it only through `ShellOperations`, which uses `IPrintBridgeEngine` (start, stop, connection test, check and apply, reset, test print, history, reprint) and, for updates, `ShellUpdates` over `IPrintBridgeUpdates` (check, prepare, cancel). It has no timer, poll loop or HTTP client of its own; its only background work is the update step that checks and opens the staged setup and waits for it to exit. Engine notifications from background threads are coalesced into one UI-thread update, and unchanged snapshots are not resent. Closing the window hides it to the tray.

### Dates, theme and accessibility

- Operational times (orders, print jobs, contact, test print, receipts) use the Gregorian calendar in every language, including Arabic, whose culture default is Umm al-Qura. `GregorianCulture.For` (`Wasla.Application.Printing`) keeps the language's names, separators and era marker and changes only the calendar. It is used by `PrintBridgeDateTimeFormatter` (the app snapshot and history), `ReceiptLabelLocalizer.GetCulture` (receipt times) and the engine's test print.
- Receipt amounts (lines, option surcharges, subtotal, delivery, total) are printed in one format whatever the PC's culture: two decimals with a point, no currency sign, matching the receipt preview in Web. Option surcharges used the PC's culture until WAS-44 (`12,50` next to `12.50` on a Turkish Windows PC). A removed ingredient is printed as `  -  Soğan (çıkarıldı)`, every other option with a `+` (WAS-352; a Print Bridge older than this prints `+` for both). Items and options come in the order of the server's payload, which is the order every screen shows ([../frontend/design-system.md](../frontend/design-system.md#tables-and-sorting)).
- The receipt's platform line (WAS-327, owner decisions of 2026-12-21 and 2026-12-24) is the platform's name alone, centred on its own line, without a label, in every receipt language: "Trendyol Go by Uber Eats" in full, "Yemeksepeti". The template's `ShowPlatformName` still hides it. The name comes from the payload's `platformDisplayName`, which the server writes from `ReceiptPlatformNames` (`Wasla.Application.Printing`). The payload's `platform` stays the enum name: the job history looks its text up by it (`Platform.TrendyolYemek`, the same name in every language), and a Print Bridge before WAS-327, which skips the unknown property, keeps printing `Platform: TrendyolYemek` until it is updated. A payload from a server before WAS-327 has no name; the receipt then prints the name `ReceiptPlatformNames` gives its enum name. Reprints build a new payload from the order, so they print the name too. The receipt settings' preview in Web shows the same line. Tests: `ReceiptPlatformNameTests` and `ShellHistoryTests` in Print Bridge, `ReceiptPayloadPlatformNameTests`, `TrendyolPlatformNameTests` and the preview check of `OrderSettingsBrowserTests` (real browser, tr-TR and ar-SA) in Web, and `receipt-printer-settings-preview.test.js`.
- Light or dark follows the Windows app theme: the page uses `prefers-color-scheme`, and the host updates the window background and title bar when the Windows setting changes. Native dialogs pick the same palette when they open.
- The title bar and the app's top band (the Wasla logo, connection status, language and tabs) share one surface (WAS-174). On Windows 11 the host sets the title bar's caption, text and border colours through DWM (`ShellWindowTheme.TryApplyTitleBar`), which also replaces the accent colour Windows paints when "Show accent colour on title bars and window borders" is on; the text dims while the window is inactive. Windows 10 gets only the dark title bar and keeps the accent colour if that setting is on. Under high contrast Windows' own colours are kept. The window keeps the standard Windows frame, so dragging, snapping, resizing and the caption buttons are Windows' own. Its icon is the wordmark's first letter, rendered from the canonical logo (`WaslaAppIcon`).
- Tabs follow the ARIA tab pattern: one tab stop, arrow keys that follow the reading direction, Home and End. Unavailable actions use `aria-disabled` so focus is not lost; busy buttons are described as working. The reprint confirmation takes focus and returns it. Results are announced through polite (`status`) and assertive (`alert`) live regions. Invalid poll intervals are marked with `aria-invalid` and described by the error text only while it applies; test mode is a labelled switch. Styles use logical directions for right-to-left, honor reduced motion and forced colors, and every coloured state also has a text label. The layout needs no horizontal scrolling at the 420 × 420 minimum window, at 200 % zoom or at 320 CSS pixels, in every language and both reading directions. When the connection status and the language list do not fit beside the logo (a long status label in a narrow window), they move to a second row of the top band; the online status stays on one row at 320 CSS pixels in every language.

### Related work

- Controlled updates and rollback are WAS-63: the design and the service's part are in [print-bridge-updates.md](print-bridge-updates.md), the app's part in [Updates](#updates-was-63). The installer, WebView2 Runtime delivery and the app's start at sign-in are WAS-62 ([print-bridge-installer.md](print-bridge-installer.md)); the Windows Service is WAS-61 ([print-bridge-service.md](print-bridge-service.md)).

## CLI helpers

See [../operations/cli.md](../operations/cli.md):

- `generate-print-bridge-token`
- `seed-print-job`
- `list-print-jobs`

## Known gaps / debt

- The WebView2 app has not yet been verified with a physical receipt printer, and the runtime notice not on a physical installation without the WebView2 Runtime; WAS-54, WAS-57 and WAS-65 verification used test mode, a fake API, a simulated missing runtime and a recording or missing printer.
- Without the WebView2 Runtime a device can be connected only through a setup link; manual setup needs the app window.
- Engine and client log lines include the server URL, the Windows machine name and printer names (for example the startup "Effective config" line and request warnings). Tokens are never logged.
- WAS-92 isolation between Windows accounts is tested only on CI runners, with a temporary local account whose network-logon token the test thread impersonates (`SetupInstanceCrossAccountTests`), not with a second interactive session or fast user switching. A setup link opened in the first seconds after Print Bridge starts may find no listener yet (the pipe opens after the app is built); after 3 seconds that launch shows "already running" and the link has to be opened again.
- A setup link opened while a print job is being completed is refused, not queued (WAS-58, see Job flow). The user has to open it again after printing has finished. Hand edits to `appsettings.json` while Print Bridge runs are not guarded.
- WAS-91 moves were verified against the real setup and device services in-process and on LocalDB with fake data, not against a deployed server or a physical installation. The confirmation was checked on one machine at 96 DPI.
- WAS-191 (device requests never follow a redirect) was verified with the production client over loopback HTTP against fake servers, not against a deployed HTTPS server or a physical installation. A device whose saved `ServerUrl` only worked through a redirect stops connecting and shows "Connection.RedirectNotFollowed" until it is reconnected with the address the Web panel shows.
- A link from another Wasla deployment (for example staging while connected to production) is answered "invalid or expired" by the current server; there is no federation between deployments. Reset the connection first.
- A receipt left in Printing for this computer at the old restaurant (see the claim lease below) refuses the move until it is resolved.
- Fail closed by design: while the old restaurant's device is turned off, or that restaurant is deactivated, its token proves nothing, so neither a move nor a new device elsewhere is possible until that restaurant (or a Central Admin) turns the device on again or removes it.
- Connecting by hand with another restaurant's manually created token is an explicit choice in the connection dialog and not a setup link: the server binds the installation to that device at its first request and the old restaurant's device stays registered until it is removed there. Unchanged by WAS-91.
- The CLI's `generate-print-bridge-token` adds an active device without the tenant's setup lock; it is an operator tool, unchanged by WAS-190.
- After WAS-205, reads of `PrintBridgeDevices` that look up rows through a secondary index remain only where no reproduced deadlock was found: device details and the token regeneration and removal reads by id and tenant (a key seek), the Central Admin overview (a scan), and the CLI. The Print Bridge device tables were measured up to 20,000 restaurants and 39,000 devices on LocalDB only, not on the production server. A device row whose restaurant is deleted at the same moment as it is authenticated is a theoretical cycle on `Tenants` (cascade delete) that was not exercised.
- Limits of the WAS-216 evidence. Unplugging a USB printer makes Windows set "use printer offline", which Print Bridge sees; a network printer that is off is seen only once the port monitor reports it. The POS-58's generic driver in WAS-28 did not report an open cover or a paper jam, so a receipt sent to a printer in that state is "sent", not "needs checking". A job removed from the Windows queue between two looks, without a sign of deletion and after it was waiting normally, is indistinguishable from one that was sent. Printer status comes only from the queue's PRINTER_INFO_2 status and attributes; bidirectional device status (ESC/POS real-time status, SNMP) is not used. These rules were verified against a scripted queue and, on GitHub-hosted runners, against the real spooler with a disposable "Generic / Text Only" printer on a loopback TCP/IP port; physical printers are certified in WAS-28.
- The server has no claim lease. Since WAS-61 the print journal repeats a `mark-printed` that every retry, a service stop or a crash left unconfirmed, and reports `mark-failed` for a claimed job that was never sent to the printer. Since WAS-342 a claim whose answer was lost ends printed once, failed, or cancelled when its order was cancelled (see [Job flow](#job-flow)), when both Print Bridge and the server have WAS-342; a Print Bridge without it leaves such a job in Printing, as before, and so does a server without it (Print Bridge then drops the lost claim after the server's 404, and polling goes on). A job left in Printing remains for a crash while the receipt was being sent to the spooler, and a connection that was replaced before its job was reported (a lost claim of a replaced connection is dropped, never reported with the new token). The spooler case is never printed again: the app counts it on Overview and shows it in History as "Needs checking" until the user says whether it printed, which is then reported (see [print-bridge-service.md](print-bridge-service.md#print-journal-and-crash-recovery)). It blocks a manual print of that order until it is resolved. Since WAS-340 the Live Screen shows a job left in Printing as a stuck receipt after three minutes, so the restaurant sees it; nothing in Wasla resolves the spooler and replaced-connection cases yet, and a lost claim shows there only until Print Bridge reports it. A `mark-printed` answered `not_found` still marks the local record failed, as before WAS-56.
- WAS-342 was verified with the real engine against a fake server that processes a claim and then loses its answer, loses a claim before the server, refuses it, holds it for another installation, refuses its repeat and cancels the job because its order was cancelled meanwhile, or lacks the new report and the repeated claim (`PrintBridgeLostClaimTests`), and with `PrintBridgeJobService` and the Web device endpoints on SQLite (`PrintJobLostClaimTests`, including the repeated claims of a cancelled order's receipt under WAS-341). Not against a deployed server, a real network failure, a physical printer or SQL Server locking. A journal with a `Claiming` entry cannot be read by a Print Bridge without WAS-342 (an update rolled back): it sets the journal aside, so its other entries are lost and their jobs stay as the server has them; nothing is printed because of it.
- WAS-61 was verified with a fake API: in this process over a real pipe, with the built service as a separate process, and as a real Windows Service on GitHub-hosted runners, which also prints through the Windows spooler to a disposable machine printer on a loopback TCP/IP port. Not yet: a physical receipt printer under the service account, a real printer connection in one user's profile (the service does not see it; it needs a second computer), Windows shutdown with a job in progress and a domain-joined machine (WAS-28). The installer's verification and its limits are in [print-bridge-installer.md](print-bridge-installer.md#verification).
- A WebView2 host that is not elevated honors the `WEBVIEW2_*` environment variables, such as `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS` (for example a remote-debugging port) and `WEBVIEW2_BROWSER_EXECUTABLE_FOLDER`. The app runs unelevated (sign-in, Start menu, the setup's Launch), so this applies to it. This is platform behavior the shell does not override; anyone who can set the user's environment can already inspect the process. An elevated host ignores those variables and per-user (HKCU) overrides and honors only machine (HKLM) WebView2 policy and values set in code ([Develop secure WebView2 apps](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/security#for-an-elevated-host-app-use-appropriate-override-flags)).
- The device details page still formats times on the server with `ToLocalTime()` (the server's zone, not `Europe/Istanbul`) and does not refresh itself. The token regeneration response still returns device times without a UTC marker.
- Each job creation and each accepted `mark-printing`, `mark-printed` and `mark-failed` is announced to the tenant's open order detail pages after it is recorded ([../architecture/realtime.md](../architecture/realtime.md)), and so is a waiting receipt that a claim cancelled because its order was cancelled (WAS-341). A report sent to Wasla.Api is announced only when Api has `Realtime:Internal` configured. The Bridge's own polling, claiming and retries are unchanged, and a skipped report that changed nothing announces nothing. The historical planning note `docs/orders-printjob-status-signalr.md` is superseded.

## Related docs

- [../orders/synchronization.md](../orders/synchronization.md) (orders → receipts pipeline entry)
- [../operations/local-development.md](../operations/local-development.md)
- [../operations/deployment.md](../operations/deployment.md)
