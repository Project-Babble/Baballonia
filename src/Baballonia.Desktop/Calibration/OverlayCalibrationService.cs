using Baballonia.Assets;
using Baballonia.Contracts;
using Baballonia.Desktop.Calibration.FaceCapture;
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
    DataUploaderService dataUploaderService,
    IFacePipelineEventBus facePipelineEventBus,
    IEyePipelineEventBus eyePipelineEventBus,
    ICalibrationService? calibrationService = null)
    : IVROverlay
{
    // "Share eye/face data" in the app settings; covers both eye calibration and face capture uploads
    private const string ShareDataSetting = "AppSettings_ShareEyeData";

    private const int OverlayPort = 2425;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(15);

    // The overlay can drop a packet sent right after it connects (its receive side isn't ready yet),
    // which leaves the first routine waiting forever. Give it a moment before the first dispatch.
    private static readonly TimeSpan PostConnectSettle = TimeSpan.FromMilliseconds(250);
    private int _running;

    public void Dispose()
    {
        overlayProgram.Dispose();
    }

    public async Task<(bool success, string status)> EyeTrackingCalibrationRequested(
        CalibrationRoutine.Routines routine)
    {
        // Navigating back to Home creates a new command. Only the service owns
        // the shared listener, overlay, trainer and calibration files.
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            return (false, Resources.Aero_Overlay_AlreadyRunning);
        try
        {
            return await RunAsync(routine);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    internal static bool HasRequiredSamples(CalibrationRoutine.Routines routine, string directory)
    {
        var prior = routine switch
        {
            CalibrationRoutine.Routines.GazeOnly => "blink.bin",
            CalibrationRoutine.Routines.BlinkOnly => "gaze.bin",
            _ => null
        };
        if (prior == null) return true;
        var file = new FileInfo(Path.Combine(directory, prior));
        return file.Exists && file.Length > 0;
    }

    private async Task<(bool success, string status)> RunAsync(CalibrationRoutine.Routines routine)
    {
        var capture = routine switch
        {
            CalibrationRoutine.Routines.FaceMouthCapture => FaceCaptureRoutines.Mouth,
            CalibrationRoutine.Routines.FaceEyeBrowCapture => FaceCaptureRoutines.EyeBrow,
            _ => null
        };
        if (capture != null && !localSettingsService.ReadSetting<bool>(ShareDataSetting))
            return (false, Resources.Home_Face_Capture_Sharing_Disabled);

        if (!HasRequiredSamples(routine, Utils.ModelDataDirectory))
            return (false, Resources.Aero_Calibration_RequiresFull);

        if (!await FaceCaptureRecorder.WaitForFrameAsync(capture?.Source ?? FaceCaptureSource.EyeCameras,
                facePipelineEventBus, eyePipelineEventBus, EyeCaptureFile.CameraTimeout))
            return (false, Resources.Home_Face_Capture_Camera_Not_Running);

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

            (bool success, string status) result = (true, Resources.Aero_Calibration_Success);
            if (capture != null)
            {
                result = await RunFaceCaptureAsync(capture, messageDispatcher, overlayGone.Token);
                if (!result.success) return result;
            }
            else
            {
                await RunEyeCalibrationAsync(routine, messageDispatcher, overlayGone.Token);
            }

            try
            {
                await exitWatch.WaitAsync(ExitTimeout);
            }
            catch (TimeoutException)
            {
                logger.LogWarning("Calibration overlay did not exit after calibration finished; stopping it");
            }

            return result;
        }
        catch (OperationCanceledException) when (overlayGone.IsCancellationRequested)
        {
            logger.LogError("Calibration overlay exited or disconnected before calibration finished");
            return (false, Resources.Aero_Overlay_Exited);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Overlay routine {Routine} failed", routine);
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

    private async Task RunEyeCalibrationAsync(CalibrationRoutine.Routines routine,
        OverlayMessageDispatcher messageDispatcher, CancellationToken ct)
    {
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
            await calibrationStep.ExecuteAsync(messageDispatcher, ct);
        }

        var srcPath = Path.Combine(Utils.ModelDataDirectory, "tuned_temporal_eye_tracking_latest.onnx");
        var destPath = Path.Combine(Utils.ModelsDirectory,
            $"tuned_temporal_eye_tracking_{DateTime.Now:yyyyMMdd_HHmmss}.onnx");

        File.Move(srcPath, destPath);

        await eyePipelineManager.SelectModelAsync(destPath);
        calibrationService?.SetActiveProfileEyeModel(destPath);

        if (localSettingsService.ReadSetting<bool>(ShareDataSetting))
        {
            var userCal = Path.Combine(Utils.ModelDataDirectory, "user_cal.bin");
            // Sharing is optional. A failed upload cannot undo a model that
            // has already been selected and saved successfully.
            try { await dataUploaderService.UploadDataAsync(userCal); }
            catch (Exception ex) { logger.LogWarning(ex, "Could not share eye calibration data"); }
        }
    }

    private async Task<(bool success, string status)> RunFaceCaptureAsync(FaceCaptureRoutineDefinition routine,
        OverlayMessageDispatcher messageDispatcher, CancellationToken ct)
    {
        // The upload prefixes the user id and a timestamp; the session id pairs the bin with its manifest
        var sessionId = Guid.NewGuid().ToString("N")[..12];
        var baseName = $"face_guided_{routine.Name}_{sessionId}";
        var binPath = Path.Combine(Utils.ModelDataDirectory, baseName + ".bin");
        var manifestPath = Path.Combine(Utils.ModelDataDirectory, baseName + ".json");

        var recorder = new FaceCaptureRecorder(routine.Source, binPath, facePipelineEventBus, eyePipelineEventBus);
        var session = new FaceCaptureSession(routine, recorder, sessionId);
        try
        {
            await session.RunAsync(messageDispatcher, ct);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Face capture '{Routine}' did not finish", routine.Name);
            File.Delete(binPath);
            return (false, e is OverlayUnresponsiveException
                ? Resources.Home_Face_Capture_Overlay_Unresponsive
                : Resources.Home_Face_Capture_Interrupted);
        }

        if (recorder.FrameCount == 0)
        {
            File.Delete(binPath);
            return (false, Resources.Home_Face_Capture_Camera_Not_Running);
        }

        // A guided session can take several minutes. Respect changes to sharing during capture.
        if (!localSettingsService.ReadSetting<bool>(ShareDataSetting))
        {
            File.Delete(binPath);
            return (false, Resources.Home_Face_Capture_Sharing_Disabled);
        }

        session.WriteManifest(manifestPath);

        try
        {
            await dataUploaderService.UploadDataAsync(binPath);
            await dataUploaderService.UploadDataAsync(manifestPath);
        }
        catch (Exception e)
        {
            // Keep the files so the capture isn't lost
            logger.LogError(e, "Failed to upload face capture {BinPath}", binPath);
            return (false, e.Message);
        }

        logger.LogInformation("Uploaded face capture '{Routine}' ({Frames} frames)", routine.Name, recorder.FrameCount);
        File.Delete(binPath);
        File.Delete(manifestPath);

        return (true, Resources.Home_Face_Capture_Uploaded);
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
