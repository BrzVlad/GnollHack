using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using Android.Content;
using GnollHackX;
using GnollHackX.Performance;

namespace GnollHackM;

/* Unattended replay benchmark for automated GC and frame-time measurements, started by intent extras:

     adb shell am start -n <package>/<activity> --ez run-replay-benchmark true --es replay <file name>
         [--ei benchmark-seconds 120] [--ei warmup-seconds 10] [--ez use-surface-view false]

   The replay file and its rpcont- continuation files are read from the app's external files
   directory, bench/ (/sdcard/Android/data/<package>/files/bench/), and copied into the replay
   directory. Once the main menu has appeared, the replay plays on a game page in performance suite
   mode; after the warm-up, frames are measured for benchmark-seconds. Lines go to logcat with the
   tag GNHBENCH; phase markers also go to the GnhBench EventSource, so that a host-side analyzer can
   align the Stopwatch timestamps in logcat with an EventPipe trace. The line formats match those
   of the osu! Android benchmark, so the same analyzer reads both. */
[EventSource(Name = "GnhBench")]
public sealed class GHAutoBenchmark : EventSource
{
    public const string Tag = "GNHBENCH";
    public const string CaseName = "replay";
    public const double WindowMilliseconds = 500;
    public const double SlowFrameMilliseconds = 30;

    private const int PollMilliseconds = 250;
    private const int MainMenuTimeoutMilliseconds = 120000;
    private const int SettleMilliseconds = 3000;
    private const int PromptTimeoutMilliseconds = 120000;
    private const int StopTimeoutMilliseconds = 30000;

    private static readonly GHAutoBenchmark _instance = new GHAutoBenchmark();

    private static string _replayName;
    private static int _benchmarkSeconds;
    private static int _warmupSeconds;
    private static bool _useSurfaceView;
    private static string _importDirectory;
    private static int _scheduled;

    /* Frame sampler state; the map paints on one thread at a time (the main thread for
       TextureView, the GL thread for SurfaceView) */
    private static volatile bool _sampling;
    private static long _previous;
    private static long _windowStart;
    private static int _frames;
    private static double _maxMilliseconds;

    private GHAutoBenchmark()
    {
    }

    public static bool IsRequested(Intent intent)
    {
        return intent != null && intent.GetBooleanExtra("run-replay-benchmark", false);
    }

    public static void MaybeSchedule(Android.App.Activity activity, Intent intent)
    {
        if (!IsRequested(intent) || Interlocked.Exchange(ref _scheduled, 1) != 0)
            return;
        _replayName = intent.GetStringExtra("replay");
        _benchmarkSeconds = Math.Max(1, intent.GetIntExtra("benchmark-seconds", 120));
        _warmupSeconds = Math.Max(0, intent.GetIntExtra("warmup-seconds", 10));
        _useSurfaceView = intent.GetBooleanExtra("use-surface-view", false);
        _importDirectory = Path.Combine(activity.GetExternalFilesDir(null)?.AbsolutePath ?? "", "bench");

        /* The map surface is chosen when a game page opens; set it before the main page can open one */
        GHApp.UseSurfaceView = _useSurfaceView;

        MainThread.BeginInvokeOnMainThread(async () =>
        {
            string result;
            try
            {
                result = await RunAsync();
            }
            catch (Exception ex)
            {
                result = "FAIL: " + ex.GetType().Name + ": " + ex.Message;
            }
            StopSampling();
            Phase("finished");
            Line("RESULT " + result);
        });
    }

    /* Called from GamePage after each paint of the map canvas */
    public static void OnMapPaint()
    {
        if (!_sampling)
            return;

        long now = Stopwatch.GetTimestamp();
        if (_previous == 0)
        {
            _previous = now;
            _windowStart = now;
            return;
        }

        double delta = Stopwatch.GetElapsedTime(_previous, now).TotalMilliseconds;
        _previous = now;
        _frames++;
        if (delta > _maxMilliseconds)
            _maxMilliseconds = delta;

        if (delta > SlowFrameMilliseconds)
            Line(string.Create(CultureInfo.InvariantCulture, $"SLOW ts={now} delta_ms={delta:F3}"));

        double window = Stopwatch.GetElapsedTime(_windowStart, now).TotalMilliseconds;
        if (window >= WindowMilliseconds)
        {
            Line(string.Create(CultureInfo.InvariantCulture,
                $"FPS ts={now} start_ts={_windowStart} frames={_frames} window_ms={window:F3} fps={_frames * 1000 / window:F2} max_ms={_maxMilliseconds:F3}"));
            _windowStart = now;
            _frames = 0;
            _maxMilliseconds = 0;
        }
    }

    private static async Task<string> RunAsync()
    {
        LogEnvironment();

        if (!await WaitUntilAsync(() => GHStartupTimeline.Current.HasReached(GHStartupMilestone.MainMenu), MainMenuTimeoutMilliseconds))
            return "FAIL: the main menu did not appear";
        /* Lets the main page finish its startup notices before the game page covers it */
        await Task.Delay(SettleMilliseconds);
        Info("game_version", GHApp.GHVersionString);

        if (string.IsNullOrEmpty(_replayName))
            return "FAIL: no replay given (--es replay <file name>)";
        string replayPath = ImportReplay();
        if (!GHApp.ValidateReplayFile(replayPath, out string validation))
            return "FAIL: invalid replay: " + validation;
        if (GHApp.GameStarted)
            return "FAIL: a game is already running";
        MainPage mainPage = GHApp.CurrentMainPage;
        if (mainPage == null)
            return "FAIL: the main page is not available";

        GHApp.UseSurfaceView = _useSurfaceView;
        Info("map_surface", GHApp.UseSurfaceView ? "SurfaceView" : "TextureView");

        GamePage page = new GamePage(mainPage);
        page.EnterPerformanceSuiteMode();
        await GHApp.PushModalPageAsync(page);
        if (GHApp.PageFromTopOfModalNavigationStack() != page)
            return "FAIL: the game page could not be opened";
        await page.StartReplay(replayPath, -1);
        if (!GHApp.GameStarted || GHApp.StopReplay)
            return "FAIL: the replay could not be started";

        /* The first input record played with no window or prompt open means the map is up */
        long inputRecords = GHApp.ReplayInputRecordCount;
        bool prompted = await WaitUntilAsync(() =>
        {
            if (page.IsOverlayOpen)
            {
                inputRecords = GHApp.ReplayInputRecordCount;
                return false;
            }
            return GHApp.ReplayInputRecordCount > inputRecords || !GHApp.GameStarted;
        }, PromptTimeoutMilliseconds);
        if (!prompted)
            return "FAIL: the replay did not reach a player prompt";

        GHFrameMarker.Suppressed = true;
        GHDebugDashboard.Suppressed = true;
        StartSampling();
        try
        {
            Phase("warmup-start:" + CaseName);
            if (!await PlayForAsync(_warmupSeconds))
                return "FAIL: the replay ended during the warm-up";

            int turnBefore = GHApp.ReplayTurn;
            long recordsBefore = GHApp.ReplayInputRecordCount;
            int gen0 = GC.CollectionCount(0);
            int gen1 = GC.CollectionCount(1);
            int gen2 = GC.CollectionCount(2);
            TimeSpan pauseBefore = GC.GetTotalPauseDuration();
            long allocatedBefore = GC.GetTotalAllocatedBytes(false);
            Stopwatch measurement = Stopwatch.StartNew();
            Phase("measure-start:" + CaseName);

            bool completed = await PlayForAsync(_benchmarkSeconds);

            measurement.Stop();
            Phase("measure-end:" + CaseName);
            Line(string.Create(CultureInfo.InvariantCulture,
                $"CASE name={CaseName} elapsed_s={measurement.Elapsed.TotalSeconds:F3} "
                + $"turn_before={turnBefore} turn_after={GHApp.ReplayTurn} input_records={GHApp.ReplayInputRecordCount - recordsBefore} "
                + $"gen0={GC.CollectionCount(0) - gen0} gen1={GC.CollectionCount(1) - gen1} gen2={GC.CollectionCount(2) - gen2} "
                + $"gc_pause_ms={(GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds:F3} "
                + $"allocated_mb={(GC.GetTotalAllocatedBytes(false) - allocatedBefore) / (1024.0 * 1024.0):F1} "
                + $"gc_latency_mode={GCSettings.LatencyMode}"));
            if (!completed)
                return "FAIL: the replay ended before the measurement finished";
        }
        finally
        {
            StopSampling();
            GHFrameMarker.Suppressed = false;
            GHDebugDashboard.Suppressed = false;
        }

        GHApp.StopReplay = true;
        await WaitUntilAsync(() => !GHApp.GameStarted, StopTimeoutMilliseconds);
        return "PASS";
    }

    /* Copies the replay and its continuation files from the import directory into the replay directory */
    private static string ImportReplay()
    {
        string replayDirectory = Path.Combine(GHApp.GHPath, GHConstants.ReplayDirectory);
        Directory.CreateDirectory(replayDirectory);
        string target = Path.Combine(replayDirectory, _replayName);

        string source = Path.Combine(_importDirectory, _replayName);
        if (File.Exists(source))
        {
            File.Copy(source, target, true);
            string stem = _replayName.StartsWith(GHConstants.ReplayFileNamePrefix, StringComparison.Ordinal)
                ? _replayName.Substring(GHConstants.ReplayFileNamePrefix.Length) : _replayName;
            int dot = stem.IndexOf('.');
            if (dot > 0)
                stem = stem.Substring(0, dot);
            foreach (string continuation in Directory.GetFiles(_importDirectory, GHConstants.ReplayContinuationFileNamePrefix + stem + "_*"))
                File.Copy(continuation, Path.Combine(replayDirectory, Path.GetFileName(continuation)), true);
            Info("replay_imported_from", _importDirectory);
        }
        else
        {
            try
            {
                Info("import_dir_exists", Directory.Exists(_importDirectory).ToString());
                if (Directory.Exists(_importDirectory))
                    Info("import_dir_files", string.Join(",", Directory.GetFiles(_importDirectory)));
            }
            catch (Exception ex)
            {
                Info("import_dir_error", ex.GetType().Name + ": " + ex.Message);
            }
        }
        Info("replay", target);
        return target;
    }

    /* Waits while the replay plays; false if it ended first */
    private static async Task<bool> PlayForAsync(int seconds)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            if (!GHApp.GameStarted || GHApp.StopReplay)
                return false;
            await Task.Delay(PollMilliseconds);
        }
        return GHApp.GameStarted;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMilliseconds)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds >= timeoutMilliseconds)
                return false;
            await Task.Delay(PollMilliseconds);
        }
        return true;
    }

    private static void StartSampling()
    {
        _previous = 0;
        _frames = 0;
        _maxMilliseconds = 0;
        Line(string.Create(CultureInfo.InvariantCulture,
            $"FRAMELOG frequency={Stopwatch.Frequency} window_ms={WindowMilliseconds} slow_ms={SlowFrameMilliseconds}"));
        _sampling = true;
    }

    private static void StopSampling()
    {
        _sampling = false;
    }

    private static void LogEnvironment()
    {
        Info("runtime", RuntimeInformation.FrameworkDescription);
        Info("device", Android.OS.Build.Manufacturer + " " + Android.OS.Build.Model);
        Info("android_api", (int)Android.OS.Build.VERSION.SdkInt);
        Info("processors", Environment.ProcessorCount);
        Info("gc_server", GCSettings.IsServerGC);
        Info("gc_latency_mode", GCSettings.LatencyMode);
        Info("gc_gen0size", Environment.GetEnvironmentVariable("DOTNET_GCgen0size") ?? "default");
        Info("gc_gen0_max_budget", Environment.GetEnvironmentVariable("DOTNET_GCGen0MaxBudget") ?? "default");
        Info("measure_seconds", _benchmarkSeconds);
        Info("warmup_seconds", _warmupSeconds);
        Info("use_surface_view", _useSurfaceView);
        Phase("started");
    }

    private static void Line(string message)
    {
        Android.Util.Log.Info(Tag, message);
    }

    private static void Info(string key, object value)
    {
        Line(string.Create(CultureInfo.InvariantCulture, $"INFO {key}={value}"));
    }

    private static void Phase(string name)
    {
        long timestamp = Stopwatch.GetTimestamp();
        _instance.PhaseMarker(name, timestamp);
        Line(string.Create(CultureInfo.InvariantCulture, $"PHASE ts={timestamp} name={name}"));
    }

    [Event(1, Level = EventLevel.Informational)]
    public void PhaseMarker(string name, long timestamp)
    {
        WriteEvent(1, name, timestamp);
    }
}
