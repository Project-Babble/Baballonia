using Baballonia.Contracts;
using Baballonia.Desktop.Calibration.FaceCapture;
using Baballonia.Helpers;
using Baballonia.Services;
using Microsoft.Extensions.Logging;
using OverlaySDK;
using System;
using System.IO;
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
    IEyePipelineEventBus eyePipelineEventBus)
    : IVROverlay
{
    // "Share eye/face data" in the app settings; covers both eye calibration and face capture uploads
    private const string ShareDataSetting = "AppSettings_ShareEyeData";
    private static readonly TimeSpan CameraCheckTimeout = TimeSpan.FromSeconds(3);

    private readonly CancellationTokenSource _tokenSource = new();

    public void Dispose()
    {
        overlayProgram.Dispose();
    }

    public async Task<(bool success, string status)> EyeTrackingCalibrationRequested(
        CalibrationRoutine.Routines routine)
    {
        switch (routine)
        {
            case CalibrationRoutine.Routines.FaceMouthCapture:
                return await FaceCaptureRequested(FaceCaptureRoutines.Mouth);
            case CalibrationRoutine.Routines.FaceEyeBrowCapture:
                return await FaceCaptureRequested(FaceCaptureRoutines.EyeBrow);
        }

        var messageDispatcher = await StartOverlayAsync();
        if (messageDispatcher == null)
            return (false, "Cannot start Overlay");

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
            await calibrationStep.ExecuteAsync(messageDispatcher, _tokenSource.Token);
        }

        var srcPath = Path.Combine(Utils.ModelDataDirectory, "tuned_temporal_eye_tracking_latest.onnx");
        var destPath = Path.Combine(Utils.ModelsDirectory,
            $"tuned_temporal_eye_tracking_{DateTime.Now:yyyyMMdd_HHmmss}.onnx");

        File.Move(srcPath, destPath);

        localSettingsService.SaveSetting("EyeHome_EyeModel", destPath);
        await eyePipelineManager.LoadInferenceAsync();

        if (localSettingsService.ReadSetting<bool>(ShareDataSetting))
        {
            var userCal = Path.Combine(Utils.ModelDataDirectory, "user_cal.bin");
            await dataUploaderService.UploadDataAsync(userCal);
        }

        await overlayProgram.WaitForExitAsync();

        return (true, string.Empty);
    }

    /// <summary>
    /// Guided face dataset capture. Nothing is trained locally: the capture exists to be uploaded,
    /// so it only runs when the user shares data.
    /// </summary>
    private async Task<(bool success, string status)> FaceCaptureRequested(FaceCaptureRoutineDefinition routine)
    {
        if (!localSettingsService.ReadSetting<bool>(ShareDataSetting))
            return (false, Assets.Resources.Home_Face_Capture_Sharing_Disabled);

        if (!await FaceCaptureRecorder.WaitForFrameAsync(routine.Source, facePipelineEventBus,
                eyePipelineEventBus, CameraCheckTimeout))
            return (false, Assets.Resources.Home_Face_Capture_Camera_Not_Running);

        var messageDispatcher = await StartOverlayAsync();
        if (messageDispatcher == null)
            return (false, "Cannot start Overlay");

        // The upload prefixes the user id and a timestamp; the session id pairs the bin with its manifest
        var sessionId = Guid.NewGuid().ToString("N")[..12];
        var baseName = $"face_guided_{routine.Name}_{sessionId}";
        var binPath = Path.Combine(Utils.ModelDataDirectory, baseName + ".bin");
        var manifestPath = Path.Combine(Utils.ModelDataDirectory, baseName + ".json");

        var recorder = new FaceCaptureRecorder(routine.Source, binPath, facePipelineEventBus, eyePipelineEventBus);
        var session = new FaceCaptureSession(routine, recorder, sessionId);
        try
        {
            await session.RunAsync(messageDispatcher, _tokenSource.Token);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Face capture '{Routine}' did not finish", routine.Name);
            overlayProgram.Dispose(); // still waiting for its next routine
            File.Delete(binPath);
            return (false, e is OverlayUnresponsiveException
                ? Assets.Resources.Home_Face_Capture_Overlay_Unresponsive
                : Assets.Resources.Home_Face_Capture_Interrupted);
        }

        if (recorder.FrameCount == 0)
        {
            File.Delete(binPath);
            return (false, Assets.Resources.Home_Face_Capture_Camera_Not_Running);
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

        await overlayProgram.WaitForExitAsync();

        return (true, Assets.Resources.Home_Face_Capture_Uploaded);
    }

    private async Task<OverlayMessageDispatcher?> StartOverlayAsync()
    {
        if (!overlayProgram.CanStart())
            return null;

        overlayProgram.Start();

        await Task.Delay(TimeSpan.FromSeconds(0.25));

        var overlayLogger = new OverlayLogger(logger);

        var sfactory = new SocketFactory();
        var sock = sfactory.CreateServer("127.0.0.1", 2425);
        overlayLogger.Info("Accepted connection");

        var tcp = new EventDrivenTcpClient(sock);
        var client = new EventDrivenJsonClient(tcp);

        if (!Directory.Exists(Utils.ModelDataDirectory)) Directory.CreateDirectory(Utils.ModelDataDirectory);
        if (!Directory.Exists(Utils.ModelsDirectory)) Directory.CreateDirectory(Utils.ModelsDirectory);

        return new OverlayMessageDispatcher(overlayLogger, client);
    }
}
