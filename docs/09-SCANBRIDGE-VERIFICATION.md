# ScanBridge: how it is verified, and how the executables are built

Moved out of the README when it became the RemoteBridge Suite product page. The Verification
section is carried over verbatim. The second section is reworded to cover both products, and
the stale file sizes are gone.

## Verification

Three things here cannot be established by testing the components against themselves, so all
three are checked against something real.

**TWAIN constants.** `installer\ConstantCheck` runs first in `Build-All.ps1`, before anything
else compiles, and checks every constant in `native/include/rs_twain.h` and `TwainTypes.cs`
against the enums compiled into NAPS2's `NTwain.dll` — a real TWAIN implementation outside this
repository. A wrong `DAT_` value cannot be caught by any test that shares our own header: the
data source manager forwards `DG`/`DAT`/`MSG` untouched, so a data source and a test that both
define the same wrong number agree with each other perfectly and disagree with every real
application. That mistake shipped past 67 unit tests, the real-manager discovery gate below, and
end-to-end scans in three of the four transfer mechanisms, and cost two days to find. It is now
a build gate rather than something to remember.

**Discovery.** `installer\Build-All.ps1` then runs `dsmprobe`, which loads a genuine
`twaindsm.dll`, patches its import table so `GetWindowsDirectory` returns a scratch folder,
drops the freshly built data source in, and asks the manager what it found. The build fails if
the manager does not list it. This exists because a data source can load, initialise, answer
every direct call correctly, pass every unit test, and still be invisible to every scanning
application on the machine — see the note at the end of `docs/04-TROUBLESHOOTING.md`.

**Scanning.** `SELF-TEST.bat`, run on the PC with the scanner, replaces the RDP hop with a
direct connection to the tray agent and scans a real page through the real driver:

```
data source → session pipe → session agent → local pipe → tray agent → ScanHost → scanner
```

Everything except the transport is the production component on its real code path, and
`dsmprobe` drives all four TWAIN transfer mechanisms (native, memory, memory-file, file)
against real hardware, not just the one a given test application happens to use. It is also the
fastest way to split a fault in half: if the self-test passes, scanning works and the problem is
RDP redirection.

## Why two single files, and why the client refuses to run elevated

The suite ships as two self-contained executables, `RemoteBridge-Server.exe` and
`RemoteBridge-Client.exe`. Each carries its own payload (the native DLLs, both bitnesses of the
TWAIN data source or the RDP add-in, the 32-bit ScanHost, and the PrintBridge engine) embedded in
the file. There is nothing else to copy alongside them. This replaced a folder of roughly 200
files plus PowerShell installer scripts; one file that installs itself cannot end up with a
mismatched half, and a script can no longer be run against the wrong payload.

The server grew a setup window, and with it its size. It could have stayed small by keeping
`--install` as the only way in, but the person running it is an administrator standing at a
server they may not install software on often, and handing them a console switch to get the
install directory right is a worse trade than the extra disk.

**The client refuses to run elevated**, and says why: everything it installs belongs to one
user — the RDP add-in is registered under `HKCU`, the key it authenticates with is protected
by that user's own DPAPI key, and the tray application has to run as the person whose
scanner it is. An elevated install writes all of that into the administrator's account,
where the user it was meant for cannot see any of it, and it fails in the most confusing way
possible: by appearing to succeed.

**`--extract`** needs no administrator rights and installs nothing. It writes the files
carried inside the executable to a folder you choose, alongside a SHA-256 hash for each one.
It exists because "does this installer actually contain its payload" is otherwise
unanswerable from outside the file — a build assembled without the native components
produces an installer that looks identical and only fails at the last step, on someone
else's machine. `Build-All.ps1` runs `--extract` against both executables as its last step
and fails the build if either comes back empty.
