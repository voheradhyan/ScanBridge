# PrintBridge troubleshooting

Work top to bottom. Each section narrows the fault to one hop:

```
app -> printer "PrintBridge" -> spooler -> port pipe -> PrintBridge service
    -> session agent -> [RDP channel] -> mstsc add-in -> tray app -> PC printer
```

## Where the logs are

Logs follow what a component runs as. Document content is never logged; sizes, page counts and
job ids are.

| Where | What writes there |
|---|---|
| Server `%ProgramData%\PrintBridge\logs\` | The PrintBridge service |
| `%LocalAppData%\PrintBridge\logs\` of each user, on the server | That user's session agent |
| `%LocalAppData%\PrintBridge\logs\` on the PC | The tray app and the add-in inside `mstsc.exe` |
| Windows Event Viewer, Application log, source `PrintBridge` | Failed jobs, ambiguous captures, not-connected |

**`PB-COLLECT-LOGS.bat`** bundles all of these on one machine into a zip on the Desktop. Run it on
both the server and the PC when asking for help.

## First: split the problem in half

Double-click **`PB-SELF-TEST.bat`** on the PC. It prints a test page through the local tray app to
the chosen printer, with no server and no Remote Desktop.

- **Passes:** printing on the PC is fine. The fault is on the server or in the Remote Desktop hop.
- **Fails:** ignore Remote Desktop. The fault is the printer, its driver, or the tray app.

On the server, **`PB-CHECK-SERVER.bat`** checks everything the server side needs.

## The PrintBridge printer is missing, or the installer says XPS is missing

The printer uses the in-box XPS driver, which comes with the **XPS Services** Windows feature.

```bash
Get-WindowsOptionalFeature -Online -FeatureName Printing-XPSServices-Features
Enable-WindowsOptionalFeature -Online -FeatureName Printing-XPSServices-Features
```

Then run the installer again. If the feature cannot be enabled (a locked-down image, or no source
files available), the installer stops with a message rather than leaving a half-made printer. Look
for the driver with `Get-PrinterDriver "Microsoft XPS Document Writer v4"`.

## Printing does nothing: the spooler service

```bash
Get-Service Spooler
Start-Service Spooler
```

If the spooler is stopped, every printer on the server is dead, not only PrintBridge. A spooler that
keeps stopping is usually a bad third-party driver; check Event Viewer, System log.

Also check the **PrintBridge service** is running (`Get-Service PrintBridge`). The port is a pipe the
service serves. If the service is down the spooler cannot open the port and the job errors at once.

## Nothing arrives: the add-in is not loaded

The add-in loads when `mstsc.exe` starts a connection.

1. **Close every `mstsc.exe` window and connect again.** A connection opened before the install
   does not have the add-in.
2. Check the registration on the PC:
   `reg query HKCU\Software\Microsoft\Terminal Server Client\Default\AddIns\PrintBridge`
3. Check it is `mstsc.exe` and not the Microsoft Store "Windows App", which never loads add-ins.
4. Check the tray app is running and its Print tab says connected.

The add-in's own log (`dvcplugin-*.log` under `%LocalAppData%\PrintBridge\logs\`) says whether the
channel opened.

## The job sits in the queue, or shows "Error"

Open **Print Management** or run `Get-PrintJob -PrinterName PrintBridge` on the server.

| Status text | Meaning | Do |
|---|---|---|
| `PrintBridge: your PC is not connected` | No connected session for that user, or the channel is down, for 60 seconds | Reconnect with `mstsc.exe`, check the tray app is running, print again |
| `PrintBridge: the server could not tell whose job this is` | One job was printing but its user did not match exactly one logged-on user, so the server refused rather than guess | See "Ambiguous capture" below |
| `PrintBridge: the server could not capture the job` | Reading the job from the port failed | See the service log; check free disk space under `%ProgramData%` |
| `PrintBridge: could not deliver the job to your PC` | The channel dropped mid-transfer | Reconnect and print again |
| Printing, not moving | The service is not reading the port | Start the PrintBridge service; check the buffer folder is writable by SYSTEM |

When several jobs (or none) are printing at the moment bytes arrive, the server cannot name a job to
fail. Nothing is delivered, no status text is set, and the only trace is an event-log entry; the
job may simply sit or error in the queue. Look in the Application event log, source `PrintBridge`.

A stuck job can be cleared with `Get-PrintJob -PrinterName PrintBridge | Remove-PrintJob`. Leftover
files in `%ProgramData%\PrintBridge\spool` are swept whenever the service starts.

## "Your PC is not connected" but you are connected

- Is the tray app running on the PC (check the tray)? It owns the PC end of the channel.
- Did you connect with `mstsc.exe`? Other clients do not load the add-in.
- Is this the session signed in as the user that printed? Jobs go only to the user who printed
  them. If the user has several sessions, the most recently active one is used.
- Server log `sessionagent-*.log`: does the agent for your session show the channel opening?

## Ambiguous capture

An event-log entry such as "2 jobs are printing on PrintBridge; not guessing" or "the submitting
user does not match exactly one logged-on user" means the server refused to route a job. This is
deliberate: guessing wrong would print one user's document on another user's PC.

The user name the spooler records is compared with the users logged on to the server. Typical
causes:

- Two accounts with the same user name in different domains are both signed in.
- A service or scheduled task printing under an account that has no session. PrintBridge delivers
  only to a logged-on user.
- Two jobs genuinely at the port at once. If this happens in normal use, the capture route has to
  change; send the logs, the results from `docs/printbridge/spike-spool-capture.md`, and the
  event-log text.

## It prints, but wrong

- **Wrong printer:** the tray's target, or, if none is chosen, the PC's Windows default printer.
- **Wrong tray or paper size:** the PC's per-printer settings override the application's choice.
  Clear them in the tray to let the document decide.
- **Too many copies:** copies multiply. Application 2 times tray 3 is 6.
- **Duplex or tray options missing:** the list is the printer's own report. If the driver does not
  report a tray, it is not offered.
- **Large job slow:** PC-side assembly uses memory up to 256 MiB, then a temporary file in a
  folder only that user can read, removed after printing. Nothing to do; the mouse should stay
  responsive.

## Both products installed

PrintBridge and ScanBridge use separate services, channels, pipes, folders and event sources.
Stopping one does not affect the other. If scanning still works and printing does not, the fault is
in the PrintBridge chain above; the reverse holds too.
