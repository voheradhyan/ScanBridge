# PrintBridge setup

PrintBridge sends a print job from an application running on the Windows Server to a printer
attached to the user's own PC, through the same Remote Desktop connection the user is already
working in. The user prints to a printer called **PrintBridge**; the document appears on the PC's
printer.

```
App on the server -> printer "PrintBridge" -> spooler -> PrintBridge service
   -> that user's session agent -> [RDP virtual channel] -> mstsc add-in
   -> RemoteBridge tray app on the PC -> the PC's printer
```

## What you need

| | Requirement |
|---|---|
| **Client PC** (printer reachable from it) | Windows 10 1809+ or Windows 11 (x64). **Connects with `mstsc.exe`.** `RemoteBridge-Client.exe` is self-contained and carries its own .NET runtime. |
| **Server** | Windows Server 2019 / 2022 / 2025 (x64), administrator rights to install. `RemoteBridge-Server.exe` is self-contained. |
| **Printer** | Anything with a working Windows driver on the PC. A label printer works the same way as an office printer. |

> **The client must use `mstsc.exe`.** The Microsoft Store "Windows App" / MSRDC does not load RDP
> add-ins, so PrintBridge cannot see it. RemoteApp and RDWeb launches use `mstsc.exe` underneath
> and work normally. See `docs/07-COMPATIBILITY.md`.

## 1. Install the server component

On the server, run **`RemoteBridge-Server.exe`** as administrator. The setup window has two
checkboxes, **Scanning** and **Printing**. Tick **Printing** (both are on by default).

Unattended:

```bash
RemoteBridge-Server.exe --install --print
```

or, using the engine directly:

```bash
PrintBridge-Server.exe --install
```

The installer:

- turns on the Windows **XPS Services** feature if it is missing, and stops with a clear message
  if it cannot;
- creates a Local Port named `\\.\pipe\PrintBridge.Spool` and one printer called **PrintBridge**
  on the in-box "Microsoft XPS Document Writer v4" driver. The printer is deliberately **not
  shared**: Remote Desktop sessions see local printers without sharing, and a share would open a
  network path to it (the service also refuses any job not submitted on this server);
- registers the `PrintBridge` event-log source (the session agent, which runs as the user, writes
  failed-job entries to it);
- creates the data folder `%ProgramData%\PrintBridge` (with its `spool` and `logs` folders) itself,
  owned by Administrators and readable only by SYSTEM and Administrators. If something is already
  there that is a junction or is owned by an ordinary user, the installer sets it aside (renamed, never deleted, and named in its output) and recreates it, and the
  service refuses to start on such a folder (it says why in the event log);
- lists **PrintBridge Server** in Settings > Apps > Installed apps; its uninstall runs
  `PrintBridge-Server.exe --uninstall` (asking for administrator rights) and removes the entry;
- registers and starts the PrintBridge service (LocalSystem). It runs beside the ScanBridge
  service; they do not share a process, a pipe, a folder or a registry key.

By default PrintBridge is made each user's default printer **at logon** (once, when their session
starts), not on a reconnect or an unlock, so a printer a user chooses during the session is left alone.
A per-server setting turns this off: set the DWORD `HKLM\SOFTWARE\PrintBridge\SetDefaultPrinter`
to `0` (the installer writes `1` if the value is missing and keeps an existing one); it is read at
each logon.

Run **`PB-CHECK-SERVER.bat`** afterwards. It changes nothing and says plainly what is wrong.

## 2. Install the PC component

On each PC, run **`RemoteBridge-Client.exe`** (not elevated). It installs the whole suite; there is
no component to tick on the PC. It registers the PrintBridge RDP add-in beside the ScanBridge one, starts the tray app, and starts it at
sign-in. An existing ScanBridge client install is migrated in place and keeps its settings.

**Migration note: the direct-connection firewall rule.** If you ever ran
`ALLOW-DIRECT-CONNECTION.bat` on that PC, its Windows Firewall rule is tied to the old program
location (`...\Programs\ScanBridge\ScanBridge.Client.exe`). The client now lives in
`...\Programs\RemoteBridge\`, so the rule no longer matches and the optional LAN fallback for
scanning stops working. The installer detects the old rule (it only reads the firewall) and prints
a note; fix it by running `ALLOW-DIRECT-CONNECTION.bat` again **as an administrator**. Scanning and
printing through Remote Desktop do not use that rule and are unaffected.

**Close and reopen `mstsc.exe` after installing.** The add-in loads when a Remote Desktop
connection starts, so a connection that was already open will not have it.

## 3. Choose the printer on the PC

Open the tray app, **Print** tab. There is nothing to pair: the transport is the user's own Remote
Desktop connection.

- **No printer chosen:** jobs go to the PC's Windows default printer, using that printer's own
  defaults. Nothing to configure for the common case.
- **Choose a printer:** pick any installed printer. Settings are kept per printer in
  `%LOCALAPPDATA%\PrintBridge\config.json`: copies, one- or two-sided, colour or black and white,
  paper size, input tray and orientation. The tray list comes from the printer's own capabilities,
  so only options the printer really has are offered.
- Switching to a label printer is the same: choose it in the tray, set its paper size, print from
  the server application.

The PC's settings win over anything the server application asked for. Copies multiply: asking
for 2 copies in the application and 3 in the tray gives 6. The document's own page size and
orientation are kept unless an override is set on the PC.

**Print test page** in the tray prints a page through exactly the path a real job takes. The
tray also lists the last 20 jobs (kept in memory only) with their result.

## 4. Check it end to end

1. Connect with `mstsc.exe`.
2. In Word (or anything), print to **PrintBridge**.
3. The page comes out on the PC's printer. The tray shows the job as printed.

If it does not, `PB-SELF-TEST.bat` on the PC separates "printing is broken on the PC" from "the
Remote Desktop hop is broken", and `TROUBLESHOOTING.md` walks the chain.

## What happens when something is wrong

- **The PC is not connected** (the user is not connected, the user's print agent is still starting
  after a reconnect, or the tray app is not running on the PC): the server keeps trying for **60
  seconds** in total, in case the user is just reconnecting, then fails the job with the text
  `PrintBridge: your PC is not connected`, writes an event-log entry, and deletes the job.
- **The PC's printer fails** (offline, out of paper, driver error): the PC reports the reason. The
  server logs it and fails the job, and the PC's tray shows a notification.
- **Whenever the server fails a job**, the person who printed sees a message box titled
  "PrintBridge" in their own session, naming the document and the reason. (The print spooler has
  usually finished with the job by then, so its own status text is not a reliable place to look; the
  event log keeps the record too.)
- A job counts as done on the server once the PC has *received* it. Whether it then printed is
  shown in the tray and in the event log, not held in the server queue.

## Uninstall

```bash
RemoteBridge-Server.exe --uninstall
RemoteBridge-Client.exe --uninstall
```

The server removes the printer, the port, the service, the buffer folder and the Apps & Features
entry. The same uninstall is available from Settings > Apps > Installed apps > PrintBridge Server.

## Before you rely on it: verify job capture on your server

How the server identifies whose job is arriving on the port has to be proven on a real server
before it is trusted. Follow `docs/printbridge/spike-spool-capture.md`; it takes about an hour.
