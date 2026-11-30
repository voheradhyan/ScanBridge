# PrintBridge security

PrintBridge moves other people's documents. The model is: a job reaches only the user who printed
it, only over that user's own Remote Desktop connection, and what the server holds at rest is
limited, protected and short-lived.

## The one deliberate difference from ScanBridge

ScanBridge keeps nothing at rest. **PrintBridge cannot.** The spooler hands a job to the port
once, and the port must be emptied immediately or one user's slow PC would hold up everyone else's
printing. So the service writes each job to a buffer file, releases the port, and then delivers
each user's jobs on that user's own queue.

It is a smaller change than it sounds. The Windows spooler already keeps its own copy of every job
on disk (a `.SPL` file under `%SystemRoot%\System32\spool\PRINTERS`) for as long as the job is
queued. PrintBridge adds a second copy for a shorter time.

## What is at rest on the server

| Item | Where | Protection | Lifetime |
|---|---|---|---|
| Buffer file, one per job: `<jobid>-<random>.spool` (the random part stops a repeated spooler job id from overwriting another job's file) | `%ProgramData%\PrintBridge\spool` | Directory ACL: SYSTEM and Administrators only, no access for Users. The whole `%ProgramData%\PrintBridge` folder is created by the elevated installer with that ACL, owned by Administrators; the service refuses to run on a junction or a folder owned by someone else | Deleted when the PC acknowledges the end of the job, or when the job fails. Everything left over is swept at service start. |
| Spooler `.SPL` / `.SHD` | `%SystemRoot%\System32\spool\PRINTERS` | Windows' own ACL (SYSTEM, Administrators) | Until the spooler finishes the job |
| Logs | `%ProgramData%\PrintBridge\logs`, `%LocalAppData%\PrintBridge\logs` | Per-user profile for user components; machine folder for the service | Rolling |

Logs hold sizes, page counts, job ids and error text. **Never document content.** Event-log
entries use job ids only.

Administrators on the server can read the buffer and the spooler files. That is true of any
printer on that server. Treat the server's administrators as trusted with printed content, as you
already do for the spooler.

## What is at rest on the PC

Jobs are assembled in memory up to 256 MiB. A larger job spills to a temporary file in a
directory only that user can read. The file is deleted after printing, and leftovers are swept
when the tray app starts. The PC then hands the job to the Windows spooler for the chosen printer,
as any print does.

## Who gets a job

1. The spooler gives the service the bytes through a Local Port that is a named pipe. The pipe's
   ACL allows only SYSTEM and Administrators, and rejects remote clients. The service creates it as
   the first instance of that name; if the name is already taken it stops rather than share it.
   The printer is **not shared**, and the service refuses any job whose machine name is not this
   server, because a network job names its user by a bare account name that could match a different
   person.
2. The service asks the spooler which job is currently printing on the PrintBridge printer. If
   there is not exactly one, it **fails closed**: no buffer file is ever written, the bytes are
   discarded as they arrive, an event-log entry is written, and the job is failed if one can be
   named.
3. The job's owner is the one logged-on user whose name matches the job's user name. The match is
   made against users currently signed in to the server, not through a general account lookup,
   which could reach a different account with the same name. Zero or several matching accounts
   fail closed.
4. The service forwards the job only to the session agent whose SID matches the owner. A mismatch
   is refused and logged. The agent's pipe has an ACL limited to that user's SID and rejects
   remote clients. Pipe names are global, so once connected the service also checks **who is
   serving the pipe** before sending a byte: it must be the agent process the service itself started
   for that session, running as the owner, in the owner's session. Anything else is refused,
   logged and event-logged. The PC-side plug-in makes the matching check on its own pipe (the
   server must run as the same user).
5. The agent sends it down that user's own Remote Desktop channel, to that user's own PC.

The point of failing closed is that the alternative failure is printing one user's document on
another user's PC.

## The wire

The transport is the user's own Remote Desktop channel, `PrintBridge`, inside their existing
Remote Desktop session and its encryption. Frames are at most 32 KiB and flow-controlled by credit
from the PC, so a large job cannot flood the connection. **Version 1 has no pairing and no network
path:** there is no key or code to exchange and no extra listening port. A job can only travel down
the channel of the session it belongs to.

## Processes and rights

- The PrintBridge **service** runs as LocalSystem, as the ScanBridge one does, because it needs to
  start the agent inside user sessions.
- The **session agent** runs as the signed-in user, not as SYSTEM.
- The **PC tray app** never elevates.
- The server printer is not shared and uses the in-box XPS driver only. No extra driver or kernel
  code is added.
- Job capture uses a standard Windows Local Port, so no code is loaded into the spooler. A bug in
  PrintBridge cannot crash `spoolsv.exe`.

## Residual risks

- A server administrator can read buffered and spooled jobs.
- A job that never reaches a connected PC sits in the buffer for up to 60 seconds before being
  failed and deleted; a crash in that window leaves the file until the next service start sweeps
  it.
- Jobs that fail closed because the owner cannot be identified are lost by design; the user
  prints again.
- Capture correctness under simultaneous printing by several users has to be proven on each
  deployment's server before it is trusted. See `docs/printbridge/spike-spool-capture.md`.
