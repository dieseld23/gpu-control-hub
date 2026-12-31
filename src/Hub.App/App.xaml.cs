using Microsoft.UI.Xaml;

namespace Hub.App;

public partial class App : Application
{
    private MainWindow? window;
    private Mutex? oneCopy;
    private EventWaitHandle? quitSignal;

    /// <summary>Window errors already in the log: each distinct one is written once, with its type and first stack lines.</summary>
    private readonly Hub.Core.ErrorNotes errors = new();

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            if (errors.Line("window error", e.Exception, e.Message) is { } line)
                new Hub.Core.HubLog(HubHost.CrashLogFile, new Hub.Core.SystemClock()).Line(line);
            e.Handled = true;
        };
    }

    /// <summary>Asks the other copy to quit - again until its quit signal exists (it may still be starting) - and waits
    /// for it to end (its one-copy lock comes free). True when it ended within max.</summary>
    private static bool QuitOther(Mutex copy, string signal, TimeSpan max)
    {
        var until = DateTime.UtcNow + max;
        var asked = false;
        while (DateTime.UtcNow < until)
        {
            if (!asked && EventWaitHandle.TryOpenExisting(signal, out var ask)) { using (ask) ask.Set(); asked = true; }
            try { if (copy.WaitOne(250)) return true; }
            catch (AbandonedMutexException) { return true; }   // it ended without letting go of the lock: ended all the same
        }
        return false;
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // --data DIR, --port N, --minimized; the data folder's hub-config.json (HubConfig: no fixed paths)
        var notes = new List<string>();
        var config = Hub.Core.HubConfig.Load(Environment.GetCommandLineArgs().Skip(1).ToList(), notes.Add);
        var port = config.Port;

        // One copy per port: a second start brings the first window forward and quits.
        oneCopy = new Mutex(true, $"Local\\ControlHub-{port}", out var first);
        if (config.Quit)
        {
            // --quit: ask the copy on this port to quit (the swap script; the X only hides the window) and wait until it
            // has (it puts the ssh shortcuts back first). Exit code 0: no copy runs on this port now; 1: one still does.
            var gone = first || QuitOther(oneCopy, config.QuitSignal, TimeSpan.FromSeconds(20));
            try { oneCopy.ReleaseMutex(); } catch (ApplicationException) { }   // held only when the other copy is gone
            oneCopy.Dispose();
            Environment.ExitCode = gone ? 0 : 1;
            Exit();
            return;
        }
        if (!first)
        {
            Native.BringForward("AI Control Hub");
            Exit();
            return;
        }

        HubHost host;
        try { host = await HubHost.Start(config, notes); }
        catch (IOException)
        {
            Native.Message($"Port {port} is already used - is the hub already running?", "AI Control Hub");
            Exit();
            return;
        }
        catch (Exception e)
        {
            // e.g. a data folder it can't write: say so and quit, never a windowless copy holding the one-copy lock
            Native.Message($"The hub couldn't start: {e.Message}\n\nData folder: {config.DataDir}", "AI Control Hub");
            Exit();
            return;
        }
        window = new MainWindow(host);
        window.Activate();
        if (config.Minimized) window.HideToTray();
        else window.RefreshNow();   // the cards at once: the window's first refresh ran before it showed and left them blank for up to 1 s
        // another start with --quit asks this copy to quit (as Quit hub does: the ssh shortcuts go back first)
        quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, config.QuitSignal);
        var w = window;
        ThreadPool.RegisterWaitForSingleObject(quitSignal, (_, _) => w.DispatcherQueue.TryEnqueue(() => _ = w.QuitNow()), null, Timeout.Infinite, true);
    }
}
