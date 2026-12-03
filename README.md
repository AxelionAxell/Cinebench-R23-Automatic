# Cinebench-R23-Automatic

Automatic Running Cinebench R23 benchmarks easier.

A lightweight Windows desktop app (C# / .NET 10 / WPF) that runs repeated Cinebench R23 CPU benchmarks
(Multi Core or Single Core), detects when each run finishes, captures a screenshot of the result,
records scores in CSV and calculates session statistics. It is built to stay out of the benchmark's way.

> **Status: not production-ready.** The automation logic, Win32 capture, OCR pipeline and CPU-based
> completion detector are unit-tested and were smoke-tested against real processes. **They have not yet
> been run against a real Cinebench R23 session** (Cinebench was not installed on the development machine).
> See [Validation checklist](#validation-checklist-before-relying-on-results) before trusting results.

---

## Contents

- [Features](#features)
- [How it works](#how-it-works)
- [Requirements](#requirements)
- [Installation](#installation)
- [First-time setup](#first-time-setup)
- [Running a session](#running-a-session)
- [Output](#output)
- [Configuration reference](#configuration-reference)
- [Building from source](#building-from-source)
- [Publishing a standalone executable](#publishing-a-standalone-executable)
- [Architecture](#architecture)
- [Known limitations](#known-limitations)
- [Validation checklist](#validation-checklist-before-relying-on-results)
- [Troubleshooting](#troubleshooting)

---

## Features

- Detects a Cinebench install (configured path, running process, common folders) and a running instance.
- CPU **Multi Core** and **Single Core** tests, with configurable iterations (default 10).
- **Automatic Single Core follow-up:** when the Multi Core iterations finish, the tool cools down and runs Single Core automatically (default **1** run, configurable, 0 = off). One press of Start covers 10× Multi Core + 1× Single Core.
- Two launch modes:
  - **GUI** (default): presses *Start* in the Cinebench window, detects completion, then screenshots the window with the score.
  - **Command line**: relaunches Cinebench per run with Maxon's documented test flag. The score comes from console output.
- Completion detection from the Cinebench process's **own CPU time** (one syscall every 2 s). It uses no image polling and no fixed sleeps.
- Uncertain outcomes pause the automation and ask you: **Completed / Retry / Skip / Stop**.
- Automatic recovery: crash detection, relaunch, configurable automatic retries, start and run timeouts.
- **Resumable sessions**: a checkpoint is written atomically after every run. After a crash or reboot, *Start* offers to resume.
- Screenshots are never overwritten. They are named `Run_01.png … Run_10.png` in a fresh folder, and numbering continues for later sessions.
- Optional OCR using the OCR engine built into Windows (no install). It runs only after capture, the result can be corrected by hand, and it never blocks a run.
- `results.csv` (per run) and `summary.csv` (per session): average, highest, lowest, deviation (range and %), standard deviation, and coefficient of variation.
- Start / Pause / Resume / Stop, live progress, a log panel, and `session.log` on disk.
- Never changes Cinebench preferences or Windows power settings.

## How it works

### What was found about controlling Cinebench R23

| Question | Finding | Consequence |
|---|---|---|
| UI Automation | **Verified on R23.200:** the window (class `C4DR_WINA_0_0`) exposes only its title bar (Minimize / Restore / Close). The benchmark UI is drawn by Cinema 4D's own toolkit and is invisible to UIA. | A calibrated click presses Start. UIA is off by default (Advanced → *Try UI Automation first*, for other builds). |
| Window title | Does not indicate rendering state. | Not used for completion. |
| Command line | Maxon documents `g_CinebenchCpuXTest=true` (Multi), `g_CinebenchCpu1Test=true` (Single), `g_CinebenchMinimumTestDuration=N`, and the `start "parentconsole" /b /wait` wrapper for console output. Reports say Cinebench **quits after the test** and prints the score to the console. | Command-line mode uses process exit for completion and console text for the score, but **cannot screenshot the score**. |
| Default run length | R23 repeats the scene for a **10-minute minimum** by default (configurable in Cinebench preferences). | Short CPU dips between passes must not count as "finished". The idle confirm window handles this, and the run timeout defaults to 45 min. |

### Completion detection (GUI mode)

1. **Idle gate:** before pressing Start, Cinebench must be quiet for 3 s. In R23 the Start button turns into Stop while rendering, so the tool never clicks while Cinebench is busy.
2. **Start trigger:** UI Automation `Invoke` if available, otherwise a calibrated click (`SendInput`, or optionally `PostMessage`). The click is refused if another window covers the point.
3. **Rendering detected:** the process uses ≥ *busy threshold* (Multi: 50 % of logical CPUs; Single: 0.7 cores). If this doesn't happen within the start timeout, the run is retried once, then you are asked.
4. **Finished:** usage stays below 0.25 cores for the *idle confirm* time (10 s), and the run was busy for at least the *minimum busy* time (20 s). A short render (for example, someone pressed Stop in Cinebench) is reported as **ambiguous** and goes to you.
5. **Capture:** a 1.5 s settle delay so the score is painted, then a PrintWindow capture (screen copy if PrintWindow returns a blank image).
6. **Post-processing:** OCR (if enabled), CSV and summary are written during the cool-down, before the next run.

Measured overhead of the detector watching a busy process: **~140–250 ms CPU over 36 s** (< 1 % of one core),
including .NET JIT and console output in the test harness.

### Benchmark-interference safeguards

- The only periodic work during a render is one `GetProcessTimes` call per sample interval. There is no screen capture, OCR or UIA access while rendering.
- The tool's own process runs at *BelowNormal* priority during sessions (optional). Cinebench's priority is never touched.
- There are no background threads beyond the async session loop, and UI updates happen once per sample.
- A cool-down between runs (default 30 s) for thermal consistency. This is not used for completion detection.

## Requirements

- Windows 10 version 2004 (build 19041) or later, or Windows 11. x64.
- Cinebench R23 (portable zip from Maxon, or the Microsoft Store version; see limitations).
- For running from source: .NET 10 SDK. For the self-contained exe: nothing else.
- OCR (optional): an installed Windows language with OCR support. English is included on most systems.

## Installation

**Option A: standalone exe (recommended)**

1. Build it once (see [Publishing](#publishing-a-standalone-executable)) or take `CinebenchAutomation.exe` from a release.
2. Copy it anywhere (for example `C:\Tools\CinebenchAutomation\`). No installer and no admin rights are needed.
3. Run it at the **same privilege level as Cinebench**. Windows blocks input from a normal process to an elevated window, so if Cinebench runs as admin, this tool must too.

**Option B: from source**

```powershell
git clone <repo> ; cd R23
dotnet run --project src/CinebenchAutomation.App -c Release
```

## First-time setup

1. **Device name:** used for the results folder name (invalid filename characters become `_`).
2. **Cinebench path:** click *Detect* or *Browse…* to `Cinebench.exe`. GUI mode can also use an already-running instance.
3. **Test and iterations:** Multi Core or Single Core; default 10. With Multi Core selected, **Then Single Core** sets how many Single Core runs follow automatically (default 1; set 0 to turn it off). Calibrate **both** Start buttons if UI Automation isn't available, or the tool will stop and ask before the Single Core run.
4. **Calibrate (GUI mode, required for R23):** start Cinebench R23, then for each test you will use:
   - click *Calibrate* next to *Multi Core Start* (or *Single Core Start*),
   - within 5 s, hover the mouse over Cinebench's **Start** button for that test and hold still.
   - The point is stored relative to the Cinebench window, so you can move the window, but **don't resize it or change display scaling** afterwards (re-calibrate if you do).
5. **Optional: Inspect UI Automation tree…** writes what your Cinebench build exposes to `uia_tree_*.txt`. If it lists two `Start` buttons with an `Invoke` pattern, no calibration is needed. Please keep this file: it is the evidence for how this build behaves.
6. **Cinebench preferences:** set them yourself in Cinebench (for example the *Minimum Test Duration*). The tool never changes them. With the R23 default (10 min), one Multi Core run takes about 10 min.

Settings are saved to `%LocalAppData%\CinebenchAutomation\settings.json`.

## Running a session

1. Close other heavy applications. Keep the Cinebench window visible and not minimized during runs.
2. Click **Start**. If an unfinished session for this device and test exists, you are asked whether to resume it.
3. Watch *Current iteration* and the current test, *Overall progress* (it covers the Multi Core runs plus the Single Core follow-up), the phase (Rendering, Cool-down…) and Cinebench's CPU use.
   After the last Multi Core run, the phase shows *Cool-down before Single Core* and the test changes to *Single Core (automatic follow-up)*.
   The follow-up is recorded as its own session (`<session id>-SC`) with its own statistics. If the tool stops during the follow-up, *Start* offers to resume it whichever test is selected.
4. **Pause** takes effect after the current run (a render cannot be paused). **Resume** continues.
   **Stop** ends the session. A run in progress is recorded as *Aborted*, and Cinebench itself keeps rendering (stop it in Cinebench if needed).
5. If a yellow **Manual confirmation** banner appears, the automation is paused. Look at Cinebench and choose:
   - *Completed: capture it*: the run did finish with a valid score; it is captured and marked `ConfirmedManually`.
   - *Retry run*, *Skip run* (recorded as `Skipped`, excluded from stats), or *Stop session*.
6. To correct a score, double-click it in the Results grid. The CSV, summary and statistics update, and the source becomes `Manual`.

Don't use the mouse while the tool is about to press Start, if you use `SendInput` clicks.

## Output

```
<Output folder>\                      default: Documents\Benchmark_Results
└── <Device_Name>\
    ├── Run_01.png … Run_10.png        Multi Core runs: Cinebench window with final score (GUI mode)
    ├── SingleCore_Run_01.png          automatic Single Core follow-up run(s)
    ├── results.csv                    one row per run (all sessions, Mode column tells Multi/Single apart)
    ├── summary.csv                    one row per session with statistics (Multi and Single are separate rows)
    ├── session.log                    detailed log (appends across sessions)
    ├── session.json                   recovery checkpoint
    ├── CLI_<session>_Run_NN.txt       console output (command-line mode only)
    └── uia_tree_*.txt                 UI Automation dumps (when you use the inspector)
```

**results.csv** columns: `DeviceName, Mode, Iteration, Score, ScreenshotFile, Timestamp, Status, ScoreSource, DurationSeconds, SessionId, Notes`

- `Status`: `Completed`, `ConfirmedManually`, `Failed`, `Skipped`, `Aborted`. Only *Completed* and *ConfirmedManually* runs that have a score count toward statistics.
- `ScoreSource`: `Ocr`, `Console`, `Manual`, or `None` (no score yet; enter it by hand).

**summary.csv** columns: `SessionId, DeviceName, Mode, Started, Finished, RunsTotal, RunsValid, Average, Highest, Lowest, Deviation, DeviationPercent, StdDev, CoVPercent`

- *Deviation* = highest − lowest; *DeviationPercent* = deviation / average; *StdDev* = sample standard deviation (n−1); *CoV* = StdDev / average.

Examples: [docs/example_results.csv](docs/example_results.csv), [docs/example_summary.csv](docs/example_summary.csv) (illustrative values, not real measurements).

## Configuration reference

| Setting | Default | Notes |
|---|---|---|
| Iterations | 10 | 1–1000 |
| Then Single Core | 1 | Single Core runs after a Multi Core session (0 = off). Ignored when Single Core is selected. |
| Cool-down | 30 s | Between runs. OCR and report writing happen during it. |
| Launch mode | Gui | `CommandLine`: score from console, no screenshot |
| CPU sample interval | 2 s | One `GetProcessTimes` call per sample |
| Start timeout | 60 s | Time allowed for rendering to begin after Start |
| Run timeout | 45 min | Per run. Raise it if you set a longer minimum test duration in Cinebench. |
| Minimum busy time | 20 s | Shorter renders are treated as ambiguous |
| Idle confirm time | 10 s | Must be longer than R23's gaps between passes |
| Multi busy fraction | 0.5 | Fraction of logical CPUs that counts as "rendering" |
| Single busy cores | 0.7 | Logical cores' worth of CPU that counts as "rendering" |
| Idle below | 0.25 cores | |
| Auto retries | 1 | For start timeouts and crashes, before asking you |
| Click method | SendInput | `PostMessage` doesn't move the cursor, but not every toolkit accepts it |
| Try UI Automation first | off | R23.200 exposes no buttons to UIA |
| CLI min duration | empty | Passed as `g_CinebenchMinimumTestDuration` for that invocation only, and only if set |
| Capture method | Auto | `PrintWindow`, falling back to screen copy if the image is blank |
| Settle delay | 1500 ms | After completion, before capture |
| OCR | off | Windows built-in OCR |
| Lower own priority | on | Only this tool's process |

## Building from source

```powershell
dotnet build CinebenchAutomation.sln -c Release
dotnet test  tests/CinebenchAutomation.Tests
```

Open `CinebenchAutomation.sln` in Visual Studio 2022 (17.14+) or 2026 with the .NET 10 SDK installed.

## Publishing a standalone executable

Self-contained single file (no .NET install needed on the test machine, ~68 MB):

```powershell
dotnet publish src/CinebenchAutomation.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish/win-x64
```

Framework-dependent single file (needs the .NET 10 Desktop Runtime, ~25 MB):

```powershell
dotnet publish src/CinebenchAutomation.App -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish/win-x64-fdd
```

For ARM64 Windows, use `-r win-arm64`. The output is `publish\<folder>\CinebenchAutomation.exe`.

## Architecture

```
CinebenchAutomation.sln
├── src/CinebenchAutomation.Core        no UI. All automation logic.
│   ├── BenchmarkController             session loop, retries, pause/resume/stop, manual confirmation
│   ├── Services/
│   │   ├── CinebenchDetector           find install / running instance, launch GUI
│   │   ├── CinebenchInteraction        press Start (UIA → calibrated click), UIA tree dump
│   │   ├── BenchmarkCompletionDetector CPU-time state machine (clock and sampler injectable)
│   │   ├── CommandLineRunner           CLI mode: start "parentconsole" /b /wait …
│   │   ├── ScreenshotService           PrintWindow / BitBlt → PNG (no System.Drawing)
│   │   ├── OcrService + ScoreParser    optional Windows.Media.Ocr; pure parsing/validation
│   │   ├── ResultManager               folder layout, results.csv, session.json, screenshot naming
│   │   ├── ReportGenerator             statistics, summary.csv
│   │   ├── LoggingService              session.log + UI feed
│   │   └── WindowHelper / NativeMethods Win32 interop
│   └── Models/                         settings, run result, session state, statistics
├── src/CinebenchAutomation.App         WPF, MVVM (MainViewModel), no MVVM framework
└── tests/CinebenchAutomation.Tests     xUnit: detector simulations, parsing, stats, CSV, recovery
```

**Dependencies:** none at runtime beyond .NET 10 and the Windows SDK projection, which the
`net10.0-windows10.0.19041.0` target provides for OCR. The tests use xUnit.

The controller raises events on worker threads, and the view model marshals them to the UI thread. The
controller has no reference to WPF windows, so it can be driven from a console or a test harness.

## Known limitations

- **Not yet validated on real Cinebench R23.** Thresholds (busy fraction, idle level, pass-gap length) come from how R23 behaves in general, not from measurements on your hardware. Use the checklist below.
- **GUI clicking needs calibration** unless your R23 build exposes UIA buttons. Calibration breaks if the Cinebench window is resized or the display scaling changes.
- **SendInput clicks move the real mouse** and need the Cinebench window to be visible and unobstructed. A locked workstation, or a UAC or other secure-desktop prompt, will block input. The run then times out and asks you.
- **Elevation:** a non-elevated tool cannot send input to an elevated Cinebench.
- **Command-line mode cannot screenshot the score**, because Cinebench quits when the test ends. Whether the score reaches the redirected console depends on the build. If it doesn't, you are asked and can type the score.
- **Microsoft Store version:** detected if it is running, but its executable lives in a protected `WindowsApps` folder. For command-line mode, use the portable zip.
- **Background CPU load** from other processes doesn't affect detection (only Cinebench's own CPU time is measured), but it does affect your scores.
- **OCR** accuracy depends on the window size and scaling. Low-confidence reads are flagged in *Notes*. Always review scores before publishing them.
- **Pause** cannot interrupt a render. It takes effect between runs.

## Validation checklist (before relying on results)

Run this once per Cinebench build and machine class, and keep the log and screenshots:

1. *Inspect UI Automation tree…* with Cinebench open, and keep the `uia_tree_*.txt`. Note whether UIA or calibration is used (`session.log` says `start trigger via uia|sendinput|postmessage`).
2. Run **3 iterations of Multi Core** with default Cinebench preferences:
   - In `session.log`, each run should show `detector → Completed` with a render time close to Cinebench's own duration (~10 min by default).
   - Check that every `Run_NN.png` shows the final score, and that no capture happened mid-render.
   - Compare the recorded or OCR scores with the screenshots.
3. Check the **automatic Single Core follow-up** after the Multi Core runs: Cinebench should switch to the Single Core test, show ≈ 1 core of CPU in the tool, and produce `SingleCore_Run_01.png` with the Single Core score.
4. **Robustness:** during a run, (a) close Cinebench, and (b) press Stop in Cinebench. Expected: (a) *crashed → auto retry*; (b) *ambiguous → manual confirmation*.
5. **Recovery:** close the tool mid-session, restart it, press Start, and confirm that it resumes at the right run.
6. **Interference:** compare the mean and CoV of 5 runs started manually with 5 automated runs. They should be within normal run-to-run variance.
7. If the pass gaps on your system are longer than the idle confirm time (look for runs that finish early in the log), raise *Idle confirm time*.

## Troubleshooting

| Symptom | Fix |
|---|---|
| "No calibrated Start-button position" | Calibrate for the selected test, or check whether UIA works with the inspector. |
| "Point … is covered by another window" | Bring Cinebench to the front. Make sure no dialog (for example an update prompt) covers it. |
| Start timeout every run | The click missed: re-calibrate. Try `PostMessage`. Check elevation. |
| Runs finish early, between passes | Increase *Idle confirm time* (for example to 20 s). |
| Black or blank screenshots | Set the capture method to `ScreenCopy` and keep Cinebench in front. |
| OCR not available | Install an English language pack (Settings → Time & language → Language). |
| Unexpected error dialog | See `%LocalAppData%\CinebenchAutomation\crash.log` and `session.log`. Progress is saved; press Start to resume. |

## License

GNU General Public License v3.0. See [LICENSE](LICENSE).
