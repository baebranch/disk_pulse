using System.Runtime.ExceptionServices;
using System.Windows.Threading;

namespace DiskPulse.App.Tests;

/// <summary>
/// Runs WPF test code on one shared STA thread with the real application resources (styles, templates) loaded.
/// WPF allows only one Application per process, so it is created once and every test is dispatched to its thread,
/// which also keeps tests from running WPF code concurrently.
/// </summary>
internal static class WpfTest
{
    private static readonly Lazy<Dispatcher> UiDispatcher = new(StartUiThread);

    public static void Run(Action action)
    {
        Exception? failure = null;
        var operation = UiDispatcher.Value.InvokeAsync(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        Assert.True(operation.Task.Wait(TimeSpan.FromSeconds(15)), "WPF test timed out.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static Dispatcher StartUiThread()
    {
        Dispatcher? dispatcher = null;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            var application = new App { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            application.InitializeComponent();
            dispatcher = Dispatcher.CurrentDispatcher;
            ready.Set();
            Dispatcher.Run();
        })
        { IsBackground = true, Name = "WPF test UI thread" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        return dispatcher!;
    }
}
