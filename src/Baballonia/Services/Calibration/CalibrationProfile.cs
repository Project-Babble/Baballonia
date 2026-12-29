using System;
using System.Collections.Generic;

namespace Baballonia.Services.Calibration;

public sealed class CalibrationProfile
{
    public const string GenericDefaultId = "generic-default";
    public const string GenericDefaultName = "Generic Default";

    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool IsBuiltIn { get; set; }
    public bool IsAutoCalibration { get; set; }
    public string? AutoCalSourceProfileId { get; set; }
    public string? EyeModelPath { get; set; }
    public Dictionary<string, CalibrationParameter> Parameters { get; set; } = new(StringComparer.Ordinal);
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed record CalibrationProfileInfo(
    string Id,
    string Name,
    bool IsBuiltIn,
    string? EyeModelPath,
    DateTime UpdatedUtc,
    bool IsAutoCalibration = false)
{
    public override string ToString() => Name;
}

internal sealed class CalibrationProfilesDocument
{
    public int Version { get; set; } = 1;
    public string ActiveProfileId { get; set; } = CalibrationProfile.GenericDefaultId;
    public List<CalibrationProfile> Profiles { get; set; } = [];
}
