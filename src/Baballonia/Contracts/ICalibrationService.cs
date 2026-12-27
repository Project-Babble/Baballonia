using System;
using System.Collections.Generic;
using Baballonia.Services.Calibration;

namespace Baballonia.Contracts;

public interface ICalibrationService
{
    bool AutoCalibrationEnabled { get; set; }

    IReadOnlyList<CalibrationProfileInfo> Profiles { get; }
    CalibrationProfileInfo ActiveProfile { get; }

    event Action? AutoCalibrationReset;

    event Action<bool>? AutoCalibrationEnabledChanged;

    event Action? ActiveProfileChanged;

    event Action? ProfilesChanged;

    void SetExpression(string expression, float value);

    CalibrationParameter GetExpressionSettings(string parameterName);

    float GetExpressionSetting(string expression);
    void ResetValues();
    void ResetMinimums();
    void ResetMaximums();
    void ResetAutoCalibration();

    CalibrationProfileInfo SelectProfile(string profileId);
    CalibrationProfileInfo CreateProfile(string name, bool copyFromCurrent = false);
    CalibrationProfileInfo DuplicateProfile(string sourceProfileId, string? newName = null);
    CalibrationProfileInfo RenameProfile(string profileId, string newName);
    bool DeleteProfile(string profileId);
    void SetActiveProfileEyeModel(string? eyeModelPath);
    void ResetActiveProfileToGenericDefault();
}
