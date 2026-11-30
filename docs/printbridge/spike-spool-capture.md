# Verifying job capture on a test server

**Who runs this:** the owner, once, on a Windows Server test box, before PrintBridge is trusted
with real users. It cannot run in a build container.

## Why this exists

PrintBridge captures a job with a standard Local Port whose name is a named pipe
(`\\.\pipe\PrintBridge.Spool`). The spooler writes the job's bytes into the pipe, and nothing else:
no job id, no user. So for every connection the service asks the spooler which job is currently in
the *printing* state on the PrintBridge printer, and takes the owner from that job's user name.

That design is safe only if two things hold on a real server:

1. **At the moment the bytes arrive, exactly one job is printing.** The spooler feeds a port one
   job at a time, so this should be true even when two users print together. It has to be seen.
2. **The user name the spooler reports can be matched to exactly one logged-on user**, for each kind
   of account you use: local, domain and Entra-joined.

The service already fails closed when either is not true (bytes discarded, buffer deleted, event-log
entry, job failed). This test shows how often that happens. A clean pass means the no-native-code
route is good. Any ambiguity means a small C++ port monitor must be built instead, which is told the
job id directly. Nothing is guessed in the meantime, so a failure here costs a lost print, never a
document on the wrong PC.

Two parts: **Part A** looks at what the spooler reports, with nothing of ours involved. **Part B**
runs the real service and the two-users-at-once test.

## Setup

Use a Server 2019 or 2022 box with Remote Desktop enabled, and two test accounts that can sign in
over Remote Desktop. Where you can, one account of each kind you use in production.

```powershell
Enable-WindowsOptionalFeature -Online -FeatureName Printing-XPSServices-Features
```

Install the printing part of the suite as in `docs/printbridge/SETUP.md`
(`RemoteBridge-Server.exe --install --print`). This creates the Local Port, the printer
**PrintBridge**, and the service. Confirm with `PB-CHECK-SERVER.bat`.

## Part A: what does the spooler call the user?

This part uses no PrintBridge code. It serves the pipe with a stub that just drains the bytes, and
records what the spooler says about each job as it prints.

1. Stop the real service so the stub can take the pipe, from an elevated PowerShell:

   ```powershell
   Stop-Service PrintBridge
   ```

2. Save this as `probe.ps1` and run it elevated. It stays running and prints a line per job.

   ```powershell
   $pipe = 'PrintBridge.Spool'
   $next = $null
   while ($true) {
       $s = $next
       if (-not $s) { $s = New-Object System.IO.Pipes.NamedPipeServerStream($pipe, 'In', 4, 'Byte') }
       $s.WaitForConnection()
       # Make the next instance now, before draining, so the spooler never finds the pipe missing.
       $next = New-Object System.IO.Pipes.NamedPipeServerStream($pipe, 'In', 4, 'Byte')
       $jobs = Get-PrintJob -PrinterName PrintBridge |
           Where-Object { $_.JobStatus -match 'Printing' }
       foreach ($j in $jobs) {
           '{0}  job {1}  user [{2}]  status [{3}]' -f (Get-Date -Format T), $j.Id, $j.UserName, $j.JobStatus
       }
       if (-not $jobs) { '{0}  connection with NO printing job' -f (Get-Date -Format T) }
       $n = 0; $buf = New-Object byte[] 65536
       while (($r = $s.Read($buf, 0, $buf.Length)) -gt 0) { $n += $r }
       '           bytes received: {0}' -f $n
       $s.Dispose()
   }
   ```

3. Print one page to **PrintBridge** from each test account over Remote Desktop (Notepad is fine,
   any app that prints).

4. Note the text inside `user [...]` for each account kind:

   | Account kind | Typical form | Example |
   |---|---|---|
   | Local | bare name, or `SERVER\name` | `alice` |
   | Domain | bare name, or `DOMAIN\name` | `alice` |
   | Entra-joined | the short account name, or `AzureAD\Name` | `AzureAD\AliceSmith` |

   Which form you get is exactly what is being recorded. Write down what you saw.

5. Press Ctrl+C in the probe window and `Start-Service PrintBridge`.

**Pass for Part A:** every job produces exactly one line with a user value, never "NO printing job"
and never two lines for one print. A job with no line means the spooler had not marked it printing
when the bytes arrived; that is an ambiguity failure.

The service accepts the user value as a bare name or as `DOMAIN\name` and compares it,
case-insensitively, with the name and domain of each logged-on user. It then requires exactly one
distinct SID to match. So the forms pass or fail like this:

| What you see in `user [...]` | Passes when |
|---|---|
| `alice` | Only one signed-in account on the server is named `alice` |
| `DOMAIN\alice` | Exactly one signed-in account is `alice` in domain `DOMAIN` |
| `SERVER\alice` | Exactly one signed-in account is `alice` on that machine |
| `AzureAD\AliceSmith` or a short name | The logged-on name and domain, as Windows reports them for that session, match it. Check with `query user` and `whoami` in the session. |
| A form that matches none of the above (for example a full sign-in address) | **Fails.** Record exactly what you saw; the matching rule must be extended before this account kind is used. |

## Part B: the real service

Run `Start-Service PrintBridge` if it is not running. From now on the real code is under test.

### B1. One user, one job

Sign in as account 1 over `mstsc.exe` with the PC component installed. Print a Word
document to **PrintBridge**. It should come out on that PC's printer.

Do this once for **each account kind** you use: local, domain, Entra. Record pass or fail for each.
A failure shows as an event-log entry (Application log, source `PrintBridge`) reading "the
submitting user does not match exactly one logged-on user", and the job showing
`PrintBridge: the server could not tell whose job this is`.

### B2. Two users at once, ten times

This is the test that decides the route.

1. Sign in two different accounts over `mstsc.exe` from two different PCs, each with its own
   printer, so you can tell where a job went. Label the printers or use a different paper size on
   each.
2. Each user opens the same 50-page Word document. Agree a moment ("3, 2, 1, print") and both
   print to **PrintBridge** at the same instant.
3. Wait until both finish. Check:
   - each PC printed its own user's document, and only that;
   - both documents are complete (50 pages, readable);
   - the Application event log has **no** `PrintBridge` warnings for the run.
4. Repeat for **10 runs**, varying who clicks first. Also do a few runs where one user's PC is busy
   (a long job in progress) while the other prints, to confirm one user's wait does not delay the
   other.

Record a table:

| Run | A got A only | B got B only | Both complete | Event-log warnings |
|---|---|---|---|---|
| 1 | | | | |
| ... | | | | |
| 10 | | | | |

Also run once with the **same** user signed in twice (two sessions) printing at once, to see
which session receives it (it should be that user's most recently active session; the service log
says which).

### B3. Check the bytes are Microsoft XPS, and that the PC prints them

The v4 "Microsoft XPS Document Writer" can emit **OpenXPS (OXPS)** as well as Microsoft XPS. The PC
prints with WPF, which opens Microsoft XPS only, and the Windows XPS Viewer opens **both**, so
"it opens in the XPS Viewer" proves nothing here. Check the real thing two ways:

1. **Through the real print path.** Print a 200-page job to **PrintBridge** from an application in an
   RDP session and watch the PC's tray (or run `PB-SELF-TEST.bat` for the PC-side path). The job must
   print, and the tray's recent-jobs list must show it as printed. If the server produced OpenXPS the
   PC refuses it with **"The server produced OpenXPS, which this version cannot print"**, which also
   appears in the event log; that is a B3 failure.
2. **By content type.** While the long job is in transit, copy the buffered file
   (`%ProgramData%\PrintBridge\spool\<id>-<guid>.spool`, as an administrator; the name carries a random
   part, so list the folder), rename the copy to `.zip`, and open `[Content_Types].xml` and
   `_rels\.rels`. Microsoft XPS has `application/vnd.ms-package.xps-fixeddocumentsequence+xml` and
   the relationship `http://schemas.microsoft.com/xps/2005/06/fixedrepresentation`. OpenXPS names
   `oxps` / `openxps.org` instead. Record which you saw.

If it is OpenXPS, set the printer's output format back to XPS (its Printing Preferences, Advanced
options, if the driver offers one) or add OpenXPS conversion before release; the shipped client cannot print it.

## Decision

**Route 1 (the shipped no-native-code route) is accepted** if all of these hold:

- Part A: every print gave exactly one printing job with a user value;
- B1 passed for every account kind you will deploy;
- B2: 10 of 10 runs gave each user only their own, complete document, with no event-log warnings;
- B3: the captured bytes are Microsoft XPS (not OpenXPS) and the PC prints them.

Keep the date, server build, the user forms seen and the table above; they go into the README status table when its PrintBridge section is written.

## If it fails

Do not run PrintBridge for real users on a failing result. Classify it:

| Symptom | Meaning | Action |
|---|---|---|
| Event-log "N jobs are printing ... not guessing" in B2 | Two jobs were printing when a connection arrived. The pipe route cannot tell them apart. | **Build route 2.** Capture needs a C++ port monitor (`PrintBridge.PortMon`, x64, loaded by the spooler) that receives the job id from `StartDocPort` and passes it ahead of the bytes. The server job pipeline does not change; only the source of jobs does. |
| Part A shows "NO printing job" | The spooler marks the job printing after the bytes begin | Same: route 2. |
| "does not match exactly one logged-on user" for one account kind only | The reported user name is in a form the matching rule does not cover, or two accounts share a name | If the form is just different, extend the matching for that form and run B1 again. If two accounts really share a name across domains, that deployment is not supported by name matching; route 2 gives the owner directly. |
| A document arrived on the wrong PC | **Stop.** This should be impossible given the fail-closed rule. Keep the logs, collect them with `PB-COLLECT-LOGS.bat`, and report it before anything else is tried. |
| Bytes not valid XPS (B3) | The port is being written by something other than the XPS driver | Check the printer's driver is "Microsoft XPS Document Writer v4" and the port is the Local Port. |

Report the failing symptom with the Part A output, the event-log text and the collected logs.
