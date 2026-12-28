using Avalonia;
using Baballonia.Contracts;
using Baballonia.Desktop.Calibration;
using Baballonia.Desktop.Captures;
using Baballonia.NativeVrcft;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Runtime;
using System.Threading;
using Velopack;
using TrainerService = Baballonia.Desktop.Calibration.TrainerService;

namespace Baballonia.Desktop;

sealed class Program
{
    /* Baballonia needs to be single-instanced, because:
     * a) There's no real reason to have several Baballonia instances running at a time.
     * b) Some users have opened/minimized multiple Baballonia instances on accident, breaking OSC. This is no good!
     * In the future, a file-lock mechanism might prove more robust (not to mention Linux support?),
     * but a Mutex should do the job until we have reason to roll one ourselves. Sources:
     * https://stackoverflow.com/questions/6486195/ensuring-only-one-application-instance
     * https://github.com/AvaloniaUI/Avalonia/discussions/17854#discussioncomment-11700510 */
    private static readonly Mutex Mutex = new(false, "baballonia-unique-id");

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static int Main(string[] args)
    {
        // Give the mutex some time to think, check if another process with an identical mutex ID exists
        bool acquired;
        try
        {
            acquired = Mutex.WaitOne(TimeSpan.FromSeconds(2), false);
        }
        catch (AbandonedMutexException)
        {
            // A previous instance terminated unexpectedly without releasing the mutex.
            // WaitOne still grants ownership to this process when AbandonedMutexException is thrown.
            acquired = true;
        }

        if (!acquired)
        {
            return 75; // Exit code for BSD's EX_TEMPFAIL, invite the user to try again later
        }

        try
        {
            VelopackApp.Build().Run();

            App.RegisterRequiredPlatformServices<
                OverlayTrainerService,
                DesktopDeviceEnumerator,
                DesktopConnector
            >();

            App.RegisterPlatformSpecificServices(collection =>
            {
                collection.AddSingleton<IOverlayProgram, OverlayProgram>();
                collection.AddSingleton<ITrainerService, TrainerService>();
                collection.AddSingleton<EyeCaptureStepFactory>();
                collection.AddSingleton<EyeCalibration>();
                collection.AddSingleton<INativeVrcftService, NativeVrcftService>();
            });

            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            var builder = BuildAvaloniaApp();
            return builder.StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            Mutex.ReleaseMutex();
            Mutex.Dispose();
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    private static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont();
#if DEBUG
        builder = builder.LogToTrace();
#endif
        return builder;
    }
}
