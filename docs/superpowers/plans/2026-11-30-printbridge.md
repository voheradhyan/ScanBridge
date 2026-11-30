# PrintBridge Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A user prints to a "PrintBridge" printer inside an RDP session on a Windows Server, and the job comes out of the printer they chose in a tray app on their own PC.

**Architecture:** The in-box Microsoft XPS Document Writer driver renders the job on the server. A port owned by the PrintBridge service captures it into a SYSTEM-only buffer file, and a per-user queue hands it to that user's session agent. The agent streams it over a new DVC, "PrintBridge", using ScanBridge's frame/handshake/credit machinery. The PC tray app reassembles the XPS and prints it with WPF's `XpsDocumentWriter` and a `PrintTicket` built from the user's saved per-printer settings. Shared ScanBridge libraries are parameterised by a `ProductIdentity` so the two products never collide.

**Tech Stack:** .NET 8 (`net8.0-windows`), WPF, `System.Printing` / `ReachFramework`, xUnit 2.9, C++ (`/W4`) for the DVC plugin (and the port monitor only if the Task 7 spike says so), PowerShell build script, GitHub Actions on `windows-latest`.

**Spec:** `docs/superpowers/specs/2026-11-30-printbridge-design.md`

## Global Constraints

- Server OS: Windows Server 2019 / 2022 / 2025 (RDS). PC OS: Windows 10/11. Users connect with mstsc only.
- `net8.0-windows`, `Nullable` enabled, `TreatWarningsAsErrors`. Native C++ at `/W4`, warnings as errors.
- Ships as two self-contained single-file executables: `PrintBridge-Server.exe` (admin) and `PrintBridge-Client.exe` (never elevated). Each has `--install`, `--uninstall`, `--help` and a setup window.
- The DVC channel name is `PrintBridge`, the server printer is `PrintBridge`, and the user settings file is `%LOCALAPPDATA%\PrintBridge\config.json`.
- Every ScanBridge string (channel, pipes, registry keys, folders, event source, auth labels, DPAPI description, payload prefix) stays **byte-for-byte unchanged**.
- New message types are in the range `0x50–0x55` exactly as in spec §6.6. `PRINT_JOB_BEGIN` carries a `DocumentFormat` (v1 `Xps`, reserved `Pdf`).
- Frames are ≤ 32 KiB (`Wire.MaxPayload`). `FLOW_CREDIT` flows PC→server.
- Server job buffer: a SYSTEM-only ACL'd directory, file deleted when the PC acknowledges `PRINT_JOB_END` or the job fails, swept at service start.
- PC job assembly: memory up to **256 MiB**, then a temp file in a user-only directory, deleted after printing and swept at startup.
- If the PC is not connected: wait **60 s**, then fail the job with the status text `PrintBridge: your PC is not connected`, write an event-log entry, and delete the job.
- No target printer chosen → the PC's Windows default printer, with that printer's defaults.
- PC settings win over app-side PrintTickets. Copies multiply the server-side copy count.
- Recent jobs: the last **20**, kept in memory only.
- Protocol/session code on the PC (`PrintBridge.Core`) must not reference WPF or `System.Printing`.
- No document content is ever logged. Sizes, page counts and job ids are logged.
- Unit tests run in CI on Windows: `dotnet test tests\Unit\ScanBridge.Tests.Unit.csproj -c Release`. This container has no .NET SDK. Run tests on Windows/CI.

## Review Focus

1. **Two users print at the same moment.** Each job must reach only its owner's PC. A slow PC must not delay the other user's job. → tests in Task 8.
2. **The PC disconnects mid-job** (RDP drops after half the bytes). The server fails the job with the not-connected text after 60 s and deletes the buffer. The PC discards the partial assembly. → tests in Tasks 6 and 9.
3. **The chosen printer no longer exists on the PC**, for example removed or renamed. The job must not vanish: fall back to the Windows default, log it, and report it in the recent-jobs list. → test in Task 4.
4. **ScanBridge keeps working after the identity refactor.** Every ScanBridge string is unchanged. → pinning test in Task 1.
5. **A job is cancelled in the server queue while it is streaming.** `PRINT_JOB_CANCEL` reaches the PC, nothing prints, and the temp files on both ends are deleted. → tests in Tasks 6 and 9.

---

## File Structure

```
src/ScanBridge.Common/ProductIdentity.cs        NEW  per-product names; ScanBridge + PrintBridge instances
src/ScanBridge.Common/{AppPaths,Log,PluginRegistration,EmbeddedPayload,SecretStore}.cs   MODIFY read ProductIdentity.Current
src/ScanBridge.Protocol/Wire.cs, ChannelAuth.cs, SecureLink.cs                           MODIFY names via ProtocolNames
src/ScanBridge.Protocol/ProtocolNames.cs        NEW  protocol-level names (channel, pipes, auth labels)
src/ScanBridge.Protocol/PrintMessages.cs        NEW  0x50–0x55 messages + DocumentFormat, PrintStatus
native/include/rs_protocol.h                    MODIFY channel/pipe names from RS_PRODUCT_W/RS_PRODUCT_A
native/ScanBridge.DvcPlugin/plugin.cpp          MODIFY secret key path from RS_PRODUCT_W
native/build.cmd                                MODIFY also build PrintBridge.DvcPlugin.dll with /DRS_PRODUCT=PrintBridge

src/PrintBridge.Core/                           NEW  PC side, no WPF: JobAssembler, PcSession, PrintSettings, SettingsStore, RecentJobs
src/PrintBridge.Printing/                       NEW  PC side, Windows printing: TicketBuilder, XpsJobPrinter, TestPage, LocalPrinters
src/PrintBridge.Client/                         NEW  WPF tray app + ClientInstaller (mirror ScanBridge.Client)
src/PrintBridge.Server/                         NEW  service: SpoolCapture, JobBuffer, JobRouter, SessionQueue, ServerInstaller, SessionLauncher
src/PrintBridge.SessionAgent/                   NEW  per-session agent: JobSender over DVC
native/PrintBridge.PortMon/                     NEW  ONLY if the Task 7 spike chooses route 2

tests/Unit/PrintBridge/*.cs                     NEW  tests, same project (add ProjectReferences)
Directory.Build.props                           MODIFY <Product> overridable per project
installer/Build-All.ps1, .github/workflows/build.yml, ScanBridge.sln   MODIFY build and ship both products
docs/printbridge/*.md, installer/PB-*.bat       NEW  docs + support scripts
```

---

### Task 1: ProductIdentity — parameterise shared code without changing ScanBridge

**Files:**
- Create: `src/ScanBridge.Common/ProductIdentity.cs`, `src/ScanBridge.Protocol/ProtocolNames.cs`
- Modify: `src/ScanBridge.Common/AppPaths.cs`, `Log.cs`, `PluginRegistration.cs`, `EmbeddedPayload.cs`, `SecretStore.cs`; `src/ScanBridge.Protocol/Wire.cs:30-35`, `ChannelAuth.cs:55-56`, `SecureLink.cs:86`; `Directory.Build.props`
- Test: `tests/Unit/ProductIdentityTests.cs`

**Interfaces:**
- Produces:
  - `ScanBridge.Protocol.ProtocolNames` (record): `Product`, `DvcChannelName`, `AgentPipeName`, `string SessionPipeName(string sid, uint sessionId)`, `InitiatorLabel`, `ResponderLabel`, `LanInitiatorLabel`, `LanResponderLabel`. Static instances `ProtocolNames.ScanBridge`, `ProtocolNames.PrintBridge`. A settable `ProtocolNames.Current` defaults to `ScanBridge`.
  - `ScanBridge.Common.ProductIdentity` (record): `ProtocolNames Protocol`, `FolderName`, `RegistryKeyPath` (`Software\<Product>`), `AddInName`, `EventLogSource`, `PayloadPrefix`, `DpapiDescription`. Static `ScanBridge`, `PrintBridge`. `static void Use(ProductIdentity id)` sets `Current` and `ProtocolNames.Current` once. A second call with a different identity throws `InvalidOperationException`.
  - The existing `Wire.DvcChannelName` etc. become `static string` properties that forward to `ProtocolNames.Current`. Call sites do not change.
- PrintBridge values: `Product = "PrintBridge"`; pipes `PrintBridge.Agent` and `PrintBridge.Session.{sid}.{sessionId}`; labels `PrintBridge/v1/initiator`, `PrintBridge/v1/responder`, `PrintBridge/v1/lan/initiator`, `PrintBridge/v1/lan/responder`; folder `PrintBridge`; registry `Software\PrintBridge`; payload prefix `PrintBridge.Payload.`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void ScanBridge_strings_are_unchanged()
{
    var p = ProtocolNames.ScanBridge;
    Assert.Equal("ScanBridge", p.DvcChannelName);
    Assert.Equal("ScanBridge.Agent", p.AgentPipeName);
    Assert.Equal("ScanBridge.Session.S-1-5-21-1.3", p.SessionPipeName("S-1-5-21-1", 3));
    Assert.Equal("ScanBridge/v1/initiator", p.InitiatorLabel);
    Assert.Equal("ScanBridge/v1/responder", p.ResponderLabel);
    Assert.Equal("ScanBridge/v1/lan/initiator", p.LanInitiatorLabel);
    Assert.Equal("ScanBridge/v1/lan/responder", p.LanResponderLabel);
    var id = ProductIdentity.ScanBridge;
    Assert.Equal(@"Software\ScanBridge", id.RegistryKeyPath);
    Assert.Equal("ScanBridge", id.AddInName);
    Assert.Equal("ScanBridge", id.EventLogSource);
    Assert.Equal("ScanBridge.Payload.", id.PayloadPrefix);
    Assert.Equal("ScanBridge", id.DpapiDescription);
}
[Fact] public void Defaults_to_ScanBridge() => Assert.Same(ProtocolNames.ScanBridge, ProtocolNames.Current);
[Fact] public void PrintBridge_shares_no_name_with_ScanBridge()   // every string property pairwise different
[Fact] public void LanKeys_unchanged_for_ScanBridge()             // SecureLink.DeriveKeys with fixed inputs equals the bytes computed before the refactor (capture them in Step 2 from the old code)
```

- [ ] **Step 2: Run them and confirm they fail.** First record the `SecureLink.DeriveKeys` output for fixed inputs (`secret = 32×0x01`, nonces `32×0x02` / `32×0x03`) from the *current* code as a hex constant in the test.
Run: `dotnet test tests\Unit\ScanBridge.Tests.Unit.csproj --filter ProductIdentityTests`. Expected: compile failure (types missing).
- [ ] **Step 3: Implement** `ProtocolNames`, `ProductIdentity` and the forwarding properties. Replace each literal listed in Files with the identity lookup. In `Directory.Build.props`, change `<Product>ScanBridge</Product>` to `<Product Condition="'$(Product)' == ''">ScanBridge</Product>` so PrintBridge projects can set their own.
- [ ] **Step 4: Run the whole unit suite.** Expected: all existing tests plus the new ones PASS.
- [ ] **Step 5: Commit** `git commit -m "Shared code takes its product names from one identity; ScanBridge's are pinned"`

### Task 2: Native plugin builds for either product

**Files:**
- Modify: `native/include/rs_protocol.h:27-29`, `native/ScanBridge.DvcPlugin/plugin.cpp:55,366`, `native/build.cmd`, `native/include/rs_pipe.h:204` (message text)
- Test: CI step in `.github/workflows/build.yml`

**Interfaces:**
- Produces: `build\x64\PrintBridge.DvcPlugin.dll` and `build\x86\PrintBridge.DvcPlugin.dll`, compiled from the same `plugin.cpp` with `/DRS_PRODUCT=PrintBridge`. Without the define, the product is `ScanBridge`.
- `rs_protocol.h` defines `RS_PRODUCT_W` / `RS_PRODUCT_A` (string literals from `RS_PRODUCT`) and derives `kDvcChannelNameW/A`, `kAgentPipeName` (`<Product>.Agent`), and the secret key path `Software\<Product>`.

- [ ] **Step 1:** Add a CI step after the native build: `dumpbin /exports build\x64\PrintBridge.DvcPlugin.dll` must list `VirtualChannelGetInstance`, and `findstr /C:"PrintBridge" build\x64\PrintBridge.DvcPlugin.dll` must find the channel name. It fails now because the file doesn't exist.
- [ ] **Step 2:** Implement the macros and a second compile pass per bitness in `build.cmd`, using the explicit `if errorlevel` style the file already uses.
- [ ] **Step 3:** Run `native\build.cmd both` on Windows. Expected: four plugin DLLs, and `pipetest.exe` still passes for both bitnesses.
- [ ] **Step 4: Commit** `"One DVC plugin source, built once per product"`

### Task 3: Print protocol messages

**Files:**
- Create: `src/ScanBridge.Protocol/PrintMessages.cs`
- Modify: `src/ScanBridge.Protocol/Wire.cs` (enum values, capability bits)
- Test: `tests/Unit/PrintBridge/PrintMessageTests.cs`

**Interfaces:**
- `MessageType`: `PrintJobBegin = 0x50, PrintJobData = 0x51, PrintJobEnd = 0x52, PrintJobCancel = 0x53, PrintResult = 0x54, PrintTargetInfo = 0x55`
- `PeerCapabilities`: `XpsDocuments = 1 << 8, PdfDocuments = 1 << 9`
- `PeerRole`: `PrintClient = 5` (the PC tray app). The session agent and plugin reuse `SessionAgent` / `DvcPlugin`.
- `enum DocumentFormat : byte { Xps = 1, Pdf = 2 }`
- `enum PrintStatus : byte { Printed = 0, Received = 1, PrinterNotFound = 2, PrinterError = 3, InvalidDocument = 4, Cancelled = 5, TooLarge = 6 }`
- Records, each with `Write(PayloadWriter)` / `static Read(ref PayloadReader)` in the `Messages.cs` style:
  - `PrintJobBeginMessage(uint JobId, string DocumentName, DocumentFormat Format, long TotalBytes /* -1 unknown */, int Copies)`
  - `PrintJobDataMessage(uint JobId, long Offset, byte[] Data)`
  - `PrintJobEndMessage(uint JobId, uint Crc32)`
  - `PrintJobCancelMessage(uint JobId)`
  - `PrintResultMessage(uint JobId, PrintStatus Status, int PagesPrinted, string Message)`
  - `PrintTargetInfoMessage(string PrinterName, bool Online)`

- [ ] **Step 1: Write the failing tests:** a round-trip test for each record (all fields equal after Write→Read); `PrintJobData_with_max_payload_fits_one_frame` (data length `Wire.MaxPayload - 16` encodes to ≤ `Wire.MaxFrameSize`); `PrintMessage_type_values_are_pinned` (asserts the six numeric values above).
- [ ] **Step 2:** Run → FAIL (types missing).
- [ ] **Step 3:** Implement. The C++ side needs no mirror, because the plugin only pumps bytes.
- [ ] **Step 4:** Run → PASS.
- [ ] **Step 5: Commit** `"Print messages 0x50-0x55"`

### Task 4: PC settings model and store (`PrintBridge.Core`)

**Files:**
- Create: `src/PrintBridge.Core/PrintBridge.Core.csproj` (references `ScanBridge.Protocol`, `ScanBridge.Common`; **no** WPF or `System.Printing`), `PrintSettings.cs`, `SettingsStore.cs`, `TargetResolver.cs`
- Test: `tests/Unit/PrintBridge/SettingsTests.cs`

**Interfaces:**
- `enum Duplex { PrinterDefault, OneSided, LongEdge, ShortEdge }`, `enum ColorMode { PrinterDefault, Color, Monochrome }`, `enum OrientationOverride { AsDocument, Portrait, Landscape }`
- `sealed record PrintSettings(int Copies = 1, Duplex Duplex = PrinterDefault, ColorMode Color = PrinterDefault, string? PaperSize = null /* PageMediaSizeName as string, null = as document */, string? InputBin = null /* printer's own bin id, null = auto */, OrientationOverride Orientation = AsDocument)`
- `sealed class PrintBridgeConfig { string TargetPrinter = ""; Dictionary<string, PrintSettings> PerPrinter; bool StartWithWindows = true; }`
- `SettingsStore`: `static PrintBridgeConfig Load(string path)`, `static void Save(PrintBridgeConfig c, string path)` (atomic write via `.tmp` + replace, same as `AgentConfig`), `PrintSettings For(string printer)` (returns the default record if the printer has no entry).
- `TargetResolver.Resolve(string configured, IReadOnlyCollection<string> installed, string? windowsDefault) -> (string? Printer, bool FellBack)`

- [ ] **Step 1: Write the failing tests:**
  - `Save_then_Load_roundtrips_per_printer_settings` (two printers, different duplex, both kept)
  - `Missing_file_loads_defaults`
  - `Corrupt_file_loads_defaults_and_does_not_throw`
  - `Resolve_uses_configured_when_installed` → `(configured, false)`
  - `Resolve_falls_back_to_windows_default_when_configured_printer_is_gone` → `(windowsDefault, true)` **(Review Focus 3)**
  - `Resolve_empty_configured_uses_windows_default` → `(windowsDefault, false)`
  - `Resolve_returns_null_when_no_printers_at_all` → `(null, true)`
- [ ] **Step 2:** Run → FAIL. **Step 3:** Implement. **Step 4:** Run → PASS.
- [ ] **Step 5: Commit** `"PrintBridge PC settings, per printer"`

### Task 5: PrintTicket mapping and XPS printing (`PrintBridge.Printing`)

**Files:**
- Create: `src/PrintBridge.Printing/PrintBridge.Printing.csproj` (`UseWPF`, references `PrintBridge.Core`), `TicketBuilder.cs`, `LocalPrinters.cs`, `XpsJobPrinter.cs`, `TestPage.cs`
- Test: `tests/Unit/PrintBridge/TicketBuilderTests.cs`, `TestPageTests.cs`

**Interfaces:**
- `TicketBuilder.Build(PrintSettings s, PrintCapabilities caps, int serverCopies) -> PrintTicket`. Rules:
  - `CopyCount = s.Copies * max(serverCopies, 1)`, clamped to `caps.MaxCopyCount`.
  - Duplex/colour/size are only set when the value is in `caps`, otherwise left unset.
  - `InputBin` is written through the printer's own bin option (a `PrintTicket` XML merge using `PrintQueue.MergeAndValidatePrintTicket`).
  - `OrientationOverride.AsDocument` leaves `PageOrientation` unset.
- `LocalPrinters.List() -> IReadOnlyList<LocalPrinter>`, where `LocalPrinter(string Name, bool IsDefault, bool IsOnline)`. `LocalPrinters.Capabilities(string name) -> PrinterOptions(IReadOnlyList<Duplex> Duplex, bool Color, IReadOnlyList<string> PaperSizes, IReadOnlyList<(string Id, string Display)> InputBins, int MaxCopies)`. This is what the UI uses to show only the options a printer has.
- `XpsJobPrinter.PrintAsync(Stream xps, string printerName, PrintSettings s, int serverCopies, CancellationToken ct) -> Task<(PrintStatus Status, int Pages, string Message)>`. It runs on a dedicated STA thread and opens the package from the stream with `Package.Open` + `XpsDocument`, without touching disk itself. It returns `PrinterNotFound` / `PrinterError` / `InvalidDocument` and never throws for printer faults.
- `TestPage.Build(string printerName, PrintSettings s) -> MemoryStream` builds a one-page XPS (title, printer name, the settings in effect, time). The "Print test page" button sends it through `XpsJobPrinter.PrintAsync`, the same path a real job takes.

- [ ] **Step 1: Write the failing tests.** Construct `PrintCapabilities` from a fixture capabilities XML in `tests/Unit/PrintBridge/Fixtures/caps-duplex-color.xml` and `caps-simplex-mono.xml`.
  - `Copies_multiply_server_copies` (2 × 3 → 6)
  - `Copies_clamped_to_printer_max`
  - `Duplex_not_set_when_printer_cannot` (simplex fixture → `ticket.Duplexing == null`)
  - `Color_set_when_supported`
  - `AsDocument_leaves_orientation_unset`
  - `TestPage_is_one_page_xps` (open the stream as `XpsDocument`, 1 page)
  - `Print_to_missing_printer_returns_PrinterNotFound` (`"PrintBridge-no-such-printer-" + Guid`)
  - `Garbage_bytes_return_InvalidDocument` (needs no real printer: validate the package before resolving the queue)
- [ ] **Step 2:** Run → FAIL. **Step 3:** Implement. **Step 4:** Run → PASS.
- [ ] **Step 5 (manual, on a Windows PC):** print `TestPage` to "Microsoft Print to PDF" and to one real printer with duplex on. Write the result into the commit message.
- [ ] **Step 6: Commit** `"PC prints XPS with the user's settings"`

### Task 6: Job assembly on the PC (`PrintBridge.Core`)

**Files:**
- Create: `src/PrintBridge.Core/JobAssembler.cs`
- Test: `tests/Unit/PrintBridge/JobAssemblerTests.cs`

**Interfaces:**
- `sealed class JobAssembler : IDisposable` with constructor `(PrintJobBeginMessage begin, string spillDirectory, long memoryLimit = 256L * 1024 * 1024)`.
  - `void Append(PrintJobDataMessage d)` throws `ProtocolException` if the offset is not the next expected one.
  - `Stream Complete(PrintJobEndMessage end)` returns a readable stream positioned at 0, or throws `ProtocolException` on a CRC mismatch. It uses the existing `Crc32`.
  - `void Abort()` deletes any spill file.
  - `bool Spilled { get; }`
- `static void SweepSpillDirectory(string dir)` deletes leftovers at startup.

- [ ] **Step 1: Write the failing tests:**
  - `Small_job_stays_in_memory` (`Spilled == false`, bytes identical)
  - `Job_over_limit_spills_to_disk_and_is_identical` (limit = 1 KiB in the test, 10 KiB job)
  - `Out_of_order_offset_throws`
  - `Bad_crc_throws_and_deletes_spill`
  - `Abort_mid_job_deletes_spill` **(Review Focus 2 and 5)**
  - `Dispose_after_complete_deletes_spill`
  - `Sweep_removes_leftovers`
- [ ] **Step 2:** FAIL → **Step 3:** implement → **Step 4:** PASS.
- [ ] **Step 5: Commit** `"PC reassembles print jobs, spilling big ones to a private temp file"`

### Task 7: SPIKE — capturing a job from the spooler (Windows Server, manual)

Throwaway. The deliverable is a decision recorded in the spec, not product code.

**Files:**
- Create: `docs/printbridge/spike-spool-capture.md` (findings), plus scratch code in `spikes/spool-capture/` (deleted when this task ends, not shipped)

- [ ] **Step 1:** On a Server 2019 or 2022 test box: enable XPS Services if needed (`Enable-WindowsOptionalFeature -Online -FeatureName Printing-XPSServices-Features`), add a Local Port named `\\.\pipe\PrintBridge.Spool`, and add a printer "PrintBridge-Spike" on driver "Microsoft XPS Document Writer v4" using that port.
- [ ] **Step 2:** Write a 50-line console app, run as SYSTEM (via `psexec -s`), that serves the pipe. On each connection it calls `EnumJobs` (level 2) on "PrintBridge-Spike" and logs every job with `JOB_STATUS_PRINTING`, its `pUserName`, `JobId` and session id where available, then saves the bytes.
- [ ] **Step 3:** Two different users in two RDP sessions print a 50-page Word document at the same moment, 10 times. Record whether exactly one job is `PRINTING` at each pipe connection every time, and whether the saved bytes open as XPS.
- [ ] **Step 4: Decide.** Use route 1 (Local Port → pipe) if all 10 runs are unambiguous and the bytes are valid XPS. Otherwise use route 2 (C++ port monitor). Record the decision and evidence in `docs/printbridge/spike-spool-capture.md`, update spec §6.2 with one line naming the chosen route, delete `spikes/`, and commit.
- [ ] **Step 5:** If route 2 is chosen, add **Task 7b** before Task 8: `native/PrintBridge.PortMon` (x64, `InitializePrintMonitor2`, `StartDocPort`/`WritePort`/`EndDocPort`) writes to the same service pipe, preceded by a 16-byte header `{u32 jobId, u32 sessionId, u64 reserved}`. Add `build.cmd` and CI steps for it. Either way, Task 8 consumes `ISpoolSource` and does not care which route is used.

### Task 8: Server job pipeline — buffer, route, per-user queues (`PrintBridge.Server`)

**Files:**
- Create: `src/PrintBridge.Server/PrintBridge.Server.csproj`, `CapturedJob.cs`, `ISpoolSource.cs`, `SpoolCapture.cs` (the route chosen in Task 7), `JobBuffer.cs`, `JobRouter.cs`, `SessionQueue.cs`, `ISessionDirectory.cs`
- Test: `tests/Unit/PrintBridge/JobRouterTests.cs`, `JobBufferTests.cs`, `SessionQueueTests.cs`

**Interfaces:**
- `sealed record CapturedJob(uint SpoolerJobId, SecurityIdentifier Owner, uint? SessionId, string DocumentName, int Copies, string BufferPath, long Length)`
- `interface ISpoolSource { IAsyncEnumerable<CapturedJob> JobsAsync(CancellationToken ct); }`. `SpoolCapture` implements it by writing each job into `JobBuffer`.
- `JobBuffer(string directory)`: `Stream CreateFor(uint jobId)` (the directory is created with SYSTEM+Administrators-only ACL via `SecureDirectory.HardenForService`), `void Delete(uint jobId)`, `void Sweep()`.
- `interface ISessionDirectory { IReadOnlyList<(uint SessionId, SecurityIdentifier User, bool Connected, DateTime LastActivityUtc)> Sessions(); }`. The real one is WTS-backed. Tests use a fake.
- `JobRouter.Route(CapturedJob job, ISessionDirectory dir) -> uint?` returns the session id. If `job.SessionId` is set and belongs to `job.Owner`, use it. Otherwise use the owner's connected session with the latest `LastActivityUtc`. If there is none, return null. It never returns a session of another SID.
- `SessionQueue` (one per user SID): `Task EnqueueAsync(CapturedJob job)`. Delivery is sequential within a user and concurrent across users. It calls `IJobDelivery.DeliverAsync(CapturedJob, uint sessionId, CancellationToken) -> Task<PrintResultMessage>`. When no route exists, it re-checks every 2 s for up to `NotConnectedTimeout = TimeSpan.FromSeconds(60)`, then calls `ISpoolerJobControl.Fail(jobId, "PrintBridge: your PC is not connected")`, writes an event-log entry and deletes the buffer.
- `interface ISpoolerJobControl { void Fail(uint jobId, string statusText); void Complete(uint jobId); }`. The real one uses `SetJob` with `JOB_CONTROL_DELETE` after setting the `pStatus` text.

- [ ] **Step 1: Write the failing tests** (fakes for delivery, directory and spooler control; a fake clock where timing matters):
  - `Route_never_returns_another_users_session` **(Review Focus 1)**
  - `Route_prefers_job_session_when_owned`
  - `Route_ignores_job_session_owned_by_someone_else`
  - `Route_picks_most_recently_active_connected_session`
  - `Two_users_deliver_concurrently`: user A's delivery blocks on a never-completing TCS, and user B's job completes anyway **(Review Focus 1)**
  - `Same_user_jobs_deliver_in_order`
  - `No_session_for_60s_fails_job_with_exact_text_and_deletes_buffer` **(Review Focus 2)**
  - `Session_appearing_within_60s_delivers`
  - `Buffer_directory_is_swept_on_start`
- [ ] **Step 2:** FAIL → **Step 3:** implement → **Step 4:** PASS.
- [ ] **Step 5: Commit** `"Server captures, buffers and routes print jobs per user"`

### Task 9: Streaming a job across the channel (session agent ⇄ PC)

**Files:**
- Create: `src/PrintBridge.SessionAgent/PrintBridge.SessionAgent.csproj`, `Program.cs`, `JobSender.cs`, `JobPipeServer.cs`; `src/PrintBridge.Core/PcSession.cs`, `RecentJobs.cs`; `src/PrintBridge.Server/AgentJobDelivery.cs`
- Test: `tests/Unit/PrintBridge/StreamingTests.cs`

**Interfaces:**
- `JobSender(FrameChannel channel, FlowController flow)`: `Task<PrintResultMessage> SendAsync(uint jobId, string name, int copies, Stream data, CancellationToken ct)`. It sends Begin, then Data frames (acquiring one credit per frame), then End, and awaits the `PrintResult` for that job. A cancellation token sends `PrintJobCancel` and returns `Cancelled`. A channel fault returns `PrinterError` with the message `"connection lost"`.
- `PcSession(FrameChannel channel, Func<PrintJobBeginMessage, Stream, CancellationToken, Task<PrintResultMessage>> print, string spillDir)` runs the receive loop with `JobAssembler`. It grants `FlowCredit` every `Wire.CreditRefillThreshold` frames. It answers `Received` immediately after End (the server completes the spooler job on that answer, per spec §6.2), then runs `print` and records the outcome in `RecentJobs`. A Cancel aborts the assembler. A channel close aborts every open assembler.
- `RecentJobs`: `void Add(RecentJob j)`, `IReadOnlyList<RecentJob> Items` (newest first, max 20), `event Action Changed`. `RecentJob(DateTime When, string Document, string Printer, int Pages, PrintStatus Status, string Message)`.
- `JobPipeServer`: the session agent serves `ProtocolNames.Current.SessionPipeName(sid, session)` (ACL from `SecurePipe.BuildSddl`, which already allows SYSTEM). The service connects as the client and pushes `{CapturedJob header, bytes}` frames using the same `PrintJob*` messages. The agent forwards them to `JobSender`.
- `AgentJobDelivery : IJobDelivery` is the service side of that pipe.
- The handshake reuses `ChannelAuth` with `ProtocolNames.PrintBridge`. `HelloAck` from the PC must carry `PeerCapabilities.XpsDocuments | FlowControl | Cancellation`. If XPS is missing, the agent disconnects with `DisconnectReason` "unsupported".

- [ ] **Step 1: Write the failing tests.** Connect `JobSender` and `PcSession` over an in-memory duplex stream (two `System.IO.Pipelines` pipes wrapped as streams). Use a fake `print` delegate.
  - `Ten_megabyte_job_arrives_byte_identical`
  - `Sender_never_exceeds_credit_window`: instrument the duplex stream and assert that unacknowledged frames are ≤ `Wire.DefaultCreditWindow` at all times
  - `Cancel_mid_stream_prints_nothing_and_deletes_spill` **(Review Focus 5)**
  - `Channel_drop_mid_stream_aborts_assembly_and_sender_reports_connection_lost` **(Review Focus 2)**
  - `Print_failure_is_recorded_in_recent_jobs_with_message`
  - `Recent_jobs_keeps_newest_20`
  - `Peer_without_xps_capability_is_refused`
- [ ] **Step 2:** FAIL → **Step 3:** implement → **Step 4:** PASS.
- [ ] **Step 5: Commit** `"Print jobs stream over the channel with credit flow control and cancel"`

### Task 10: PC tray app and client installer (`PrintBridge.Client`)

**Files:**
- Create: `src/PrintBridge.Client/` mirroring `src/ScanBridge.Client` (`App.xaml(.cs)`, `MainWindow.xaml(.cs)`, `ClientInstaller.cs`, `app.manifest` asInvoker), with `<Product>PrintBridge</Product>` and `AssemblyName=PrintBridge-Client`.
- Test: `tests/Unit/PrintBridge/ClientViewModelTests.cs`

**Interfaces:**
- `App` startup calls `ProductIdentity.Use(ProductIdentity.PrintBridge)` first. It serves the local agent pipe (`PrintBridge.Agent`) for the plugin, the same way `ScanBridge.Agent/AgentHost.cs` does, and drives a `PcSession` per connected RDP link. The print delegate is: `TargetResolver` → `XpsJobPrinter.PrintAsync`.
- `MainViewModel` (no WPF types in its public surface, so it can be tested):
  - `IReadOnlyList<LocalPrinter> Printers`, `string SelectedPrinter`, `PrinterOptions Options`, `PrintSettings Settings`
  - `void SelectPrinter(string name)` loads that printer's saved settings and options
  - `void Save()`, `Task PrintTestPageAsync()`
  - `TrayState State` (`NotConnected | Connected | Printing | LastJobFailed`)
  - `RecentJobs Recent`
- `ClientInstaller`: `--install` lays the payload into `%LOCALAPPDATA%\Programs\PrintBridge` (same place ScanBridge's client uses its own folder), registers the add-in under `HKCU\...\AddIns\PrintBridge`, sets the start-with-Windows Run key `PrintBridge`, and creates a Start-menu shortcut. `--uninstall` removes exactly those. The setup window reuses `ScanBridge.Setup`.
- Sends `PrintTargetInfo` on connect and whenever the target changes.

- [ ] **Step 1: Write the failing tests** (a fake printer list and capabilities):
  - `Switching_printers_keeps_each_printers_settings`
  - `Options_hide_duplex_for_simplex_printer`
  - `Unknown_saved_bin_is_dropped_when_printer_lacks_it`
  - `State_is_LastJobFailed_after_a_failed_job_and_Printing_while_one_runs`
- [ ] **Step 2:** FAIL → **Step 3:** implement the view model, the XAML window (printer dropdown with the Windows default marked, settings controls bound to `Options`, Test page button, recent-jobs list), tray icon states and `ClientInstaller`.
- [ ] **Step 4:** PASS. Then, manually on a PC: `PrintBridge-Client.exe --install`, check the add-in key exists, open the window, switch printers, print a test page.
- [ ] **Step 5: Commit** `"PrintBridge tray app: choose a printer and its settings"`

### Task 11: Server executable — service, session launcher, installer

**Files:**
- Create: `src/PrintBridge.Server/Program.cs`, `ServerInstaller.cs`, `SessionLauncher.cs` (mirror `ScanBridge.Server`), `DefaultPrinter.cs`
- Test: `tests/Unit/PrintBridge/ServerInstallerPlanTests.cs`

**Interfaces:**
- `Program`: with no args, run as the Windows service `PrintBridge` (LocalSystem). It wires `ISpoolSource → JobRouter → SessionQueue → AgentJobDelivery`, sweeps `JobBuffer` on start, and spawns or reaps `--session-agent` per WTS session like `ScanBridge.Server/SessionLauncher.cs`. `--session-agent` runs `PrintBridge.SessionAgent`. The flags `--install`, `--uninstall` and `--help` work as in ScanBridge.
- `ServerInstaller.Plan(InstallOptions o) -> IReadOnlyList<InstallStep>` is pure and testable. `Apply(...)` executes the steps. The steps, in order:
  1. Enable XPS Services if missing. This fails with a clear message if the feature can't be enabled.
  2. Create the port (the Task 7 route).
  3. Create the shared printer `PrintBridge` on "Microsoft XPS Document Writer v4".
  4. Install and start the service.
  5. Register the event-log source `PrintBridge`.
  6. Write `HKLM\SOFTWARE\PrintBridge\SetDefaultPrinter` (DWORD, default 1).
  
  Uninstall reverses all of these and **never** touches anything named ScanBridge or TSPrint.
- `DefaultPrinter.ApplyForSession()` runs in the session agent at start. If `SetDefaultPrinter == 1`, it sets `PrintBridge` as the user's default (`SetDefaultPrinterW`).

- [ ] **Step 1: Write the failing tests:**
  - `Install_plan_order_is_feature_port_printer_service_eventlog_setting`
  - `Uninstall_plan_mentions_no_ScanBridge_or_TSPrint_names`: every step's target string excludes `ScanBridge` and `TSPrint`
  - `Plan_skips_feature_step_when_already_enabled`
- [ ] **Step 2:** FAIL → **Step 3:** implement → **Step 4:** PASS.
- [ ] **Step 5 (manual, on the test server):** `PrintBridge-Server.exe --install`; the printer `PrintBridge` appears; the service is running. Then `--uninstall`, and confirm that ScanBridge (if installed) still works.
- [ ] **Step 6: Commit** `"PrintBridge server: service, printer and installer"`

### Task 12: Build, CI and packaging

**Files:**
- Modify: `ScanBridge.sln` (add the 5 new projects), `tests/Unit/ScanBridge.Tests.Unit.csproj` (references to `PrintBridge.Core`, `PrintBridge.Printing`, `PrintBridge.Server`, `PrintBridge.SessionAgent`, `PrintBridge.Client`), `installer/Build-All.ps1`, `.github/workflows/build.yml`

- [ ] **Step 1:** Extend `Build-All.ps1` to publish `PrintBridge-Server.exe` and `PrintBridge-Client.exe` into `build\dist\`, embedding `PrintBridge.DvcPlugin.dll` (both bitnesses) in the client, and the port monitor (if route 2) in the server, with resource prefix `PrintBridge.Payload.`.
- [ ] **Step 2:** Add a CI step: `build\dist` contains exactly the four executables, and running `PrintBridge-Client.exe --extract <tmp>` lists both plugin DLLs.
- [ ] **Step 3:** Run CI. Expected: green, with the unit test count higher than before by the tests added in Tasks 1–11.
- [ ] **Step 4: Commit** `"Build and ship PrintBridge beside ScanBridge"`

### Task 13: Docs, support scripts, end-to-end verification

**Files:**
- Create: `docs/printbridge/SETUP.md`, `TROUBLESHOOTING.md` (XPS feature missing, spooler stopped, add-in not loaded, job stuck in queue, "your PC is not connected"), `SECURITY.md` (server buffer file, spooler `.SPL`, ACLs); `installer/PB-CHECK-SERVER.bat`, `PB-COLLECT-LOGS.bat`, `PB-SELF-TEST.bat` (prints `TestPage` through the local client with no RDP)
- Modify: `README.md` (a PrintBridge section with its own status table, rows initially "Built, not verified"), `docs/07-COMPATIBILITY.md` (mstsc only, and the cross-OS note from spec §6.9)

- [ ] **Step 1:** Write the docs and scripts.
- [ ] **Step 2: End-to-end on the owner's machines.** For each item below, record the date and result in the README status table:
  - Word: 3-page duplex print from the RDP session arrives on the PC's chosen printer.
  - 200-page PDF printed from Acrobat: the mouse stays responsive during transfer.
  - Two users print at once, and each gets only their own job.
  - Disconnect RDP mid-job: after 60 s the job fails with the not-connected text.
  - Switch the target to a label printer in the tray, print a label from the server app, and it comes out right.
  - ScanBridge still scans end to end.
- [ ] **Step 3: Commit** `"PrintBridge docs, scripts and verification record"`

---

## Spec coverage check

| Spec item | Task |
|---|---|
| §2.1 one "PrintBridge" printer; default printer per user | 11 |
| §2.2 job arrives with settings | 5, 9 |
| §2.3 tray: choose printer, settings, test page, recent jobs | 4, 5, 10 |
| §2.4 DVC, no ports | 2, 9 |
| §2.5 two exes, setup window, flags | 10, 11, 12 |
| §2.6 user isolation | 8, 9 |
| §6.2 capture (spike, route 1/2), routing, SYSTEM-only buffer, done on received | 7, 8, 9 |
| §6.3 60 s not-connected, printer error reporting | 8, 9 |
| §6.4 settings precedence, copies, Windows default fallback | 4, 5 |
| §6.6 protocol 0x50–0x55, PC→server credit, 256 MiB spill | 3, 6, 9 |
| §6.7 ProductIdentity, ScanBridge pinned, new projects, Build-All | 1, 2, 12 |
| §6.8 own PSK/pairing, no LAN fallback | 1 (separate `Software\PrintBridge` secret path), 9. ScanBridge's pairing code only authenticates the LAN fallback, so with no fallback in v1 PrintBridge ships no pairing UI. Its PSK is the per-session/local secret under its own key. |
| §6.9 format field, Core free of WPF, swappable transport | 3, 4 (csproj rule), 9 (`FrameChannel` over any `Stream`) |
| §6.10 docs and scripts | 13 |
