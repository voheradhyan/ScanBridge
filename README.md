<p align="center">
  <img src="assets/remotebridge.svg" alt="RemoteBridge Suite" width="128" height="128">
</p>

# RemoteBridge Suite

**Your scanner and your printer, inside your Remote Desktop session.**

A scanner or printer attached to your own Windows PC becomes usable by applications running
in a Remote Desktop session on a Windows Server — with no step where you scan locally, save a
PDF and upload it, or print to a PDF and carry it back. You connect with `mstsc.exe` as you
always did; the devices follow you.

Built from scratch for Windows Server Remote Desktop Services. Two products, one install on
each side: one server setup, one tray app on the PC.

## What's in the suite

<table>
<tr>
<td width="72" valign="top"><img src="assets/scanbridge.svg" alt="" width="64" height="64"></td>
<td valign="top">

**ScanBridge** — scanner redirection. A virtual TWAIN data source on the server forwards the
scan to the real scanner on your PC, over TWAIN or WIA, and the page comes back into the
application that asked for it. Every TWAIN application works.

</td>
</tr>
<tr>
<td width="72" valign="top"><img src="assets/printbridge.svg" alt="" width="64" height="64"></td>
<td valign="top">

**PrintBridge** — printing to the PC's printer. The server gets one printer, called
**PrintBridge**. Print to it from any application and the document comes out on the printer
you chose on your PC, or on the PC's Windows default printer if you chose none.

</td>
</tr>
</table>

The two products share nothing on the wire: separate virtual channels, separate pipes,
separate folders and registry keys. They share the executables you deploy and the tray app
you use.

## How it works

ScanBridge, scanner to application:

```
[ Physical scanner ]
        │ TWAIN / WIA
[ ScanHost ]  ──── isolated per job; x64 is a role of RemoteBridge-Client.exe,
        │           x86 ships as a separate file (a driver's bitness picks the host)
        │ named pipe (ACL: one SID, HMAC)
[ RemoteBridge-Client.exe ]  ──── tray agent on your PC
        │ named pipe
[ ScanBridge.DvcPlugin.dll ]  ──── loaded inside mstsc.exe
        │
        │  RDP Dynamic Virtual Channel "ScanBridge"  (inside the existing :3389)
        │
[ ScanBridge.Server.exe --session-agent ]  ──── one per RDP session, runs as the user
        │ named pipe (ACL: one SID, HMAC)
[ ScanBridge.ds ]  ──── virtual TWAIN Data Source, x86 + x64
        │ TWAIN
[ Acrobat / ERP / DMS / NAPS2 ]
```

PrintBridge, application to printer:

```
[ Any application on the server ]
        │ prints to the printer "PrintBridge"
[ Print spooler ]  ──── Local Port \\.\pipe\PrintBridge.Spool, XPS driver
        │ the job's bytes
[ PrintBridge-Server.exe ]  ──── LocalSystem service; job buffer readable by SYSTEM and Administrators only,
        │                         owner resolved from the spooler's job, never guessed
        │ named pipe, one per session
[ PrintBridge-Server.exe --session-agent ]  ──── one per RDP session, runs as the user
        │
        │  RDP Dynamic Virtual Channel "PrintBridge"  (inside the existing :3389)
        │
[ PrintBridge.DvcPlugin.dll ]  ──── loaded inside mstsc.exe
        │ named pipe
[ RemoteBridge-Client.exe ]  ──── tray agent on your PC; assembles the job, applies your
        │                         printer choice and options
        │ Windows printing
[ Your PC's printer ]
```

Each direction deploys as the two files below. The session agents and the 64-bit ScanHost are
roles of those executables, chosen by a command-line switch, rather than separate files;
`ScanBridge.ds` and the two DVC add-ins stay separate because they load into other processes
(the host application, `mstsc.exe`) rather than running on their own.

## What ships

Two self-contained executables, produced by `installer\Build-All.ps1` and left in
`build\dist\`. Each carries its whole payload — both products' engines, native DLLs and add-ins
— so there is nothing else to copy alongside them. (Sizes are not quoted here: they move with
every build; `Build-All.ps1` prints the current ones.)

| | Runs as | What it does |
|---|---|---|
| `RemoteBridge-Server.exe` | administrator | Setup window with **Scanning** and **Printing** checkboxes (both on by default); `--install` and `--uninstall` for unattended use |
| `RemoteBridge-Client.exe` | your own account — never elevated | One tray application with **Scan** and **Print** tabs; installs itself for the current user |

**The client refuses to run elevated**, and says why: everything it installs belongs to one
user — the RDP add-ins are registered under `HKCU`, the key it authenticates with is protected
by that user's own DPAPI key, and the tray application has to run as the person whose devices
they are. An elevated install writes all of that into the administrator's account, where the
user it was meant for cannot see any of it, and it fails in the most confusing way possible:
by appearing to succeed.

**`--extract`** needs no administrator rights and installs nothing. It writes the files carried
inside an executable to a folder you choose, with a hash for each, so "does this installer
actually contain its payload" can be answered from outside the file. `Build-All.ps1` runs it
against both executables as its last step and fails the build if either comes back empty.

## Quick start

Do the server first; a PC installed before the server has nothing to talk to.

1. **On the server**, as an administrator, run `RemoteBridge-Server.exe`. Leave **Scanning**
   and **Printing** ticked, or untick the one you do not want. Unattended:

   ```bash
   RemoteBridge-Server.exe --install            # both
   RemoteBridge-Server.exe --install --print    # printing only
   RemoteBridge-Server.exe --install --scan     # scanning only
   ```

2. **On the PC**, from an ordinary, *not* elevated, prompt (or just double-click it):

   ```bash
   RemoteBridge-Client.exe --install
   ```

3. **Close and reopen `mstsc.exe`**, then connect. The add-ins load when a connection starts.
   In any TWAIN application pick **`ScanBridge (YOUR-PC-NAME)`**; in any application, print
   to **`PrintBridge`**.

To build the two files yourself:

```bash
powershell -ExecutionPolicy Bypass -File installer\Build-All.ps1
```

Step by step:

| | |
|---|---|
| [SETUP-GUIDE.md](SETUP-GUIDE.md) | The walkthrough for both machines |
| [docs/03-SETUP.md](docs/03-SETUP.md) | ScanBridge: build, install, configure, hardware test checklist |
| [docs/printbridge/SETUP.md](docs/printbridge/SETUP.md) | PrintBridge: install, choosing a printer, checking it works |

Check the local scanner stack at any time, without RDP:

```bash
RemoteBridge-Client.exe --enumerate-once
```

## Two things to know before you deploy

**The client must connect with `mstsc.exe`.** The Microsoft Store "Windows App" / MSRDC does
not load RDP add-ins, and neither do FreeRDP, Royal TS or Jump Desktop. RemoteApp and RDWeb
use `mstsc.exe` underneath and work fine. This applies to both products.

**Windows Fax and Scan and the Windows Scan app will not see the scanner.** They are WIA-only,
and a virtual WIA device needs a Microsoft-attested driver signature (EV certificate +
Partner Center account). Every TWAIN application — Acrobat, ERP, document management,
NAPS2, IrfanView — works. The same boundary applies to any scanner redirection without a
signed WIA driver. Printing is not affected.

The scanner boundary is explained in [docs/01-FEASIBILITY.md](docs/01-FEASIBILITY.md).

## Status

### ScanBridge

| Component | State |
|---|---|
| Virtual TWAIN Data Source (C++, x86 + x64) | Built. Full state machine 3→7, capability negotiation, native/memory/file transfer |
| RDP DVC plugin (C++, x86 + x64) | Built. `IWTSPlugin` / `IWTSListenerCallback` / `IWTSVirtualChannelCallback` |
| Protocol (C# + C++ mirror) | Built, 29 unit tests green |
| WIA backend | Built, **verified against real hardware** |
| TWAIN backend | Built, **verified against real hardware** (enumeration + capability negotiation) |
| ScanHost (x64 + self-contained x86) | Built, verified |
| Local agent | Built, verified end to end |
| Session agent + relay | Built, WTS interop verified at runtime |
| Windows service | Built |
| WPF tray UI | Built |
| Installers — setup window with folder choice, shortcuts, start-with-Windows; `--install` / `--uninstall` still there for unattended use | Built, run on both machines |
| In-memory scan preview | Built — a test scan is shown and never written to disk |
| **Discovery by a real TWAIN manager** | **Verified**, x86 and x64, against an unmodified `twaindsm.dll` |
| **Full scan, everything but the RDP hop** | **Verified** — real page off real hardware via `SELF-TEST.bat` |
| End-to-end scan through a live RDP session | **Verified** 21 Aug 2026 — NAPS2 on a Windows Server 2019 RDS host, scanner on the user's Windows 11 laptop, page and colours correct. It first worked on 14 Aug 2026, but under the product's former name; renaming it moved the add-in registration and the channel name, so that run was repeated afterwards rather than inherited. |

How ScanBridge is checked against something real rather than against itself — TWAIN
constants, discovery, and the scan path — is in
[docs/09-SCANBRIDGE-VERIFICATION.md](docs/09-SCANBRIDGE-VERIFICATION.md).

### PrintBridge

| Component | State |
|---|---|
| Spool capture (Local Port on a named pipe, XPS driver) | Built, CI-green; awaiting on-hardware verification. The test to run is [docs/printbridge/spike-spool-capture.md](docs/printbridge/spike-spool-capture.md) |
| Owner resolution (which logged-on user printed the job) | Built, CI-green; awaiting on-hardware verification. Fails closed: if the owner is ambiguous the job is discarded, never delivered to the wrong PC |
| The PC printing path (assemble, choose printer, print) | Built, CI-green; awaiting on-hardware verification |
| End to end over RDP | Built, CI-green; awaiting on-hardware verification |

"CI-green" means it builds and its automated tests pass on Windows; it does not mean anyone has
printed a page through it on a real server yet. Until the rows above say otherwise, treat
PrintBridge as untested on hardware.

Everything in the suite compiles clean at `/W4` (native) and `TreatWarningsAsErrors` (managed).

## Command-line reference

`--help` on either file prints this from the binary itself.

```
RemoteBridge-Server.exe                         open the setup window (Scanning, Printing)
RemoteBridge-Server.exe --install [--scan] [--print]
                                                install scanning, printing, or (with neither
                                                switch) both
RemoteBridge-Server.exe --uninstall             remove both
RemoteBridge-Server.exe --extract <folder>      write out the two carried engines, installing
                                                nothing

RemoteBridge-Client.exe                         start the tray application (once --install
                                                has run, so it knows where its payload landed)
RemoteBridge-Client.exe --install [--to <folder>]  install for the current user and start it
RemoteBridge-Client.exe --uninstall             remove it
RemoteBridge-Client.exe --enumerate-once        list the scanners this PC can see, then exit
RemoteBridge-Client.exe --pairing-code          print the code that pairs this PC with a session
RemoteBridge-Client.exe --print-test-page       print a test page on the printer PrintBridge would
                                                use (exit code 0 when printed, 1 otherwise)
RemoteBridge-Client.exe --extract <folder>      write out the carried files and their hashes
```

Installing and removing on the server need administrator rights; the client must not be elevated.

The two engines are the files `RemoteBridge-Server.exe --extract` writes out,
`ScanBridge-Server.exe` and `PrintBridge-Server.exe`. The setup runs them for you, and each can
also be run on its own:

```
ScanBridge-Server.exe --install [--to <folder>] | --uninstall | --console | --extract <folder>
PrintBridge-Server.exe --install [--to <folder>] | --uninstall | --console
```

`--console` runs the service in the foreground, for diagnostics.

Once installed, the ScanBridge engine is `%ProgramFiles%\ScanBridge\ScanBridge.Server.exe`.
It takes one more switch, which is run inside the user's own session:

```
%ProgramFiles%\ScanBridge\ScanBridge.Server.exe --pair=<code>
```

`--pair=<code>` pairs a session with a PC for ScanBridge's direct-connection fallback, used when
the RDP channel cannot carry data; get the code from `RemoteBridge-Client.exe --pairing-code`.

## Layout

```
src/
  ScanBridge.Protocol/     wire format, framing, flow control, HMAC handshake
  ScanBridge.Common/       DPAPI secrets, SDDL-locked pipes, Serilog, config
  ScanBridge.Rdp/          WTS virtual channel + session interop
  ScanBridge.Scanner/      TWAIN and WIA backends, DIB → JPEG/PNG codec
  ScanBridge.ScanHost/     sacrificial acquisition process (x86 + x64)
  ScanBridge.Agent/        local agent: protocol endpoint, ScanHost orchestration
  ScanBridge.SessionAgent/ server side: DVC ⇄ data source relay (a role of ScanBridge.Server.exe)
  ScanBridge.Server/       LocalSystem service, spawns session agents
  ScanBridge.Setup/        setup window shared by both installers
  ScanBridge.Client/       WPF tray app; publishes as RemoteBridge-Client.exe, with the x64
                           ScanHost and both RDP add-ins embedded inside it
  PrintBridge.Core/        print protocol, job assembly, client install plan; no WPF
  PrintBridge.Printing/    the PC's printers and capabilities
  PrintBridge.Server/      spool capture, owner resolution, job buffer, service
  PrintBridge.SessionAgent/ server side: per-session relay (a role of PrintBridge-Server.exe)
  RemoteBridge.ServerSetup/ publishes as RemoteBridge-Server.exe; carries both engines

native/
  include/                 TWAIN ABI, protocol mirror, pipe + crypto, logger
  ScanBridge.TwainDS/      the virtual TWAIN Data Source
  ScanBridge.DvcPlugin/    the mstsc.exe add-in (PrintBridge's is a build of the same code
                           under its own channel name)
  tools/                   dsmprobe, dsmenum, dstest: drive a REAL TWAIN manager

installer/
  Build-All.ps1            builds everything and packs build\dist\RemoteBridge-Server.exe
                           and RemoteBridge-Client.exe
  ConstantCheck/           checks TWAIN constants against NAPS2's NTwain.dll — runs first
tests/                     Unit (builds anywhere) and WindowsUi (WPF, Windows only)
assets/                    suite and product marks; see assets/README.md
docs/                      feasibility, architecture, setup, troubleshooting, security
```

## Documentation

| | |
|---|---|
| [01-FEASIBILITY.md](docs/01-FEASIBILITY.md) | How this class of product works, what is and is not possible, and why |
| [02-ARCHITECTURE.md](docs/02-ARCHITECTURE.md) | Components, data path, protocol, streaming, reconnect |
| [03-SETUP.md](docs/03-SETUP.md) | ScanBridge: build, install, configure, hardware test checklist |
| [04-TROUBLESHOOTING.md](docs/04-TROUBLESHOOTING.md) | Fault isolation, hop by hop |
| [05-SECURITY.md](docs/05-SECURITY.md) | Threat model, authentication, least privilege, known limitations |
| [06-SECURITY-REVIEW.md](docs/06-SECURITY-REVIEW.md) | Findings from the review before publication: fixed, accepted, scheduled |
| [07-COMPATIBILITY.md](docs/07-COMPATIBILITY.md) | What has actually been run, and what is only supported by design |
| [08-ORIENTATION.md](docs/08-ORIENTATION.md) | **Start here if you are picking this up cold.** What went wrong, how each fault was found, and which lessons the build now enforces |
| [09-SCANBRIDGE-VERIFICATION.md](docs/09-SCANBRIDGE-VERIFICATION.md) | How ScanBridge is checked against real components, and why the executables are built the way they are |
| [printbridge/SETUP.md](docs/printbridge/SETUP.md) | PrintBridge: install, choose a printer, verify |
| [printbridge/TROUBLESHOOTING.md](docs/printbridge/TROUBLESHOOTING.md) | PrintBridge: fault isolation |
| [printbridge/SECURITY.md](docs/printbridge/SECURITY.md) | PrintBridge: threat model and limits |
| [printbridge/spike-spool-capture.md](docs/printbridge/spike-spool-capture.md) | The on-hardware test that decides whether job capture needs a native port monitor |

## Before production

Authenticode-sign `ScanBridge.ds`, `ScanBridge.DvcPlugin.dll` and the PrintBridge add-in. They
load into third-party processes (Acrobat, `mstsc.exe`), which is exactly where antivirus is
most suspicious of unsigned DLLs.

## Contributing, security, license

See [CONTRIBUTING.md](CONTRIBUTING.md) for how to build and what a change has to pass,
[SECURITY.md](SECURITY.md) for how to report a vulnerability, and [LICENSE](LICENSE) for the
license. By taking part you agree to the [code of conduct](CODE_OF_CONDUCT.md).
