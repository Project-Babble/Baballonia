using Baballonia.Assets;
using Baballonia.Contracts;
using Baballonia.Helpers;
using Baballonia.Services;
using Microsoft.Extensions.Logging;
using OverlaySDK;
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Desktop.Calibration;

public class OverlayTrainerService(
    ILogger<OverlayTrainerService> logger,
    IOverlayProgram overlayProgram,
    ILocalSettingsService localSettingsService,
    EyePipelineManager eyePipelineManager,
    EyeCalibration eyeCalibration,
    DataUploaderService dataUploaderService)
    : IVROverlay
{

    private const int OverlayPort = 2425;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(15);

    // The overlay can drop a packet sent right after it connects (its receive side isn't ready yet),
    // which leaves the first routine waiting forever. Give it a moment before the first dispatch.
    private static readonly TimeSpan PostConnectSettle = TimeSpan.FromMilliseconds(250);

    public void Dispose()
    {
        overlayProgram.Dispose();
    }

    public async Task<(bool success, string status)> EyeTrackingCalibrationRequested(
        CalibrationRoutine.Routines routine)
    {
        if (!overlayProgram.CanStart())
        {
            return (false, Resources.Aero_Overlay_NotFound);
        }

        var overlayLogger = new OverlayLogger(logger);

        // Cancelled when the overlay exits or drops the connection, so no wait below can hang forever.
        using var overlayGone = new CancellationTokenSource();
        using var stopWatchingExit = new CancellationTokenSource();
        Task? exitWatch = null;

        EventDrivenTcpClient? tcp = null;
        EventDrivenJsonClient? client = null;
        OverlayMessageDispatcher? messageDispatcher = null;
        Action onDisconnect = () => overlayGone.Cancel();

        try
        {
            // Listen before launching the overlay so an early connection attempt isn't refused.
            var listener = new TcpListener(IPAddress.Loopback, OverlayPort);
            listener.Start(1);
            Socket sock;
            try
            {
                overlayProgram.Start();
                exitWatch = overlayProgram.WaitForExitAsync(stopWatchingExit.Token)
                    .ContinueWith(t =>
                    {
                        if (t.IsCompletedSuccessfully) overlayGone.Cancel();
                    }, TaskScheduler.Default);

                using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(overlayGone.Token);
                acceptCts.CancelAfter(ConnectTimeout);
                try
                {
                    sock = await listener.AcceptSocketAsync(acceptCts.Token);
                }
                catch (OperationCanceledException) when (!overlayGone.IsCancellationRequested)
                {
                    logger.LogError("Calibration overlay did not connect within {Timeout}", ConnectTimeout);
                    return (false, Resources.Aero_Overlay_ConnectTimeout);
                }
            }
            finally
            {
                listener.Stop();
            }

            overlayLogger.Info("Accepted connection");
            sock.NoDelay = true;

            tcp = new EventDrivenTcpClient(sock);
            client = new EventDrivenJsonClient(tcp);
            client.OnDisconnect += onDisconnect;
            messageDispatcher = new OverlayMessageDispatcher(overlayLogger, client);

            if (!Directory.Exists(Utils.ModelDataDirectory)) Directory.CreateDirectory(Utils.ModelDataDirectory);
            if (!Directory.Exists(Utils.ModelsDirectory)) Directory.CreateDirectory(Utils.ModelsDirectory);

            await Task.Delay(PostConnectSettle, overlayGone.Token);

            var steps = routine switch
            {
                CalibrationRoutine.Routines.BasicCalibration => eyeCalibration.BasicAllCalibration(),
                CalibrationRoutine.Routines.BasicCalibrationNoTutorial => eyeCalibration.BasicAllCalibrationQuick(),
                CalibrationRoutine.Routines.GazeOnly => eyeCalibration.GazeCalibration(),
                CalibrationRoutine.Routines.BlinkOnly => eyeCalibration.BlinkCalibration(),
                _ => eyeCalibration.BasicAllCalibration()
            };
            foreach (var calibrationStep in steps)
            {
                logger.LogInformation("Calibration step: {Step}", calibrationStep.Name);
                await calibrationStep.ExecuteAsync(messageDispatcher, overlayGone.Token);
            }

            var srcPath = Path.Combine(Utils.ModelDataDirectory, "tuned_temporal_eye_tracking_latest.onnx");
            var destPath = Path.Combine(Utils.ModelsDirectory,
                $"tuned_temporal_eye_tracking_{DateTime.Now:yyyyMMdd_HHmmss}.onnx");

            File.Move(srcPath, destPath);

            localSettingsService.SaveSetting("EyeHome_EyeModel", destPath);
            await eyePipelineManager.LoadInferenceAsync();

            if (localSettingsService.ReadSetting<bool>("AppSettings_ShareEyeData"))
            {
                var userCal = Path.Combine(Utils.ModelDataDirectory, "user_cal.bin");
                await dataUploaderService.UploadDataAsync(userCal);
            }

            try
            {
                await overlayProgram.WaitForExitAsync().WaitAsync(ExitTimeout);
            }
            catch (TimeoutException)
            {
                logger.LogWarning("Calibration overlay did not exit after calibration finished; stopping it");
            }

            return (true, string.Empty);
        }
        catch (OperationCanceledException) when (overlayGone.IsCancellationRequested)
        {
            logger.LogError("Calibration overlay exited or disconnected before calibration finished");
            return (false, Resources.Aero_Overlay_Exited);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Eye calibration failed");
            return (false, ex.Message);
        }
        finally
        {
            if (client is not null) client.OnDisconnect -= onDisconnect;
            TryDispose(messageDispatcher);
            TryDispose(client);
            TryDispose(tcp);

            overlayProgram.Stop();

            stopWatchingExit.Cancel();
            if (exitWatch is not null)
            {
                try { await exitWatch; }
                catch (OperationCanceledException) { }
            }
        }
    }

    private void TryDispose(IDisposable? disposable)
    {
        try
        {
            disposable?.Dispose();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Error disposing calibration overlay connection");
        }
    }
}
