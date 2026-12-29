using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Baballonia.Models;
using Baballonia.Services;
using Baballonia.Services.Calibration;
using Baballonia.Services.Inference;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Baballonia.Tests.Services;

[TestClass]
public sealed class CalibrationProfilePersistenceTests
{
    private static LocalSettingsService CreateSettings(string root, string fileName = "settings.json")
    {
        var options = Options.Create(new LocalSettingsOptions
        {
            LocalSettingsFile = Path.Combine(root, fileName)
        });
        return new LocalSettingsService(options, NullLogger<LocalSettingsService>.Instance);
    }

    [TestMethod]
    public void AvatarProfilesSwitchDuplicateRenameDeleteAndProtectGenericDefault()
    {
        var folder = Directory.CreateTempSubdirectory();
        var profilesDir = Path.Combine(folder.FullName, "Profiles");
        try
        {
            using var settings = CreateSettings(folder.FullName);
            using var calibration = new CalibrationService(settings, profilesDirectory: profilesDir);

            Assert.AreEqual(1, calibration.Profiles.Count);
            Assert.AreEqual(CalibrationProfile.GenericDefaultId, calibration.ActiveProfile.Id);
            Assert.IsTrue(calibration.ActiveProfile.IsBuiltIn);

            var avatarA = calibration.CreateProfile("Avatar A");
            calibration.SetExpression("JawOpenLower", 0.15f);
            calibration.SetExpression("JawOpenUpper", 0.75f);
            calibration.SetActiveProfileEyeModel(@"C:\Models\avatar_a_eye.onnx");

            var avatarB = calibration.CreateProfile("Avatar B");
            // New profile created with copyFromCurrent: false starts from clean Generic Default.
            Assert.AreEqual(0f, calibration.GetExpressionSetting("JawOpenLower"));
            Assert.AreEqual(1f, calibration.GetExpressionSetting("JawOpenUpper"));
            Assert.AreEqual(EyePipelineManager.DefaultEyeModelName, calibration.ActiveProfile.EyeModelPath);
            calibration.SetExpression("JawOpenLower", 0.35f);
            calibration.SetExpression("JawOpenUpper", 0.90f);

            // Duplicate Avatar A into Avatar A (Copy) and modify copy independently.
            var copy = calibration.DuplicateProfile(avatarA.Id);
            Assert.AreEqual("Avatar A (Copy)", copy.Name);
            Assert.AreEqual(0.15f, calibration.GetExpressionSetting("JawOpenLower"));
            Assert.AreEqual(@"C:\Models\avatar_a_eye.onnx", copy.EyeModelPath);
            calibration.SetExpression("JawOpenLower", 0.25f);

            var renamed = calibration.RenameProfile(copy.Id, "Avatar A Variant");
            Assert.AreEqual("Avatar A Variant", renamed.Name);

            // Built-in Generic Default cannot be deleted or renamed.
            Assert.IsFalse(calibration.DeleteProfile(CalibrationProfile.GenericDefaultId));
            Assert.Throws<InvalidOperationException>(() =>
                calibration.RenameProfile(CalibrationProfile.GenericDefaultId, "Other"));

            // Switching back to Avatar A restores its exact untouched bounds.
            calibration.SelectProfile(avatarA.Id);
            Assert.AreEqual(0.15f, calibration.GetExpressionSetting("JawOpenLower"));
            Assert.AreEqual(0.75f, calibration.GetExpressionSetting("JawOpenUpper"));

            // Switching to Avatar B restores Avatar B's bounds.
            calibration.SelectProfile(avatarB.Id);
            Assert.AreEqual(0.35f, calibration.GetExpressionSetting("JawOpenLower"));
            Assert.AreEqual(0.90f, calibration.GetExpressionSetting("JawOpenUpper"));

            // Deleting the active profile falls back cleanly to Generic Default.
            Assert.IsTrue(calibration.DeleteProfile(avatarB.Id));
            Assert.AreEqual(CalibrationProfile.GenericDefaultId, calibration.ActiveProfile.Id);
            Assert.AreEqual(0f, calibration.GetExpressionSetting("JawOpenLower"));
            Assert.AreEqual(1f, calibration.GetExpressionSetting("JawOpenUpper"));

            // ResetActiveProfileToGenericDefault restores defaults on any profile.
            calibration.SelectProfile(avatarA.Id);
            calibration.ResetActiveProfileToGenericDefault();
            Assert.AreEqual(0f, calibration.GetExpressionSetting("JawOpenLower"));
            Assert.AreEqual(1f, calibration.GetExpressionSetting("JawOpenUpper"));
            Assert.AreEqual(EyePipelineManager.DefaultEyeModelName, calibration.ActiveProfile.EyeModelPath);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void ProfilesSurviveAppUpdateEvenWhenLocalSettingsIsWipedAndRecoverFromBackup()
    {
        var folder = Directory.CreateTempSubdirectory();
        var profilesDir = Path.Combine(folder.FullName, "Profiles");
        var customModelPath = Path.Combine(folder.FullName, "tuned_temporal_eye_tracking_20260401.onnx");
        try
        {
            using (var settings = CreateSettings(folder.FullName))
            using (var calibration = new CalibrationService(settings, profilesDirectory: profilesDir))
            {
                var fox = calibration.CreateProfile("Fox Avatar");
                calibration.SetExpression("MouthSmileLeftLower", 0.22f);
                calibration.SetExpression("MouthSmileLeftUpper", 0.88f);
                calibration.SetActiveProfileEyeModel(customModelPath);
                // Second mutation creates profiles.json.bak via atomic File.Replace.
                calibration.SetExpression("MouthSmileRightLower", 0.18f);
                settings.ForceSave();
                Assert.AreEqual(fox.Id, calibration.ActiveProfile.Id);
            }

            // Simulate an update wiping LocalSettings.json completely.
            var settingsPath = Path.Combine(folder.FullName, "settings.json");
            if (File.Exists(settingsPath)) File.Delete(settingsPath);
            if (File.Exists(settingsPath + ".bak")) File.Delete(settingsPath + ".bak");

            using (var freshSettings = CreateSettings(folder.FullName))
            using (var restored = new CalibrationService(freshSettings, profilesDirectory: profilesDir))
            {
                Assert.AreEqual("Fox Avatar", restored.ActiveProfile.Name);
                Assert.AreEqual(0.22f, restored.GetExpressionSetting("MouthSmileLeftLower"));
                Assert.AreEqual(0.88f, restored.GetExpressionSetting("MouthSmileLeftUpper"));
                Assert.AreEqual(customModelPath, restored.ActiveProfile.EyeModelPath);
                // LocalSettingsService is automatically resynced from the surviving profile.
                Assert.AreEqual(customModelPath, freshSettings.ReadSetting<string>("EyeHome_EyeModel"));
            }

            // Corrupt primary profiles.json and confirm .bak recovery restores profiles cleanly.
            var profilesFile = Path.Combine(profilesDir, "profiles.json");
            File.WriteAllText(profilesFile, "{ corrupt json !!!");

            using (var settingsAfterCorrupt = CreateSettings(folder.FullName))
            using (var recovered = new CalibrationService(settingsAfterCorrupt, profilesDirectory: profilesDir))
            {
                Assert.IsTrue(recovered.Profiles.Any(p => p.Name == "Fox Avatar"));
                Assert.AreEqual(0.22f, recovered.GetExpressionSetting("MouthSmileLeftLower"));
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void UpgradeFromLegacySettingsMigratesExistingCalibrationAndKeepsCleanGenericDefault()
    {
        var folder = Directory.CreateTempSubdirectory();
        var profilesDir = Path.Combine(folder.FullName, "Profiles");
        var legacyEyeModel = Path.Combine(folder.FullName, "tuned_temporal_eye_tracking_legacy.onnx");
        try
        {
            using (var legacySettings = CreateSettings(folder.FullName))
            {
                var legacyParams = new Dictionary<string, CalibrationParameter>
                {
                    ["JawOpen"] = new(0.12f, 0.84f, 0f, 1f),
                    ["LeftEyeLid"] = new(0.1f, 0.9f, 0f, 1f)
                };
                legacySettings.SaveSetting("CalibrationParams", legacyParams);
                legacySettings.SaveSetting("EyeHome_EyeModel", legacyEyeModel);
                legacySettings.ForceSave();
            }

            using var upgradedSettings = CreateSettings(folder.FullName);
            using var upgraded = new CalibrationService(upgradedSettings, profilesDirectory: profilesDir);

            Assert.AreEqual(2, upgraded.Profiles.Count);
            Assert.AreEqual(CalibrationProfile.GenericDefaultId, upgraded.Profiles[0].Id);
            Assert.AreEqual("My Calibration", upgraded.ActiveProfile.Name);
            Assert.AreEqual(0.12f, upgraded.GetExpressionSetting("JawOpenLower"));
            Assert.AreEqual(0.84f, upgraded.GetExpressionSetting("JawOpenUpper"));
            Assert.AreEqual(legacyEyeModel, upgraded.ActiveProfile.EyeModelPath);

            // Switching to Generic Default gives clean factory bounds.
            upgraded.SelectProfile(CalibrationProfile.GenericDefaultId);
            Assert.AreEqual(0f, upgraded.GetExpressionSetting("JawOpenLower"));
            Assert.AreEqual(1f, upgraded.GetExpressionSetting("JawOpenUpper"));
            Assert.AreEqual(EyePipelineManager.DefaultEyeModelName, upgraded.ActiveProfile.EyeModelPath);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void LocalSettingsRecoversFromBackupWhenPrimaryFileIsMissing()
    {
        var folder = Directory.CreateTempSubdirectory();
        var settingsPath = Path.Combine(folder.FullName, "settings.json");
        try
        {
            using (var first = CreateSettings(folder.FullName))
            {
                first.SaveSetting("EyeHome_EyeModel", "custom_model.onnx");
                first.ForceSave();
                first.SaveSetting("AppSettings_UseGPU", false);
                first.ForceSave();
            }

            Assert.IsTrue(File.Exists(settingsPath + ".bak"));
            File.Delete(settingsPath);

            using var recovered = CreateSettings(folder.FullName);
            Assert.AreEqual("custom_model.onnx", recovered.ReadSetting<string>("EyeHome_EyeModel"));
            Assert.IsTrue(File.Exists(settingsPath));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void EyeModelMigrationAndPersistentRecoverySurviveInstallDirectoryChanges()
    {
        var root = Directory.CreateTempSubdirectory();
        var installDir = Directory.CreateDirectory(Path.Combine(root.FullName, "Install"));
        var modelsDir = Directory.CreateDirectory(Path.Combine(root.FullName, "PersistentModels"));
        var modelDataDir = Directory.CreateDirectory(Path.Combine(root.FullName, "PersistentModelData"));
        var downloadsDir = Directory.CreateDirectory(Path.Combine(root.FullName, "Downloads"));

        try
        {
            // 1. Legacy install-folder files migrate cleanly into persistent directories.
            var legacyModel = Path.Combine(installDir.FullName, "tuned_temporal_eye_tracking_20251201.onnx");
            var legacyGaze = Path.Combine(installDir.FullName, "gaze.bin");
            File.WriteAllText(legacyModel, "onnx-model-v1");
            File.WriteAllText(legacyGaze, "gaze-frames");

            EyePipelineManager.MigrateLegacyCalibrationFiles(installDir.FullName, modelsDir.FullName, modelDataDir.FullName);

            var migratedModel = Path.Combine(modelsDir.FullName, Path.GetFileName(legacyModel));
            var migratedGaze = Path.Combine(modelDataDir.FullName, "gaze.bin");
            Assert.IsTrue(File.Exists(migratedModel));
            Assert.IsTrue(File.Exists(migratedGaze));

            // 2. Simulate an update deleting the old install folder; saved stale path still resolves from ModelsDirectory!
            File.Delete(legacyModel);
            var resolved = EyePipelineManager.ResolveEyeModelPath(
                legacyModel, modelsDir.FullName, installDir.FullName, out var recoveredToPersistent);
            Assert.AreEqual(migratedModel, resolved);
            Assert.IsTrue(recoveredToPersistent);

            // 3. Copying an imported external model persists it and deduplicates identical content.
            var external = Path.Combine(downloadsDir.FullName, "my_avatar_eye.onnx");
            File.WriteAllText(external, "unique-eye-weights-123");
            var persisted1 = EyePipelineManager.CopyToPersistentModelsIfNeeded(external, modelsDir.FullName, installDir.FullName);
            var persisted2 = EyePipelineManager.CopyToPersistentModelsIfNeeded(external, modelsDir.FullName, installDir.FullName);
            Assert.IsTrue(persisted1.StartsWith(modelsDir.FullName, StringComparison.OrdinalIgnoreCase));
            Assert.AreEqual(persisted1, persisted2);

            // Different content with the same filename does NOT overwrite the earlier model.
            File.WriteAllText(external, "different-eye-weights-456");
            var persisted3 = EyePipelineManager.CopyToPersistentModelsIfNeeded(external, modelsDir.FullName, installDir.FullName);
            Assert.AreNotEqual(persisted1, persisted3);
            Assert.IsTrue(File.Exists(persisted1));
            Assert.IsTrue(File.Exists(persisted3));

            // 4. Available eye models lists Generic Default first followed by persistent .onnx files.
            var available = EyePipelineManager.GetAvailableEyeModels(modelsDir.FullName);
            Assert.IsTrue(available.Count >= 4);
            Assert.IsTrue(available[0].IsDefault);
            Assert.AreEqual(EyePipelineManager.DefaultEyeModelName, available[0].Path);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task SelectDefaultModelAsyncRestoresBundledGenericEyeModel()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var settings = CreateSettings(folder.FullName);
            using var pipeline = new EyeProcessingPipeline(new EyePipelineEventBus());
            var factory = new InferenceFactory(NullLogger<InferenceFactory>.Instance, settings, NullLoggerFactory.Instance);
            var manager = new EyePipelineManager(NullLogger<EyePipelineManager>.Instance, pipeline, settings, factory, null!);

            var custom = Path.Combine(AppContext.BaseDirectory, "OverlayTests", "eye-channel-indices.onnx");
            await manager.SelectModelAsync(custom);
            Assert.AreEqual(custom, manager.ActiveEyeModelPath);

            await manager.SelectDefaultModelAsync();
            Assert.AreEqual(EyePipelineManager.DefaultEyeModelName, manager.ActiveEyeModelPath);
            Assert.AreEqual(EyePipelineManager.DefaultEyeModelName, settings.ReadSetting<string>("EyeHome_EyeModel"));
            Assert.AreEqual(Utils.EyeRawExpressions, pipeline.InferenceService!.Run()!.Length);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void EnablingAndResettingAutoCalibrationPreservesManualProfileAndGenericDefault()
    {
        var folder = Directory.CreateTempSubdirectory();
        var profilesDir = Path.Combine(folder.FullName, "Profiles");
        try
        {
            using var settings = CreateSettings(folder.FullName);
            using var calibration = new CalibrationService(settings, profilesDirectory: profilesDir);

            var manual = calibration.CreateProfile("My Tuned Profile");
            calibration.SetExpression("JawOpenLower", 0.22f);
            calibration.SetExpression("JawOpenUpper", 0.78f);
            calibration.SetActiveProfileEyeModel(@"C:\Models\custom_eye.onnx");

            // Turning on Auto-Cal (ResetAutoCalibration + AutoCalibrationEnabled = true) must fork
            // a dedicated Auto-Cal working profile instead of overwriting the manual profile.
            calibration.ResetAutoCalibration();
            calibration.AutoCalibrationEnabled = true;

            Assert.AreNotEqual(manual.Id, calibration.ActiveProfile.Id);
            Assert.IsTrue(calibration.ActiveProfile.IsAutoCalibration);
            Assert.AreEqual("My Tuned Profile (Auto-Cal)", calibration.ActiveProfile.Name);
            Assert.AreEqual(@"C:\Models\custom_eye.onnx", calibration.ActiveProfile.EyeModelPath);

            calibration.UpdateAutoCalibration(new([0.05f, 0.95f], null));
            calibration.AutoCalibrationEnabled = false;

            // Switching back to the manual profile restores its untouched bounds.
            calibration.SelectProfile(manual.Id);
            Assert.AreEqual(0.22f, calibration.GetExpressionSetting("JawOpenLower"), 1e-6f);
            Assert.AreEqual(0.78f, calibration.GetExpressionSetting("JawOpenUpper"), 1e-6f);

            // Re-enabling Auto-Cal from the same manual profile reuses its existing Auto-Cal working profile.
            var countBefore = calibration.Profiles.Count;
            calibration.ResetAutoCalibration();
            calibration.AutoCalibrationEnabled = true;
            Assert.AreEqual(countBefore, calibration.Profiles.Count);
            Assert.AreEqual("My Tuned Profile (Auto-Cal)", calibration.ActiveProfile.Name);

            // Generic Default remains clean at factory [0, 1].
            calibration.AutoCalibrationEnabled = false;
            calibration.SelectProfile(CalibrationProfile.GenericDefaultId);
            Assert.AreEqual(0f, calibration.GetExpressionSetting("JawOpenLower"), 1e-6f);
            Assert.AreEqual(1f, calibration.GetExpressionSetting("JawOpenUpper"), 1e-6f);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
