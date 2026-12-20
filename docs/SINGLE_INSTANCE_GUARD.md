# Single-instance guard (ThatsMyQuant.Bot)

At the very start of `QuantEngine.Worker/Program.cs` (before any port is bound, before any
exchange service is registered) the worker takes a named OS mutex:

    Global\ThatsMyQuant.Bot.<mode>     # <mode> = TMQ_MODE, lower-cased; "live" when unset

* Mutex held by another process -> one line on stderr and **exit code 79**
  (`SingleInstanceGuard.ExitCodeAlreadyRunning`). The exchange is never touched.
* Exit code 79 means "another instance is alive". It is not a crash: a launcher/watchdog must
  **not** relaunch because of it. (78 stays "configuration error".)
* The mutex is released when the process exits, including crashes (Windows abandons it; the next
  start treats an abandoned mutex as acquired).
* If Windows refuses to create the mutex at all, the guard fails *open* (the bot still starts)
  and prints a `[SINGLE-INSTANCE] WARNING` line.

Note: `Watchdog-PaperTrade.ps1` starts the launcher without waiting for it, so it never sees the
worker's exit code; it already only relaunches when no `ThatsMyQuant.Bot.exe` process exists.
