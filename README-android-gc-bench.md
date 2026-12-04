# Android replay GC benchmark (`android-gc-bench` branch)

This branch adds an unattended replay benchmark to the Android app. It is driven by the harness in
https://github.com/BrzVlad/benchmarks (`android/gnollhack`), which builds the APK, pushes a replay, launches the app,
collects a `dotnet-trace` GC trace and logcat, and analyzes them.

Code:

- `win/win32/xpl/GnollHackM/Platforms/Android/GHAutoBenchmark.cs`: the benchmark,
- `win/win32/xpl/GnollHackM/Platforms/Android/MainActivity.cs`: starts it when the launch intent asks for it,
- `win/win32/xpl/GnollHackX/GnollHackX/Pages/Game/GamePage.xaml.cs`: map paint hook for frame sampling.

Without the `run-replay-benchmark` extra the app behaves as usual.

## Launch

```sh
adb push replay-*.gnhrec.gz rpcont-*.gnhrec.gz /sdcard/Android/data/<package>/files/bench/
adb shell chmod -R a+rwX /sdcard/Android/data/<package>/files/bench
adb shell am start -n <package>/<activity> \
    --ez run-replay-benchmark true \
    --es replay replay-TestCharacter-T1-430-50-9862691220053562653.gnhrec.gz \
    --ei benchmark-seconds 120 --ei warmup-seconds 10 --ez use-surface-view false
```

| Extra | Default | Meaning |
| --- | --- | --- |
| `run-replay-benchmark` | `false` | Runs the benchmark. |
| `replay` | none | Replay file name in the `bench` folder, or one already in the app's replay folder. |
| `benchmark-seconds` | `120` | Measured replay time. |
| `warmup-seconds` | `10` | Unmeasured replay time before the measurement. |
| `use-surface-view` | `false` | `false` draws the map in a `TextureView`, `true` in the SurfaceView-based GL view. |

The app waits for the main menu, copies the replay and its `rpcont-<name>_*` continuation files into its replay
folder, opens the game page in replay mode (like the Performance Suite) and waits for the first replayed input before
the warmup. Build with `GnhGcBenchmark=true` for the runtime's default gen0 budget.

## Logcat (`GNHBENCH` tag)

```
INFO <key>=<value>
PHASE ts=<Stopwatch ticks> name=<started|warmup-start:replay|measure-start:replay|measure-end:replay|finished>
FRAMELOG frequency=<Stopwatch.Frequency> window_ms=500 slow_ms=30
FPS ts=<ticks> start_ts=<ticks> frames=<n> window_ms=<ms> fps=<fps> max_ms=<ms>
SLOW ts=<ticks> delta_ms=<ms>
CASE name=replay elapsed_s=<s> turn_before=<n> turn_after=<n> input_records=<n> gen0=<n> gen1=<n> gen2=<n> gc_pause_ms=<ms> allocated_mb=<mb> gc_latency_mode=<mode>
RESULT PASS | RESULT FAIL: <reason>
```

`PHASE` lines are also emitted as `PhaseMarker` events by the `GnhBench` EventSource, so the trace and logcat clocks
can be aligned. Frames are paints of the map canvas; FPS and SLOW lines are written from the start of the warmup; the analyzer keeps those inside the measure phase.
