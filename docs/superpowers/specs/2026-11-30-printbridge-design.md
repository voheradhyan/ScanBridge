# PrintBridge — design

Date: 30 Nov 2026
Status: draft, awaiting approval (owner's answers on printers and RDP clients folded in)

## 1. Intent

PrintBridge is ScanBridge in the other direction. An application running inside a Remote
Desktop session on a Windows Server prints, and the pages come out of a printer attached to
the user's own PC.

**Why:** to stop paying for a commercial print-redirection product the owner currently uses. Some of the servers
involved (physical servers) have no such product today. Success means users can drop it and lose nothing they used.

The owner chose that product's core mode only: **print to the PC's printer, no dialog on the server.**
On top of that the PC gets a client app, like ScanBridge's, where the user chooses which local
printer receives the jobs and edits that printer's settings.

## 2. Goals

1. On the server, each user sees a single printer named **PrintBridge**. Every app can print to it.
2. A job printed there arrives on the printer the user chose on their PC, formatted correctly
   and with the settings they chose.
3. The PC client (tray app) lists the local printers, lets the user pick the target, and lets
   them edit that target's settings: copies, duplex, colour/mono, paper size, paper tray
   (input bin), and orientation override (default: as the document says). It also offers
   "Print test page" and shows the last jobs and whether each succeeded.
4. It works through the existing RDP connection (a dynamic virtual channel), with no extra
   ports, exactly like ScanBridge.
5. It ships the way ScanBridge does: two self-contained executables,
   `PrintBridge-Server.exe` (admin, installs the printer and service) and
   `PrintBridge-Client.exe` (never elevated). Each has a setup window plus `--install` /
   `--uninstall` / `--help`.
6. Several users on one server are isolated from each other. A job can never reach another
   user's PC.

## 3. Non-goals (for this version)

- No printer-picker dialog on the PC per job (the commercial product's "Printer" mode).
- No "open as PDF on the PC" (the commercial product's "PDF" mode). The design should not block adding it later.
- No mirroring of every local printer onto the server by name.
- No per-job settings chosen from inside the server application beyond what the XPS driver
  carries (see §6.4). The PC-side settings are the source of truth.
- No print preview window.
- No Mac/Linux clients **in v1**. A later build must reach all OSs, so v1 must not close that
  door (see §6.9).
- No raw pass-through (apps sending ZPL/ESC-POS bytes straight to a label or receipt printer).
  The owner confirmed that switching the target printer in the PC client covers mixed laser and
  label printing. Label printers with a normal Windows driver work through the XPS path.
- Users connect with mstsc only (confirmed), so the DVC transport is enough for v1.

## 4. Anti-goals: failing even if it technically works

- It breaks ScanBridge, or ScanBridge breaks it. The two must install, run, upgrade and
  uninstall independently on the same machines.
- One user's job prints on someone else's printer.
- A job is silently lost. If it cannot be delivered, the user and the server's event log
  must say so.
- A large job (100+ pages) freezes the RDP session's mouse and keyboard. That was the same
  concern behind ScanBridge's credit-based flow control.
- Printing needs a printer driver installed on the server for each client printer model.
  Avoiding that is the whole point.

## 5. Approaches considered

### 5.1 How the server captures the job

| | Approach | Trade-off |
|---|---|---|
| **A1 (chosen)** | Windows' in-box **Microsoft XPS Document Writer** driver plus our own port. The port hands each finished job (an XPS file) to that user's session agent. The PC prints the XPS natively through WPF's XPS print path. | Vector output, true fidelity, no driver of ours. Easy Print uses the same idea. Server 2022/2025 may need the XPS Services feature turned on, which the installer does. |
| A2 | Microsoft Print to PDF plus our own port. | Makes a later "open as PDF" free, but Windows cannot print a PDF natively. The PC would rasterize each page, so jobs are larger and slower and text is softer. |
| A3 | Write our own printer driver. | Weeks of fragile kernel/driver-adjacent work for nothing A1 lacks. Rejected. |

The owner picked **A1**.

### 5.2 How it ships

| | Approach | Trade-off |
|---|---|---|
| **B1 (chosen)** | A separate PrintBridge product in this repo, with its own exes, service, DVC channel and pipes, reusing ScanBridge's shared libraries. | Independent install and failure. Shared code is fixed once. |
| B2 | Fold printing into the ScanBridge exes. | One install and one tray icon, but the two products ship and break together. |
| B3 | A new repo copied from ScanBridge. | Clean split, but every fix has to be made twice. |

The owner picked **B1**.

## 6. Design

### 6.1 Data path

```
╔══ SERVER ═══════════════════════════════════════════════════════════════╗
║ App (Word, ERP, …) ── prints to "PrintBridge"                           ║
║        │  Microsoft XPS Document Writer driver (in-box)                 ║
║        ▼                                                                ║
║ spoolsv.exe ── port "PrintBridge:" (our port, §6.2)                     ║
║        │  job bytes (XPS) + job id + owner SID + session id             ║
║        ▼                                                                ║
║ PrintBridge-Server.exe (service, LocalSystem)                           ║
║        │  routes the job to the owner's session agent                   ║
║        ▼  named pipe, ACL = that user's SID                             ║
║ PrintBridge-Server.exe --session-agent  (per session, as the user)      ║
║        │  DVC "PrintBridge", framed + credit-controlled                 ║
╚════════╪════════════════════════════════════════════════════════════════╝
         ▼
╔══ PC ═══════════════════════════════════════════════════════════════════╗
║ mstsc.exe ── PrintBridge.DvcPlugin.dll (byte pump, as ScanBridge's)     ║
║        ▼  named pipe                                                    ║
║ PrintBridge-Client.exe (tray, WPF)                                      ║
║        │  apply the user's settings (PrintTicket) → XpsDocumentWriter   ║
║        ▼                                                                ║
║ The chosen local printer                                                ║
╚═════════════════════════════════════════════════════════════════════════╝
```

Control flows left to right this time. The server pushes jobs and the PC answers with a
result. The direction is the reverse of scanning, but it uses the same machinery.

### 6.2 Capturing the job on the server

- The server installer creates one printer, **PrintBridge** (not shared: RDS sessions see local printers without sharing, and a share opens a network path; ruling R15), on the in-box XPS driver.
  The installer enables the XPS Services Windows feature if it is missing, and fails with a
  clear message if it cannot.
- The printer's port belongs to PrintBridge. There are two ways to implement it, and the
  builder should **spike the first before building the second**:
  1. **No native code:** a standard *Local Port* whose name is a named pipe served by the
     PrintBridge service (`\\.\pipe\PrintBridge.Spool`). The spooler writes the job bytes into
     the pipe. For each connection, the service identifies the job by querying the spooler
     (`EnumJobs` / `GetJob` on that printer for the job in `JOB_STATUS_PRINTING`) and takes
     the owner from `JOB_INFO_2`. The spike has to prove this is unambiguous when two users
     print at the same moment.
  2. **A small C++ port monitor** (`PrintBridge.PortMon.dll`, x64, loaded by `spoolsv.exe`,
     built and warnings-as-errors like the other native code). `StartDocPort` gets the job
     id directly, `WritePort` streams the bytes to the service pipe, and `EndDocPort`
     finishes the job. This is the textbook route. Use it if spike 1 shows any ambiguity.
- **Routing a job to a session:** the job's owner SID comes from the spooler, and the session
  comes from the job's session id where the spooler exposes it. If the user has several
  sessions and the session cannot be determined, the job goes to the **most recently active
  connected session** of that user. *(Builder's call; logged when it happens.)*
- **One user must never hold up another.** The spooler feeds a port one job at a time, so the
  service takes each job off the port as fast as the spooler gives it. It writes the job to a
  temp file in a SYSTEM-only ACL'd directory (`SecureDirectory`), which releases the port at
  once. It then delivers each user's jobs on that user's own queue, in parallel with other
  users. The file is deleted once the PC acknowledges `PRINT_JOB_END`, or when the job fails,
  and is swept at service start. A server job counts as done once the PC has **received** it.
  Whether it then printed is reported in the PC tray and the server event log, not held in the
  server queue. *(My call. It reverses ScanBridge's "nothing at rest" rule for print jobs. The
  Windows spooler already keeps its own `.SPL` for every printer anyway. This goes in the
  security doc.)*
- **Default printer:** the session agent sets PrintBridge as the user's default printer at
  logon, as the existing product does. A per-server setting turns this off. *(My call.)* Its printer name and
  port do not clash with the existing product's, so both can be installed side by side during the switch-over.

### 6.3 Server service and session agent

These mirror `ScanBridge.Server` / `ScanBridge.SessionAgent` (WTS notifications, one agent
per session spawned as the user, pipe ACL limited to that user's SID, `PIPE_REJECT_REMOTE_CLIENTS`).

- The service also owns the spool-side endpoint from §6.2. It forwards a job only to the
  pipe of the session agent whose SID matches the job owner. A mismatch is refused and logged.
- **The PC is not connected** (no agent for that user, or the channel is down): the service
  waits up to 60 s for the channel to come up, for example because the user is reconnecting.
  It then fails the job: it sets the job status to error with the text
  "PrintBridge: your PC is not connected", writes an event log entry, and deletes the job.
  *(Builder's call on the 60 s figure.)*
- **The PC's printer fails** (offline, out of paper, driver error): the PC reports `PRINT_ERROR`
  with the reason. The server logs it and fails the job the same way. The tray app on the PC
  shows a notification.

### 6.4 Settings: who wins

- The PC-side settings (§2.3) are applied to every job. This matches the existing product's default mode.
- The document's own page size and orientation are kept unless the user set an override on
  the PC. The XPS file carries per-page size, so mixed-size documents stay correct.
- Per-page tray or duplex choices made inside the server app are **not** carried over. The PC
  settings win, the same as the existing product's default mode. *(My call. Merging app-side PrintTickets
  with a different printer's capabilities is unreliable, and can be added later if missed.)*
- "Copies" on the PC multiplies whatever the app asked for. *(Builder's call: if the XPS job
  already carries a copy count, honour it and multiply.)*
- If no target printer has been chosen, the PC's **Windows default printer** is used, with
  that printer's own defaults.

### 6.5 Client app (PC)

This is a WPF tray app in the style of `ScanBridge.Client`:

- Main window: **Printer** dropdown (local printers, Windows default marked), then the settings
  for the selected printer. Only options the printer reports in its `PrintCapabilities` are
  shown. For example, there is no duplex toggle on a printer without a duplexer, and the
  tray list comes from the printer's input bins.
- Settings are stored per printer, so switching printers and back keeps each printer's settings.
  They live in `%LOCALAPPDATA%\PrintBridge\config.json`.
- A **Print test page** button prints a generated one-page XPS through the exact same code path
  a real job takes. The point is that "test page works" really means "jobs will work".
- **Recent jobs:** the last 20, each with time, page count, printer and result. This list is
  kept in memory and lost when the app closes.
- Tray icon states: connected to a session / not connected / printing / last job failed.
- It is never elevated and registers the DVC add-in under HKCU, exactly as ScanBridge does.
- Printing runs on a worker thread with its own STA, so a stuck printer driver cannot freeze
  the UI. *(Builder's call: if a driver proves able to crash the process, move printing into
  a `--print-host` child the way ScanBridge isolates scanner drivers. This isn't needed upfront.)*

### 6.6 Protocol

The protocol reuses ScanBridge's frame format, handshake, HMAC authentication, credit
flow-control, heartbeat and `FrameChannel`. Message types are added in a new range:

| Type | Dir | Payload |
|---|---|---|
| `PRINT_JOB_BEGIN` (0x50) | server→PC | job id, document name, **document format** (v1: `Xps`; reserved: `Pdf`), total bytes if known, server-side copy count |
| `PRINT_JOB_DATA` (0x51) | server→PC | job id, offset, bytes (≤ 32 KiB frame) |
| `PRINT_JOB_END` (0x52) | server→PC | job id, crc32 |
| `PRINT_JOB_CANCEL` (0x53) | server→PC | job id (the user cancelled it in the server's print queue) |
| `PRINT_RESULT` (0x54) | PC→server | job id, status, pages printed, utf8 message |
| `PRINT_TARGET_INFO` (0x55) | PC→server | chosen printer's display name, online state. Used for logging and so the server can fail fast when the PC has no usable printer. |

`FLOW_CREDIT` now flows PC→server. The PC grants credit as it consumes data, so a 200-page job
does not flood the RDP send queue.

The PC assembles the job in memory up to a limit (proposal: 256 MiB). Beyond that it uses a
temp file in a user-only ACL'd directory (`SecureDirectory`), which is deleted after printing
and swept at startup. *(Builder's call on the limit.)* XPS is a ZIP package and has to be
complete before it can be opened, so it cannot be printed as a pure stream.

### 6.7 Sharing code with ScanBridge without collision

Today the shared libraries hard-code the product name. Examples are `Wire.DvcChannelName`,
`Wire.AgentPipeName`, `PluginRegistration.AddInName`, `AppPaths` folders, the
`Log.EventLogSource`, `EmbeddedPayload.Prefix`, DPAPI description, `ChannelAuth`/`SecureLink`
labels, and `Directory.Build.props` `<Product>`.

- These become a per-product identity, a small `ProductIdentity` record (name, DVC channel,
  pipe names, add-in key, folders, event source, auth labels). Each executable sets it once
  at startup. ScanBridge's values stay **byte-for-byte identical**, so existing installs,
  pairings and registry keys keep working. This is checked by a unit test that pins
  ScanBridge's current strings.
- `Directory.Build.props` lets each product set its own `<Product>` / file description.
- New projects: `src/PrintBridge.Client`, `src/PrintBridge.Server`,
  `src/PrintBridge.SessionAgent`, `src/PrintBridge.Printing` (PC-side XPS + PrintTicket code),
  `native/PrintBridge.DvcPlugin` (a copy-parameterized build of the ScanBridge plugin with
  channel name "PrintBridge"), and `native/PrintBridge.PortMon` only if §6.2 route 2 is needed.
- `installer/Build-All.ps1` builds both products, and `build\dist\` gets four executables.
- Unit tests go in `tests/Unit` (protocol round-trips for the new messages, settings → PrintTicket
  mapping, routing refusal on SID mismatch, ScanBridge identity pinned).

### 6.8 Pairing, LAN fallback

PrintBridge uses the same pairing model as ScanBridge, with its **own** PSK and pairing code,
so pairing one product never pairs the other. ScanBridge's LAN fallback (`LanLink` /
`LanListener`) is not part of v1. The DVC is the transport. *(Builder's call: add it later
only if a real deployment shows the channel failing.)*

### 6.9 Room for other OSs later

The owner wants a later build to work on all OSs. v1 does not build that, but it keeps the doors open:

- **Format negotiation.** `HELLO_ACK`'s capability bitmask gains "accepts XPS" / "accepts PDF".
  A Windows client advertises XPS. A future macOS/Linux client would advertise PDF only, and the
  server would then convert XPS→PDF before sending (that conversion lives on the server so every
  client stays simple). v1 only implements XPS, but `PRINT_JOB_BEGIN` already carries the format.
- **Keep the PC side split.** The protocol/session code (`PrintBridge.Client` core) must not
  reference WPF or `System.Printing`. Everything Windows-specific sits in `PrintBridge.Printing`
  and the WPF UI, so a later macOS/Linux client (printing PDF through CUPS) reuses the protocol code.
- **Transport.** Non-Windows RDP clients do not load mstsc add-ins. The later build would need
  either a FreeRDP channel plugin (Linux, and Mac via FreeRDP-based clients) or ScanBridge's LAN
  fallback. v1 keeps the transport behind the same `Stream` abstraction ScanBridge's relay uses,
  so either can be added without touching job handling.

### 6.10 Docs and support scripts

Following ScanBridge's style: a PrintBridge section in the README, a setup guide, a
troubleshooting page (XPS feature missing, spooler service, add-in not loaded, job stuck in
queue), `CHECK-SERVER`-style and `COLLECT-LOGS`-style scripts for PrintBridge, and a
`SELF-TEST` that prints a test page through the local client without RDP.

## 7. Constraints

- Server: Windows Server 2019 / 2022 / 2025, RDS. PC: Windows 10/11. Same as ScanBridge.
- .NET 8 (`net8.0-windows`), WPF, self-contained single-file exes, unsigned, `TreatWarningsAsErrors`.
  Native code is C++ at `/W4`.
- The server installer runs as admin. The client never elevates.
- Verification needs real Windows machines and an RDP session. This container can build and
  unit-test the managed code, but end-to-end checks are done by the owner, as with ScanBridge
  (the "verified" rows in the README status table).

## 8. Left to the builder

The items marked *(Builder's call)* above, plus: exact class layout, the PrintTicket mapping
for input bins (printer-specific namespaces), logging detail, icons, and the order of
milestones. Suggested milestone order: identity refactor → spool capture spike → PC printing
of a local XPS file with settings → protocol + channel → installers → docs.

## 9. Revision, 30 Nov 2026: RemoteBridge Suite

The owner revised the packaging (this replaces B1 in §5.2 and the "two executables" in §2.5)
and added branding work. These decisions are the owner's:

- **One suite, two engines.** The product family is **RemoteBridge Suite**. Its two parts keep
  the names **ScanBridge** and **PrintBridge**. Underneath they stay separate: own service,
  own DVC channel, own pipes, registry keys and folders. Every ScanBridge internal name stays
  unchanged, so existing installs keep working.
- **Server: one installer.** `RemoteBridge-Server.exe` is a setup window with two checkboxes
  (Scanning, Printing; both on by default). It embeds `ScanBridge-Server.exe` and
  `PrintBridge-Server.exe`, lays them down and runs their own `--install`/`--uninstall`. The
  engines stay separate processes and services. `--install [--scan] [--print]` and
  `--uninstall` remain for unattended use.
- **PC: one tray app.** `RemoteBridge-Client.exe` is the evolved ScanBridge client. It has one
  tray icon and one window with **Scan** and **Print** tabs. It hosts the ScanBridge agent and
  the PrintBridge PC session in one process, each on its own pipe and channel. Scanner drivers
  stay isolated in ScanHost as today. Its installer registers both RDP add-ins and migrates an
  existing `ScanBridge-Client` install (removing the old Run key and shortcut, and keeping
  settings and secrets, which live under unchanged ScanBridge paths).
  - *My call, consequence:* because one PC process hosts both products, `ProductIdentity` is
    passed explicitly to PrintBridge code rather than set process-wide. Static helpers keep
    defaulting to ScanBridge.
- **No third-party product or company names anywhere in the repo.** Competitor names,
  comparison lines and vendor-lineage notes are removed. Microsoft/Windows technology names
  (RDP, TWAIN, WIA, XPS, mstsc) and the host applications used in testing (NAPS2, Acrobat)
  stay, since they describe compatibility, not origin.
- **Professional look.** The tray app and both setup windows are redesigned (via the
  frontend-design skill), with no emoji. Icons come from Windows' built-in Fluent icon font
  (`Segoe Fluent Icons`, falling back to `Segoe MDL2 Assets` on Windows 10). A RemoteBridge
  Suite logo SVG/ICO set is added. The README becomes a product-style page.
- **Repository** renamed on GitHub to `RemoteBridge-Suite` at the end. The solution file becomes
  `RemoteBridge.sln`.
