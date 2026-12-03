# Cinebench-R23-Automatic

Automatic Running Cinebench R23 benchmarks easier.

A small Windows desktop app (C#, .NET 10, WPF) that runs Cinebench R23 CPU benchmarks over and over, notices when each run ends, saves a screenshot of the score, and writes the results and session statistics to CSV. While Cinebench renders, the app does almost nothing, so it doesn't drag the scores down.

> Status: not production ready. The automation logic, window capture, OCR and the CPU-based completion detector have unit tests and were tried against real processes. On Cinebench R23.200, the UI Automation tree and a window capture have also been checked. A full benchmark session has not been run yet, so work through the [validation checklist](#validation-checklist) before you trust the numbers.

## Features

- Finds Cinebench through the path you set, a running instance, or a few common folders.
- Runs the CPU Multi Core or Single Core test, 10 times by default.
- After the Multi Core runs, it can cool down and run Single Core on its own (1 run by default, 0 turns it off). One click on Start gives you 10 Multi Core runs and 1 Single Core run.
- Two launch modes. GUI mode (the default) presses Start in the Cinebench window and screenshots the result. Command-line mode starts Cinebench once per run with Maxon's test flag and reads the score from its console output.
- Decides that a run has finished by watching how much CPU time the Cinebench process uses, read once every 2 seconds. It doesn't poll the screen or wait a fixed time.
- When a result is unclear, it stops and asks you whether the run completed, or whether to retry, skip, or stop.
- Recovers from problems: it notices a crash, restarts Cinebench, retries a set number of times, and has timeouts for starting and for the whole run.
- Saves its progress after every run. After a crash or a reboot, Start offers to pick up where it left off.
- Never overwrites a screenshot. A fresh folder gets `Run_01.png` to `Run_10.png`, and later sessions keep counting.
- Can read the score from each screenshot with the OCR engine that ships with Windows, so there's nothing to install. OCR runs only after the capture, you can correct its result by hand, and it never holds up a run.
- Writes `results.csv` (one row per run) and `summary.csv` (one row per session) with the average, highest, lowest, deviation (points and percent), standard deviation, and coefficient of variation.
- Has Start, Pause, Resume and Stop, live progress, a log panel, and a `session.log` file.
- Leaves Cinebench's preferences and the Windows power settings alone.

## How it works

### What we know about controlling Cinebench R23

| Question | Finding | What the app does |
|---|---|---|
| UI Automation | Checked on R23.200: the window (class `C4DR_WINA_0_0`) exposes only its title bar buttons (Minimize, Restore, Close). Cinema 4D draws the benchmark UI with its own toolkit, which UI Automation can't see. | Presses Start with a click at a position you save once. UI Automation is off by default; you can turn it on under Advanced for other builds. |
| Window title | Stays the same while rendering. | Isn't used to detect the end of a run. |
| Command line | Maxon documents `g_CinebenchCpuXTest=true` (Multi), `g_CinebenchCpu1Test=true` (Single), `g_CinebenchMinimumTestDuration=N`, and the `start "parentconsole" /b /wait` wrapper for console output. Users report that Cinebench prints the score and quits when the test ends. | In command-line mode, the run ends when the process exits and the score comes from the console text. There's no window left to screenshot. |
| Default run length | R23 repeats the scene for at least 10 minutes by default. You can change this in Cinebench's preferences. | Short CPU dips between passes don't count as the end of a run. The idle confirm time covers them, and the run timeout is 45 minutes by default. |

### How a GUI-mode run ends

1. Before pressing Start, the app waits until Cinebench has been quiet for 3 seconds. In R23 the Start button turns into Stop during a render, so the app never clicks while Cinebench is busy.
2. It presses Start through UI Automation if that's available, otherwise with a click at the saved position (`SendInput`, or `PostMessage` if you choose it). If another window covers that spot, it doesn't click.
3. The render counts as started once Cinebench uses enough CPU: half of the logical processors for Multi Core, 0.7 of a core for Single Core. If that doesn't happen before the start timeout, the app tries once more and then asks you.
4. The render counts as finished once usage stays under 0.25 of a core for the idle confirm time (10 seconds) and the run was busy for at least the minimum busy time (20 seconds). A shorter render, for example after someone pressed Stop in Cinebench, is marked uncertain and handed to you.
5. After a 1.5-second pause so Cinebench can draw the score, the app captures the window with PrintWindow. If that image comes back blank, it copies the screen area instead.
6. OCR (if enabled), the CSV and the summary are written during the cool-down, before the next run starts.

In a test, watching a busy process cost the detector 140 to 250 ms of CPU over 36 seconds, under 1% of one core. That figure includes .NET start-up and console output from the test harness.

### Keeping out of the benchmark's way

- During a render, the only repeating work is one `GetProcessTimes` call per sample. There's no screen capture, OCR or UI Automation while Cinebench renders.
- The app can lower its own priority to below normal during a session. It never touches Cinebench's priority.
- Apart from the session loop, there are no background threads, and the UI updates once per sample.
- A 30-second cool-down between runs (by default) keeps temperatures more even from run to run. It plays no part in deciding when a run has ended.

## Requirements

- Windows 10 version 2004 (build 19041) or later, or Windows 11, on x64.
- Cinebench R23, either the portable zip from Maxon or the Microsoft Store version (see the limitations below).
- The .NET 10 SDK if you run from source. The self-contained exe needs nothing else.
- For OCR, an installed Windows language with OCR support. English, which most systems have, works.

## Installation

Standalone exe (recommended):

1. Build it once (see [Publishing a standalone executable](#publishing-a-standalone-executable)), or download `CinebenchAutomation.exe` from a release.
2. Copy it to any folder, for example `C:\Tools\CinebenchAutomation\`. It needs no installer and no admin rights.
3. Run it with the same rights as Cinebench. Windows blocks input from a normal program to one running as administrator, so if Cinebench runs as admin, this app has to as well.

From source:

```powershell
git clone <repo> ; cd R23
dotnet run --project src/CinebenchAutomation.App -c Release
```

## First-time setup

1. Enter a device name. The app uses it as the results folder name, with characters Windows doesn't allow in file names replaced by `_`.
2. Point the app at `Cinebench.exe` with the detect or browse button. GUI mode can also use a copy of Cinebench that's already open.
3. Pick Multi Core or Single Core and the number of runs (10 by default). With Multi Core selected, `+ Single` sets how many Single Core runs follow automatically (1 by default, 0 for none).
4. Save the Start button positions (required for R23 in GUI mode). Open Cinebench R23, then for each test you plan to run:
   - click Set next to Multi Core (or Single Core) under Start buttons,
   - within 5 seconds, rest the mouse on Cinebench's Start button for that test and keep it still.

   The position is stored relative to the Cinebench window, so moving the window is fine. If you resize it or change the display scaling, set the positions again. Save both positions if you use the Single Core follow-up, or the app will stop and ask before that run.
5. Optional: under Advanced, Inspect UI tree saves what your Cinebench build shows to UI Automation in a `uia_tree_*.txt` file. If it lists two `Start` buttons with an `Invoke` pattern, you can turn on Try UI Automation first and skip saving positions. Keep the file as a record of how your build behaves.
6. Set Cinebench's own preferences, such as Minimum Test Duration, in Cinebench. The app never changes them. With R23's default of 10 minutes, each Multi Core run takes about 10 minutes.

Settings are saved in `%LocalAppData%\CinebenchAutomation\settings.json`.

## Running a session

1. Close other heavy programs. Keep the Cinebench window visible and don't minimize it while runs are going.
2. Click Start. If this device and test have an unfinished session, the app asks whether to resume it.
3. The main panel shows the current run, the test, the phase (rendering, cool-down and so on), the elapsed time and Cinebench's CPU use. The progress bar counts the Multi Core runs and the Single Core follow-up together. After the last Multi Core run, the phase changes to "Cool-down before Single Core" and the test to "Single Core · auto".

   The follow-up is saved as a session of its own (`<session id>-SC`) with separate statistics. If the app stops during the follow-up, Start offers to resume it whichever test is selected.
4. Pause takes effect after the current run, because a render can't be paused. Resume carries on. Stop ends the session: a run in progress is recorded as Aborted, and Cinebench keeps rendering until you stop it in Cinebench.
5. If an amber "needs your check" banner appears, the app is waiting for you. Look at Cinebench and choose:
   - Completed, if the run finished with a valid score. The app captures it and marks it `ConfirmedManually`.
   - Retry, Skip (recorded as `Skipped` and left out of the statistics), or Stop.
6. To fix a score, double-click it in the results table. The CSV, the summary and the statistics update, and the score source changes to `Manual`.

With `SendInput` clicks, keep your hands off the mouse when the app is about to press Start.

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

`results.csv` has these columns: `DeviceName, Mode, Iteration, Score, ScreenshotFile, Timestamp, Status, ScoreSource, DurationSeconds, SessionId, Notes`

- `Status` is `Completed`, `ConfirmedManually`, `Failed`, `Skipped` or `Aborted`. Only `Completed` and `ConfirmedManually` runs with a score count toward the statistics.
- `ScoreSource` is `Ocr`, `Console`, `Manual`, or `None` when there's no score yet and you need to type it in.

`summary.csv` has these columns: `SessionId, DeviceName, Mode, Started, Finished, RunsTotal, RunsValid, Average, Highest, Lowest, Deviation, DeviationPercent, StdDev, CoVPercent`

Deviation is the highest score minus the lowest, and DeviationPercent is that difference divided by the average. StdDev is the sample standard deviation (n − 1), and CoV is StdDev divided by the average.

[docs/example_results.csv](docs/example_results.csv) and [docs/example_summary.csv](docs/example_summary.csv) show the format with made-up values, not real measurements.

## Configuration reference

| Setting | Default | Notes |
|---|---|---|
| Iterations | 10 | 1 to 1000 |
| + Single | 1 | Single Core runs after a Multi Core session (0 = off). Ignored when Single Core is selected. |
| Cool-down | 30 s | Between runs. OCR and report writing happen during it. |
| Launch mode | Gui | `CommandLine`: score from console, no screenshot |
| CPU sample interval | 2 s | One `GetProcessTimes` call per sample |
| Start timeout | 60 s | Time allowed for rendering to begin after Start |
| Run timeout | 45 min | Per run. Raise it if you set a longer minimum test duration in Cinebench. |
| Minimum busy time | 20 s | Shorter renders are treated as uncertain |
| Idle confirm time | 10 s | Must be longer than R23's gaps between passes |
| Multi busy fraction | 0.5 | Share of logical CPUs that counts as rendering |
| Single busy cores | 0.7 | Logical cores' worth of CPU that counts as rendering |
| Idle below | 0.25 cores | |
| Auto retries | 1 | For start timeouts and crashes, before asking you |
| Click method | SendInput | `PostMessage` doesn't move the cursor, but not every program accepts it |
| Try UI Automation first | off | R23.200 exposes no buttons to UI Automation |
| CLI min duration | empty | Passed as `g_CinebenchMinimumTestDuration` for that run only, and only if set |
| Capture method | Auto | `PrintWindow`, falling back to a screen copy if the image is blank |
| Settle delay | 1500 ms | After the run ends, before the capture |
| OCR | off | Windows built-in OCR |
| Lower own priority | on | Only this app's process |

## Building from source

```powershell
dotnet build CinebenchAutomation.sln -c Release
dotnet test  tests/CinebenchAutomation.Tests
```

You can also open `CinebenchAutomation.sln` in Visual Studio 2022 (17.14 or later) or 2026 with the .NET 10 SDK installed.

## Publishing a standalone executable

A self-contained single file runs without .NET installed on the test machine (about 68 MB):

```powershell
dotnet publish src/CinebenchAutomation.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish/win-x64
```

A framework-dependent single file needs the .NET 10 Desktop Runtime (about 25 MB):

```powershell
dotnet publish src/CinebenchAutomation.App -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish/win-x64-fdd
```

For ARM64 Windows, use `-r win-arm64`. Either command writes `publish\<folder>\CinebenchAutomation.exe`.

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

At runtime the app needs only .NET 10 and the Windows SDK projection, which comes with the `net10.0-windows10.0.19041.0` target and gives access to OCR. The tests use xUnit.

The controller raises its events on worker threads, and the view model passes them to the UI thread. The controller doesn't know about any WPF window, so a console program or a test can drive it.

## Known limitations

- No full benchmark session has been run on real Cinebench R23 yet. The thresholds for busy CPU, idle CPU and the gaps between passes come from how R23 behaves in general, not from measurements on your hardware. Use the checklist below.
- GUI mode needs the saved Start positions, unless your R23 build exposes its buttons to UI Automation. The positions stop matching if you resize the Cinebench window or change the display scaling.
- `SendInput` clicks move the real mouse, and the Cinebench window has to be visible with nothing on top of it. A locked screen or a UAC prompt blocks the click; the run then times out and the app asks you.
- An app running without admin rights can't send input to a Cinebench running as admin.
- Command-line mode can't screenshot the score because Cinebench quits when the test ends. Whether the score shows up in the captured console output depends on the build. If it doesn't, the app asks you and you can type it in.
- The Microsoft Store version is detected while it runs, but its executable sits in the protected `WindowsApps` folder. Use the portable zip for command-line mode.
- Other programs using the CPU don't confuse the detector, which only measures Cinebench's own CPU time, but they do lower your scores.
- OCR accuracy depends on the window size and display scaling. Reads the app isn't sure about are flagged in the Notes column. Check the scores before you publish them.
- Pause can't interrupt a render. It takes effect between runs.

## Validation checklist

Do this once for each Cinebench build and type of machine, and keep the log and screenshots.

1. With Cinebench open, use Inspect UI tree and keep the `uia_tree_*.txt` file. Check in `session.log` whether Start was pressed through UI Automation or a click (`start trigger via uia|sendinput|postmessage`).
2. Run 3 Multi Core iterations with Cinebench's default preferences.
   - In `session.log`, each run should show `detector → Completed` with a render time close to Cinebench's own duration (about 10 minutes by default).
   - Every `Run_NN.png` should show the final score, with no capture taken in the middle of a render.
   - The recorded or OCR scores should match the screenshots.
3. After the Multi Core runs, Cinebench should start the Single Core test, the app should show about 1 core of CPU use, and `SingleCore_Run_01.png` should show the Single Core score.
4. During a run, close Cinebench once and press Stop in Cinebench once. Closing it should count as a crash and trigger an automatic retry. Pressing Stop should be marked uncertain and ask you.
5. Close the app in the middle of a session, open it again and press Start. It should resume at the right run.
6. Compare the mean and CoV of 5 runs you start by hand with 5 automated runs. They should differ by no more than normal run-to-run variation.
7. If runs finish early because the gaps between passes on your system are longer than the idle confirm time (the log shows this), raise Idle confirm time.

## Troubleshooting

| Symptom | Fix |
|---|---|
| "No calibrated Start-button position" | Save the Start position for the selected test, or check with Inspect UI tree whether UI Automation works. |
| "Point … is covered by another window" | Bring Cinebench to the front and make sure no dialog, such as an update prompt, covers it. |
| Start timeout on every run | The click missed. Save the position again, try `PostMessage`, and check that both programs run with the same rights. |
| Runs end early, between passes | Raise Idle confirm time, for example to 20 s. |
| Black or blank screenshots | Set the capture method to `ScreenCopy` and keep Cinebench in front. |
| OCR not available | Install an English language pack (Settings > Time & language > Language). |
| Unexpected error dialog | See `%LocalAppData%\CinebenchAutomation\crash.log` and `session.log`. Progress is saved, so press Start to resume. |

## License

GNU General Public License v3.0. See [LICENSE](LICENSE).
