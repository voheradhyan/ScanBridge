# What this runs on

Two lists: what has actually been run, and what the code is written to support but nobody has
tried. The second list is not a promise. It is written down so that a bug report from one of
those environments is recognised as "first time anyone has been there" rather than argued with.

Only one hardware combination has ever executed a full scan, so the honest summary is: this is
known to work in one place, and designed to work in many.

## Verified

| | |
|---|---|
| Client OS | Windows 11, consumer edition |
| Server OS | Windows Server 2019 (build 17763), RDS Session Host, multi-user |
| Connection | `mstsc.exe` over a LAN |
| Scanner | Consumer multifunction inkjet, WIA only, flatbed |
| Application | NAPS2, **32-bit**, memory transfer |
| Transports | RDP dynamic virtual channel; loopback (self-test). |
| Transfer mechanisms | native, memory, memory-file and file, both bitnesses, against real hardware |
| Installation | Both installers run on their own machine: the server's elevated on the 2019 host — service registered, session agent started, a scan completed through it — and the client's unelevated on the Windows 11 laptop |

## Supported by design, never exercised

Each row says what would most likely break first, so a failure can be recognised quickly.

| Environment | Written to work because | Watch for |
|---|---|---|
| Windows 10 / 8.1 client | No API newer than Windows 8.1 is used; the DVC plugin API is unchanged since Windows 7 | Add-in registration under a different Remote Desktop client build |
| Windows Server 2016 / 2022 / 2025 | Only WTS APIs stable across all of them | Session enumeration differences on 2025 |
| A non-RDS host (Windows 10/11 with Remote Desktop enabled) | Session logic keys off "is this a remote session", not off RDS | Single-session hosts number sessions differently |
| **TWAIN-only scanners** | Full TWAIN backend, x86 and x64 hosts | **This path has never run.** It carried three wrong constants until 14 Aug 2026 precisely because the only scanner on hand was WIA. Treat the first TWAIN scan on real hardware as unproven. |
| Sheet-fed and duplex scanners | Feeder, duplex and page-count capabilities are negotiated from what the device reports | `CAP_XFERCOUNT` handling with a real ADF; ending a multi-page job |
| Several scanners on one PC | Enumeration collapses WIA/TWAIN duplicates and honours a chosen default | The WIA-to-TWAIN shim's `WIA-` name prefix is assumed; a localised Windows may name it differently |
| Several users scanning at once on one host | Every pipe, key and agent is scoped by SID and session id | Contention for one client PC from two sessions |
| 64-bit scanning applications | Both bitnesses of the data source are installed | 64-bit TWAIN needs `TWAINDSM.dll`, which many machines lack |
| Non-Latin machine names | The scanner name is truncated on a UTF-8 character boundary, not a byte | Applications that assume ASCII in `TW_STR32` |
| The encrypted TCP fallback | Same protocol, AES-256-GCM, pairing key | Verified between two processes; **never between two machines** |

## Known not to work, by design

| | Why |
|---|---|
| Microsoft Store "Windows App" / MSRDC, FreeRDP, Royal TS, Jump Desktop | They do not load RDP add-ins. There is no workaround; `mstsc.exe`, RemoteApp and RDWeb are fine. |
| Windows Fax and Scan, the Windows Scan app | WIA-only. A virtual WIA device needs a Microsoft-attested driver signature (EV certificate and a Partner Center account). Every TWAIN application works. This is a limit of the Windows driver-signing rules, not of ScanBridge. |
| macOS or Linux clients | The client half is Windows-specific: DPAPI, WTS, named pipes, and an `mstsc.exe` add-in. See the note below on what a later cross-OS build would take. |
| Scanning *to* a server-side scanner | Backwards from this product's purpose. |

## PrintBridge

Printing has the same client rule and the same server rule as scanning: **the client must be
`mstsc.exe`** (or RemoteApp / RDWeb, which use it), on Windows 10 1809+ or Windows 11, against
Windows Server 2019 / 2022 / 2025. The Microsoft Store "Windows App" / MSRDC, FreeRDP, Royal TS and
Jump Desktop do not load RDP add-ins, so PrintBridge cannot see them either. Any printer with a
working Windows driver on the PC is a valid target, including label printers.

None of this has been exercised on real hardware yet; see the status table in the README. The one
thing that must be verified on a real server before relying on it is job capture under
simultaneous printing: `docs/printbridge/spike-spool-capture.md`.

### Other operating systems, later

v1 is Windows only, but the design keeps three doors open so a later build is an addition rather
than a rewrite:

- **Format negotiation.** The capability bitmask in the handshake can say "accepts XPS" or "accepts
  PDF". A Windows client advertises XPS. A future macOS or Linux client would advertise PDF only,
  and the server would convert before sending, so every client stays simple. Job messages already
  carry the document format; v1 implements XPS only.
- **A PC side with the protocol and Windows printing kept apart.** The session and protocol code
  does not reference WPF or `System.Printing`; everything Windows-specific sits in its own
  library. A later client printing PDF through CUPS would reuse the protocol code.
- **Transport behind one stream abstraction.** Non-Windows Remote Desktop clients do not load
  `mstsc.exe` add-ins. A later build would need either a FreeRDP channel plugin (Linux, and Mac
  through FreeRDP-based clients) or a network fallback, which can be added without touching job
  handling.

## Environment assumptions the code deliberately does not make

Worth stating, because each was checked rather than assumed:

- **No hard-coded paths.** Locations come from `AppPaths`, resolved from environment folders.
  `InstallDirectory` resolves through `ProgramW6432` so that a 32-bit component and a 64-bit one
  agree on one answer rather than differing by their own bitness.
- **No hard-coded account names.** The installer grants rights by SID (`*S-1-5-32-545`), not by
  the name "Users", which is localised on a German or French Windows.
- **No OS version gates.** Nothing branches on a build number.
- **No culture-sensitive parsing.** The wire protocol is binary; the only culture-aware
  formatting is timestamps shown in the interface.
- **No assumption of exactly one session, one scanner or one link.** All three are collections.
