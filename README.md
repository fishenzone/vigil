# Vigil

Vigil is a small Windows dashboard for finding disk write spikes. Measure how much a build or a database test writes, see which processes issued writes, and catch short bursts while the window is in the tray.

![Vigil dashboard with example disk activity and hardware readings](docs/dashboard.png)

*Example data. [See the same session in dark mode](docs/dashboard-dark.png). Actual sensor availability depends on your hardware.*

## Run Vigil

On 64-bit Windows with .NET Framework 4.8, open PowerShell in the repository and run

```powershell
.\build.cmd test
.\bin\Vigil.exe
```

The build uses the Windows .NET Framework compiler and needs no package restore. Only **Vigil.exe** is needed after the build. Windows requests administrator access to trace disk events. Cancelling leaves the app closed.

Minimize to keep monitoring, click the tray icon to restore, or close to discard the session. Vigil keeps its history in RAM, writes no logs and has no network client, startup task or background service. Windows can page memory to disk. The app has no hard memory limit.

Vigil starts in the Windows app theme. Use the moon or sun for a session-only change. The glass effect uses a still background drawn inside Vigil and released in the tray. Turning off Windows transparency or enabling high contrast gives you solid panels. Use **Tab** to focus a control, then **Left** or **Right** to change the chart range or process view.

## Disk writes by process

The four process views rank completed [DiskIo write events](https://learn.microsoft.com/en-us/windows/win32/etw/diskio-typegroup1) across all physical disks. Each shows four rows. Reads, pipes and network transfers are excluded. Vigil records process names and IDs in RAM. It collects no destination paths or stacks and creates no trace file.

| View | Meaning |
|---|---|
| Live | Per-second rates from the latest batch, normally around six seconds. The footer includes all writers. |
| 15 min | Total bytes per process for completed two-second intervals starting within the last 900 seconds. |
| Session | Total bytes per process observed since launch, including writers that have exited. |
| Spikes | Largest writer totals in complete two-second intervals since launch, with local date and start time. A burst can span adjacent intervals. |

- Minimize to keep tracking. **Pause live** suspends process tracking only. **Start live** resumes it. A pause marks the session history partial. Closing the window discards the session.
- The process reader uses event timestamps, so slow tray refreshes preserve short spikes. It waits two seconds after each interval for Windows to deliver events. Later arrivals update Session and correct the original interval while its full 15-minute history entry is retained. Live shows delayed bytes separately. Spikes and 15 min exclude incomplete intervals at startup, pause and resume. The overall chart samples separately.
- **System** can include deferred writes from other applications, filesystem metadata and virtual disks such as WSL. The issuing process can differ from the original application. **Unattributed** includes missing, inaccessible, exited or reused thread IDs. **Partial** warns of missing events, a pause or a history limit. A process that exits before Windows delivers the event may remain unidentified. If the reader cannot start, the independent totals keep working.
- The overall current rate uses a shorter interval. Kernel buffering and different sampling boundaries mean it can differ from the process sum. Host writes and physical NAND wear also differ.
- The x64 reader decodes Windows DiskIo v3. It uses the [response duration](https://github.com/microsoft/perfview/blob/main/src/TraceEvent/Parsers/KernelTraceEventParser.cs) to check thread lifetime at issue time. It groups identified processes by PID and creation time. A wall-clock jump over one second restarts tracing and marks a gap.
- Pending data is capped at 64 two-second intervals and 1,024 thread entries plus unattributed activity. Session rankings retain 4,096 identities before grouping new ones under **Other writers**. Live, 15 min and Spikes retain their own rankings. The rolling view retains up to 32,768 process intervals and clears its partial warning as gaps expire. ETW uses separate Windows buffers. Overhead depends on disk request frequency.

### If the disk trace is already in use

The dashboard uses a single system-wide `Vigil-Disk` session. Check for an existing tray icon first. Closing normally releases the trace. After a forced exit, use `logman.exe query -ets` in elevated PowerShell. Only if you have confirmed the owning process has exited, stop its leftover session with `logman.exe stop "Vigil-Disk" -ets`, then click **Start live**. The test runner uses a separate `Vigil-Disk-Checks` session.

## Investigate a write spike

Select **Measure writes**, run the planned task, then **Stop measuring**. The footer retains bytes and elapsed time until the next measurement. For database tests, compare that window with existing database counters for transaction logs, temporary files and checkpoints, plus the test runner's restore and seed steps. Other applications and background flushes can contribute to the total.

- Session and measurement totals use raw Windows `\PhysicalDisk(_Total)\Disk Write Bytes/sec` deltas across all physical disks in decimal units. These count host traffic. They cannot measure NAND wear. Gaps over 65 seconds, missing counters, decreasing per-drive or aggregate counters and changes to disk instance names mark totals partial. Restart after drive swaps that might reuse an instance name.
- Hover over the chart for elapsed time, rate and bytes. Up to one hour stays in memory. The dial shows how close the last 15 minutes of writes are to 10 GB. Crossing that threshold in the tray triggers a notification using complete intervals only, with a 30-minute cooldown.
- Windows can group WSL and Docker writes under host processes. Compare with guest counters before attributing writes to a database.

## Hardware

The dashboard samples disk traffic every 2 seconds and processes and hardware about every 6 seconds. Tray mode samples every 15 seconds on AC or 30 seconds otherwise, keeping the disk event session active and skipping GPU performance counters, RAM and battery wattage. Disk 0 temperature refreshes about once a minute. A dash means unavailable or still collecting.

| Reading | Source and scope |
| --- | --- |
| CPU and GPU temperatures | Existing MECHREVO controller on board `CANGLONG Series-X8xR55xP-B2`, BIOS `N.1.49MRO58`, EC 1.55 only. The driver requires a write-capable handle for its read command. Only the two temperature bytes are requested. No controller writes, driver installation or fan control. Firmware readings can lag, especially for an idle GPU. |
| CPU and GPU usage | Windows CPU time and busiest GPU engine across all adapters. GPU usage can refer to a different adapter than the controller temperature. |
| RAM and VRAM | Physical RAM in use and total dedicated GPU memory used across Windows adapters, in GiB. |
| Disk 0 | Windows storage temperature descriptor, composite sensor and device warning level if available. |
| Battery | Windows battery estimate and signed battery power. Negative means discharge. AC with 0 W can indicate paused charging. This excludes power supplied directly to the system. |

**High** marks a current reading of at least 90°C on the CPU, 85°C on the GPU or the reported warning temperature on Disk 0. **Sustained heat** requires a run of high readings. The independent toggle controls tray notifications. CPU prompts at 95°C for 60 seconds or 90°C for 120 seconds below 20% CPU usage. GPU prompts at 85°C for 120 seconds. Disk 0 uses its reported warning temperature over 120 seconds of fresh observations. These are reminders with a 30-minute cooldown per sensor. Missing samples interrupt a streak. Windows can suppress notifications.

## Development

From this directory in Windows PowerShell, run `.\build.cmd test` to compile into `bin` and check logic and live Windows counters. Use `.\build.cmd` to build only. Close any existing **bin** copy first. The standard tests run as the caller. Use elevated PowerShell to include live ETW checks. No package restore.

| Optional check | Effect |
| --- | --- |
| `.\build.cmd design` | Renders the dashboard with synthetic readings to `bin\light.png` and `bin\dark.png`. Starts no monitoring or trace. |
| `.\bin\Checks.exe disk` (elevated) | Writes a 256 KiB local temporary file with write-through, verifies disk attribution to the test process and deletes the file on close. |
| `.\bin\Checks.exe preview` | Tests a stalled battery source, saves the app window with process names to `bin\preview.png`, checks measurement, chart ranges, tray sampling and restore (including a temporary 256 KiB write when elevated), then exits. |
| `.\bin\Checks.exe bench` (elevated) | Starts a separate app process, warms up for 9 seconds, measures 40 seconds open and 96 seconds in the tray, then exits. Run this test from elevated PowerShell so the child can launch with its required privileges. Leave it untouched. |
| `.\bin\Checks.exe audit` (elevated) | Checks attribution across three independent trace starts, then runs preview and bench. Uses 1 MiB of temporary test data in total. Close other copies of Vigil first. |

CPU is process time divided by wall time and logical processor count. The benchmark reports working set, private bytes, peak working set since launch and process write I/O. It checks Windows trace buffers, event loss and cleanup separately. It cannot measure whole-laptop energy use.
