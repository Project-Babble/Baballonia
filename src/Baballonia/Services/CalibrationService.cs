using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Baballonia.Contracts;
using Baballonia.Services.Calibration;

namespace Baballonia.Services;

public class CalibrationService : ICalibrationService, IDisposable
{
    private const float AutoCalSeed = 0.5f;
    // Directional tongue channels carry resting residual output while the tongue is inside the mouth.
    // Seeding tongue channels with a higher initial upper bound prevents 2x noise amplification before
    // the user sticks their tongue out, while still letting active poses expand above 0.80.
    private const float TongueAutoCalUpperSeed = 0.80f;
    internal const float TongueAutoCalActiveThreshold = 0.25f;
    private const string ProfilesFileName = "profiles.json";
    private const string ActiveProfileSettingKey = "Calibration_ActiveProfileId";
    private const string MigratedProfileName = "My Calibration";
    private const string DefaultAutoCalProfileName = "Auto-Calibration";

    private static readonly CalibrationParameter DefaultParameter = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    // First come the face channels in model order. The remaining settings
    // include the eye controls persisted by older versions of the app.
    private static readonly string[] FaceExpressionNames = ParameterSenderService.FaceExpressionMap.Keys.ToArray();
    private static readonly string[] ParameterNames =
    [
        .. FaceExpressionNames,
        "LeftEyeX", "LeftEyeY", "LeftEyeLid", "LeftEyeWiden", "LeftEyeBrow",
        "RightEyeX", "RightEyeY", "RightEyeLid", "RightEyeWiden", "RightEyeBrow"
    ];

    private static readonly FrozenDictionary<string, int> ParameterIndices = ParameterNames.Index()
        .ToFrozenDictionary(pair => pair.Item, pair => pair.Index, StringComparer.Ordinal);

    internal static readonly int TongueOutFaceIndex = ParameterIndices["TongueOut"];
    internal static readonly int TongueDirectionalStartFaceIndex = TongueOutFaceIndex + 1;

    private static readonly (int Parameter, int Sample)[] EyeLidExpressions =
    [
        (ParameterIndices["LeftEyeLid"], 2),
        (ParameterIndices["RightEyeLid"], 5)
    ];

    // Writers serialize under _updateGate. Publish complete bounds atomically to
    // readers on the OSC and UI threads, without hashing names for every sample.
    private readonly CalibrationParameter[] _expressionSettings = new CalibrationParameter[ParameterNames.Length];
    // Minimum floors preserved by auto-calibration when starting from a manually tuned profile.
    // ResetAutoCalibration() clears these back to each parameter's Min so fresh auto-cal can expand downward.
    private readonly float[] _autoCalLowerFloors = new float[ParameterNames.Length];

    private readonly ILocalSettingsService _localSettingsService;
    private readonly ProcessingLoopService? _processingLoopService;
    private readonly string? _profilesFilePath;
    private readonly object _updateGate = new();
    private readonly object _saveGate = new();
    private readonly Timer _saveTimer;
    private readonly List<CalibrationProfile> _profiles = [];
    private CalibrationProfile _activeProfile = null!;
    private bool _dirty;
    private volatile bool _disposed;
    private volatile bool _autoCalibrationEnabled;

    public bool AutoCalibrationEnabled
    {
        get => _autoCalibrationEnabled;
        set
        {
            CalibrationProfilesDocument? docSnapshot = null;
            Dictionary<string, CalibrationParameter>? paramSnapshot = null;
            bool profilesChanged = false;
            bool activeChanged = false;

            lock (_updateGate)
            {
                if (_disposed || _autoCalibrationEnabled == value)
                    return;

                if (value && !_activeProfile.IsAutoCalibration)
                {
                    if (SwitchToAutoCalibrationProfileLocked(copyCurrentBounds: true, out var created))
                    {
                        profilesChanged = created;
                        activeChanged = true;
                        paramSnapshot = SnapshotCurrentSettingsLocked();
                        docSnapshot = SnapshotDocumentLocked();
                    }
                }

                _autoCalibrationEnabled = value;
            }

            if (activeChanged && paramSnapshot != null)
                PersistAll(docSnapshot, paramSnapshot, saveActiveProfileId: true);
            else if (!value)
                FlushPendingSettings();

            if (profilesChanged)
                ProfilesChanged?.Invoke();
            if (activeChanged)
                ActiveProfileChanged?.Invoke();
            AutoCalibrationEnabledChanged?.Invoke(value);
        }
    }

    public IReadOnlyList<CalibrationProfileInfo> Profiles
    {
        get
        {
            lock (_updateGate)
            {
                return _profiles.Select(ToInfo).ToArray();
            }
        }
    }

    public CalibrationProfileInfo ActiveProfile
    {
        get
        {
            lock (_updateGate)
            {
                return ToInfo(_activeProfile);
            }
        }
    }

    public event Action? AutoCalibrationReset;
    public event Action<bool>? AutoCalibrationEnabledChanged;
    public event Action? ActiveProfileChanged;
    public event Action? ProfilesChanged;

    public CalibrationService(
        ILocalSettingsService localSettingsService,
        ProcessingLoopService? processingLoopService = null,
        string? profilesDirectory = null)
    {
        _localSettingsService = localSettingsService;
        _processingLoopService = processingLoopService;
        _profilesFilePath = ResolveProfilesFilePath(localSettingsService, profilesDirectory);
        _saveTimer = new Timer(_ => FlushPendingSettings());

        // AppSettingsViewModel is only created when its page is opened.
        _autoCalibrationEnabled = _localSettingsService.ReadSetting("AppSettings_AutoCalibrationEnabled", false);
        Load();
        if (_processingLoopService != null)
            _processingLoopService.ExpressionChangeEvent += UpdateAutoCalibration;
    }

    private static string? ResolveProfilesFilePath(ILocalSettingsService localSettingsService, string? profilesDirectory)
    {
        if (!string.IsNullOrWhiteSpace(profilesDirectory))
            return Path.Combine(profilesDirectory, ProfilesFileName);

        if (localSettingsService is LocalSettingsService concrete)
        {
            if (concrete.UsesDefaultLocation)
                return Path.Combine(Utils.ProfilesDirectory, ProfilesFileName);

            var dir = Path.GetDirectoryName(concrete.SettingsFilePath);
            if (!string.IsNullOrEmpty(dir))
                return Path.Combine(dir, "Profiles", ProfilesFileName);
        }

        // Mock / custom ILocalSettingsService (e.g. unit tests) stays in-memory unless a directory was requested.
        return null;
    }

    public void UpdateAutoCalibration(ProcessingLoopService.Expressions expressions)
    {
        if (!_autoCalibrationEnabled || _disposed)
            return;

        if (!NeedsExpansion(expressions))
            return;

        lock (_updateGate)
        {
            if (!_autoCalibrationEnabled || _disposed)
                return;

            bool changed = false;
            if (expressions.FaceExpression is { } face)
            {
                var count = Math.Min(FaceExpressionNames.Length, face.Length);
                var tongueActive = IsTongueActive(face);
                for (int i = 0; i < count; i++)
                {
                    if (i >= TongueDirectionalStartFaceIndex && !tongueActive)
                        continue;
                    changed |= ExpandRange(i, face[i]);
                }
            }

            if (expressions.EyeExpression is { } eye)
            {
                foreach (var (parameter, index) in EyeLidExpressions)
                    if (index < eye.Length)
                        changed |= ExpandRange(parameter, eye[index]);
            }

            // Keep JSON serialization off both inference threads. A steady stream of changes
            // must not keep postponing the save indefinitely.
            if (changed && !_dirty)
            {
                _dirty = true;
                _saveTimer.Change(TimeSpan.FromSeconds(4), Timeout.InfiniteTimeSpan);
            }
        }
    }

    private bool NeedsExpansion(ProcessingLoopService.Expressions expressions)
    {
        if (expressions.FaceExpression is { } face)
        {
            var count = Math.Min(FaceExpressionNames.Length, face.Length);
            var tongueActive = IsTongueActive(face);
            for (int i = 0; i < count; i++)
            {
                if (i >= TongueDirectionalStartFaceIndex && !tongueActive)
                    continue;
                var sample = face[i];
                if (!float.IsFinite(sample))
                    continue;
                var current = Volatile.Read(ref _expressionSettings[i]);
                var effectiveLower = Math.Max(sample, Volatile.Read(ref _autoCalLowerFloors[i]));
                if (!(effectiveLower >= current.Lower && sample <= current.Upper))
                    return true;
            }
        }

        if (expressions.EyeExpression is { } eye)
        {
            foreach (var (parameter, index) in EyeLidExpressions)
            {
                if (index >= eye.Length)
                    continue;
                var sample = eye[index];
                if (!float.IsFinite(sample))
                    continue;
                var current = Volatile.Read(ref _expressionSettings[parameter]);
                var effectiveLower = Math.Max(sample, Volatile.Read(ref _autoCalLowerFloors[parameter]));
                if (!(effectiveLower >= current.Lower && sample <= current.Upper))
                    return true;
            }
        }

        return false;
    }

    private bool ExpandRange(int index, float sample)
    {
        var current = _expressionSettings[index];
        if (!float.IsFinite(sample))
            return false;

        var floor = _autoCalLowerFloors[index];
        var nextLower = Math.Min(Math.Max(sample, floor), current.Lower);
        var nextUpper = Math.Max(sample, current.Upper);
        if (nextLower == current.Lower && nextUpper == current.Upper)
            return false;

        Volatile.Write(ref _expressionSettings[index], new CalibrationParameter(
            nextLower, nextUpper, current.Min, current.Max));
        return true;
    }

    public void SetExpression(string expression, float value)
    {
        if (string.IsNullOrEmpty(expression) || !float.IsFinite(value))
            return;

        var span = expression.AsSpan();
        var isUpper = span.EndsWith("Upper", StringComparison.Ordinal);
        if (!isUpper && !span.EndsWith("Lower", StringComparison.Ordinal))
            return;

        if (!ParameterIndices.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(span[..^5], out var index))
            return;

        lock (_updateGate)
        {
            if (_disposed)
                return;

            var current = _expressionSettings[index];
            if ((isUpper ? current.Upper : current.Lower) == value)
                return;

            var updated = new CalibrationParameter(
                isUpper ? current.Lower : value, isUpper ? value : current.Upper, current.Min, current.Max);
            Volatile.Write(ref _expressionSettings[index], updated);
            if (!isUpper)
                Volatile.Write(ref _autoCalLowerFloors[index], ComputeAutoCalLowerFloor(updated));
            _dirty = true;
        }
        FlushPendingSettings();
    }

    internal int GetParameterIndex(string name) =>
        ParameterIndices.TryGetValue(name, out var index) ? index : -1;

    internal CalibrationParameter GetExpressionSettingsByIndex(int index) =>
        (uint)index < (uint)_expressionSettings.Length
            ? Volatile.Read(ref _expressionSettings[index])
            : DefaultParameter;

    public CalibrationParameter GetExpressionSettings(string parameterName)
    {
        return ParameterIndices.TryGetValue(parameterName, out var index) ?
            Volatile.Read(ref _expressionSettings[index]) :
            DefaultParameter;
    }

    public float GetExpressionSetting(string expression)
    {
        if (string.IsNullOrEmpty(expression))
            return 0;

        var span = expression.AsSpan();
        bool isUpper;
        if (span.EndsWith("Upper", StringComparison.Ordinal))
            isUpper = true;
        else if (span.EndsWith("Lower", StringComparison.Ordinal))
            isUpper = false;
        else
            return 0;

        var parameterName = span[..^5]; // Remove "Upper"/"Lower", both 5 letters in size :3
        if (!ParameterIndices.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(parameterName, out var index))
            return 0;

        var currentSettings = Volatile.Read(ref _expressionSettings[index]);
        return isUpper ? currentSettings.Upper : currentSettings.Lower;
    }

    public CalibrationProfileInfo SelectProfile(string profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId))
            throw new ArgumentException("Profile ID cannot be empty.", nameof(profileId));

        FlushPendingSettings();

        CalibrationProfileInfo selected;
        Dictionary<string, CalibrationParameter> snapshot;
        CalibrationProfilesDocument? docSnapshot;
        bool profilesChanged = false;

        lock (_updateGate)
        {
            if (_disposed)
                return ToInfo(_activeProfile);

            var target = _profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.Ordinal));
            if (target == null)
                throw new KeyNotFoundException($"Calibration profile '{profileId}' was not found.");

            if (ReferenceEquals(target, _activeProfile))
                return ToInfo(_activeProfile);

            _activeProfile = target;
            ApplyParametersLocked(target.Parameters);

            // When Auto-Calibration is already running, fork a working copy from the selected
            // manual profile so its saved bounds stay intact while preserving its lower floors.
            if (_autoCalibrationEnabled && !target.IsAutoCalibration)
            {
                SwitchToAutoCalibrationProfileLocked(copyCurrentBounds: true, out profilesChanged);
            }

            snapshot = SnapshotCurrentSettingsLocked();
            docSnapshot = SnapshotDocumentLocked();
            selected = ToInfo(_activeProfile);
        }

        PersistAll(docSnapshot, snapshot, saveActiveProfileId: true);
        if (profilesChanged)
            ProfilesChanged?.Invoke();
        ActiveProfileChanged?.Invoke();
        return selected;
    }

    public CalibrationProfileInfo CreateProfile(string name, bool copyFromCurrent = false)
    {
        var normalized = NormalizeName(name);
        FlushPendingSettings();

        CalibrationProfileInfo created;
        Dictionary<string, CalibrationParameter> snapshot;
        CalibrationProfilesDocument? docSnapshot;

        lock (_updateGate)
        {
            if (_disposed)
                return ToInfo(_activeProfile);

            var uniqueName = MakeUniqueNameLocked(normalized);
            var parameters = copyFromCurrent
                ? SnapshotCurrentSettingsLocked()
                : CreateFactoryDefaultParameters();
            var eyeModel = copyFromCurrent
                ? NormalizeEyeModelPath(_activeProfile.EyeModelPath)
                : EyePipelineManager.DefaultEyeModelName;

            var profile = new CalibrationProfile
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = uniqueName,
                IsBuiltIn = false,
                EyeModelPath = eyeModel,
                Parameters = parameters,
                UpdatedUtc = DateTime.UtcNow
            };

            _profiles.Add(profile);
            _activeProfile = profile;
            ApplyParametersLocked(profile.Parameters);
            snapshot = SnapshotCurrentSettingsLocked();
            docSnapshot = SnapshotDocumentLocked();
            created = ToInfo(profile);
        }

        PersistAll(docSnapshot, snapshot, saveActiveProfileId: true);
        ProfilesChanged?.Invoke();
        ActiveProfileChanged?.Invoke();
        return created;
    }

    public CalibrationProfileInfo DuplicateProfile(string sourceProfileId, string? newName = null)
    {
        if (string.IsNullOrWhiteSpace(sourceProfileId))
            throw new ArgumentException("Source profile ID cannot be empty.", nameof(sourceProfileId));

        FlushPendingSettings();

        CalibrationProfileInfo duplicated;
        Dictionary<string, CalibrationParameter> snapshot;
        CalibrationProfilesDocument? docSnapshot;

        lock (_updateGate)
        {
            if (_disposed)
                return ToInfo(_activeProfile);

            var source = _profiles.FirstOrDefault(p => string.Equals(p.Id, sourceProfileId, StringComparison.Ordinal))
                ?? throw new KeyNotFoundException($"Calibration profile '{sourceProfileId}' was not found.");

            var baseName = string.IsNullOrWhiteSpace(newName)
                ? $"{source.Name} (Copy)"
                : NormalizeName(newName);

            var cloneParameters = ReferenceEquals(source, _activeProfile)
                ? SnapshotCurrentSettingsLocked()
                : CloneParameters(source.Parameters);

            var clone = new CalibrationProfile
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = MakeUniqueNameLocked(baseName),
                IsBuiltIn = false,
                EyeModelPath = NormalizeEyeModelPath(source.EyeModelPath),
                Parameters = cloneParameters,
                UpdatedUtc = DateTime.UtcNow
            };

            _profiles.Add(clone);
            _activeProfile = clone;
            ApplyParametersLocked(clone.Parameters);
            snapshot = SnapshotCurrentSettingsLocked();
            docSnapshot = SnapshotDocumentLocked();
            duplicated = ToInfo(clone);
        }

        PersistAll(docSnapshot, snapshot, saveActiveProfileId: true);
        ProfilesChanged?.Invoke();
        ActiveProfileChanged?.Invoke();
        return duplicated;
    }

    public CalibrationProfileInfo RenameProfile(string profileId, string newName)
    {
        if (string.IsNullOrWhiteSpace(profileId))
            throw new ArgumentException("Profile ID cannot be empty.", nameof(profileId));

        var normalized = NormalizeName(newName);
        CalibrationProfileInfo renamed;
        CalibrationProfilesDocument? docSnapshot;
        bool wasActive;

        lock (_updateGate)
        {
            if (_disposed)
                return ToInfo(_activeProfile);

            var target = _profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.Ordinal))
                ?? throw new KeyNotFoundException($"Calibration profile '{profileId}' was not found.");

            if (target.IsBuiltIn)
                throw new InvalidOperationException("The built-in Generic Default profile cannot be renamed.");

            if (!string.Equals(target.Name, normalized, StringComparison.Ordinal))
            {
                target.Name = MakeUniqueNameLocked(normalized, excludeId: target.Id);
                target.UpdatedUtc = DateTime.UtcNow;
            }

            wasActive = ReferenceEquals(target, _activeProfile);
            docSnapshot = SnapshotDocumentLocked();
            renamed = ToInfo(target);
        }

        PersistDocumentOnly(docSnapshot);
        ProfilesChanged?.Invoke();
        if (wasActive)
            ActiveProfileChanged?.Invoke();
        return renamed;
    }

    public bool DeleteProfile(string profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId))
            return false;

        FlushPendingSettings();

        bool activeChanged = false;
        Dictionary<string, CalibrationParameter>? snapshot = null;
        CalibrationProfilesDocument? docSnapshot;

        lock (_updateGate)
        {
            if (_disposed)
                return false;

            var target = _profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.Ordinal));
            if (target == null || target.IsBuiltIn)
                return false;

            _profiles.Remove(target);
            if (ReferenceEquals(_activeProfile, target))
            {
                _activeProfile = EnsureGenericDefaultLocked();
                ApplyParametersLocked(_activeProfile.Parameters);
                snapshot = SnapshotCurrentSettingsLocked();
                activeChanged = true;
            }

            docSnapshot = SnapshotDocumentLocked();
        }

        if (activeChanged && snapshot != null)
            PersistAll(docSnapshot, snapshot, saveActiveProfileId: true);
        else
            PersistDocumentOnly(docSnapshot);

        ProfilesChanged?.Invoke();
        if (activeChanged)
            ActiveProfileChanged?.Invoke();
        return true;
    }

    public void SetActiveProfileEyeModel(string? eyeModelPath)
    {
        var normalized = NormalizeEyeModelPath(eyeModelPath);
        CalibrationProfilesDocument? docSnapshot;
        bool changed;

        lock (_updateGate)
        {
            if (_disposed)
                return;

            changed = !string.Equals(NormalizeEyeModelPath(_activeProfile.EyeModelPath), normalized, StringComparison.Ordinal);
            if (!changed)
                return;

            _activeProfile.EyeModelPath = normalized;
            _activeProfile.UpdatedUtc = DateTime.UtcNow;
            docSnapshot = SnapshotDocumentLocked();
        }

        PersistDocumentOnly(docSnapshot);
        ProfilesChanged?.Invoke();
        ActiveProfileChanged?.Invoke();
    }

    public void ResetActiveProfileToGenericDefault()
    {
        Dictionary<string, CalibrationParameter> snapshot;
        CalibrationProfilesDocument? docSnapshot;

        lock (_updateGate)
        {
            if (_disposed)
                return;

            var defaults = CreateFactoryDefaultParameters();
            ApplyParametersLocked(defaults);
            _activeProfile.Parameters = defaults;
            _activeProfile.EyeModelPath = EyePipelineManager.DefaultEyeModelName;
            _activeProfile.UpdatedUtc = DateTime.UtcNow;
            _dirty = false;
            _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
            snapshot = SnapshotCurrentSettingsLocked();
            docSnapshot = SnapshotDocumentLocked();
        }

        PersistAll(docSnapshot, snapshot, saveActiveProfileId: false);
        ProfilesChanged?.Invoke();
        ActiveProfileChanged?.Invoke();
    }

    public void FlushPendingSettings()
    {
        // Serialize snapshots in order, allowing workers to update ranges while a save runs.
        lock (_saveGate)
        {
            Dictionary<string, CalibrationParameter> snapshot;
            CalibrationProfilesDocument? docSnapshot;
            lock (_updateGate)
            {
                if (!_dirty) return;

                _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
                _dirty = false;
                snapshot = SnapshotCurrentSettingsLocked();
                _activeProfile.Parameters = CloneParameters(snapshot);
                _activeProfile.UpdatedUtc = DateTime.UtcNow;
                docSnapshot = SnapshotDocumentLocked();
            }

            WriteProfilesDocument(docSnapshot);
            _localSettingsService.SaveSetting("CalibrationParams", snapshot);
        }
    }

    private void PersistAll(
        CalibrationProfilesDocument? docSnapshot,
        Dictionary<string, CalibrationParameter> snapshot,
        bool saveActiveProfileId)
    {
        lock (_saveGate)
        {
            WriteProfilesDocument(docSnapshot);
            _localSettingsService.SaveSetting("CalibrationParams", snapshot);
            if (saveActiveProfileId && docSnapshot != null)
                _localSettingsService.SaveSetting(ActiveProfileSettingKey, docSnapshot.ActiveProfileId);
        }
    }

    private void PersistDocumentOnly(CalibrationProfilesDocument? docSnapshot)
    {
        lock (_saveGate)
        {
            WriteProfilesDocument(docSnapshot);
        }
    }

    private void WriteProfilesDocument(CalibrationProfilesDocument? doc)
    {
        if (doc == null || string.IsNullOrEmpty(_profilesFilePath))
            return;

        try
        {
            var json = JsonSerializer.Serialize(doc, JsonOptions);
            LocalSettingsService.WriteAllTextAtomic(_profilesFilePath, json);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Could not save calibration profiles to {0}: {1}", _profilesFilePath, ex.Message);
        }
    }

    private CalibrationProfilesDocument? TryLoadProfilesDocument()
    {
        if (string.IsNullOrEmpty(_profilesFilePath))
            return null;

        if (TryReadDocument(_profilesFilePath, out var loaded))
            return loaded;

        var backupPath = _profilesFilePath + ".bak";
        if (TryReadDocument(backupPath, out var recovered))
        {
            try { File.Copy(backupPath, _profilesFilePath, overwrite: true); }
            catch { }
            return recovered;
        }

        return null;
    }

    private static bool TryReadDocument(string path, out CalibrationProfilesDocument? document)
    {
        document = null;
        if (!File.Exists(path))
            return false;

        try
        {
            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
                return false;

            var parsed = JsonSerializer.Deserialize<CalibrationProfilesDocument>(json);
            if (parsed?.Profiles == null || parsed.Profiles.Count == 0)
                return false;

            document = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void Load()
    {
        var savedParams = _localSettingsService.ReadSetting<ConcurrentDictionary<string, CalibrationParameter>?>("CalibrationParams");
        var savedEyeModel = _localSettingsService.ReadSetting<string>("EyeHome_EyeModel", EyePipelineManager.DefaultEyeModelName);
        var loadedDoc = TryLoadProfilesDocument();

        CalibrationProfilesDocument? docToPersist = null;
        Dictionary<string, CalibrationParameter>? syncParamsToLocal = null;
        string? syncEyeModelToLocal = null;

        lock (_updateGate)
        {
            _profiles.Clear();

            if (loadedDoc != null)
            {
                foreach (var profile in loadedDoc.Profiles)
                {
                    if (string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.Name))
                        continue;

                    profile.Parameters = NormalizeParameters(profile.Parameters);
                    profile.EyeModelPath = NormalizeEyeModelPath(profile.EyeModelPath);
                    if (string.Equals(profile.Id, CalibrationProfile.GenericDefaultId, StringComparison.Ordinal))
                    {
                        profile.IsBuiltIn = true;
                        profile.Name = CalibrationProfile.GenericDefaultName;
                    }
                    _profiles.Add(profile);
                }

                var genericDefault = EnsureGenericDefaultLocked();
                var activeId = loadedDoc.ActiveProfileId;
                _activeProfile = _profiles.FirstOrDefault(p => string.Equals(p.Id, activeId, StringComparison.Ordinal))
                    ?? genericDefault;

                ApplyParametersLocked(_activeProfile.Parameters);

                // If LocalSettings.json was wiped or replaced with factory defaults during an update
                // while profiles.json survived, restore CalibrationParams and EyeModelPath from the active profile.
                var localMissingOrFactory = savedParams == null || savedParams.IsEmpty || !HasCustomParameters(savedParams);
                if (localMissingOrFactory && (HasCustomParameters(_activeProfile.Parameters) || savedParams == null || savedParams.IsEmpty))
                    syncParamsToLocal = SnapshotCurrentSettingsLocked();

                if (localMissingOrFactory && IsDefaultEyeModel(savedEyeModel) && !IsDefaultEyeModel(_activeProfile.EyeModelPath))
                    syncEyeModelToLocal = _activeProfile.EyeModelPath;
            }
            else
            {
                var genericDefault = new CalibrationProfile
                {
                    Id = CalibrationProfile.GenericDefaultId,
                    Name = CalibrationProfile.GenericDefaultName,
                    IsBuiltIn = true,
                    EyeModelPath = EyePipelineManager.DefaultEyeModelName,
                    Parameters = CreateFactoryDefaultParameters(),
                    UpdatedUtc = DateTime.UtcNow
                };
                _profiles.Add(genericDefault);

                var normalizedSaved = NormalizeParameters(savedParams);
                var hasCustomBounds = HasCustomParameters(savedParams);
                var hasCustomEyeModel = !IsDefaultEyeModel(savedEyeModel);

                if (hasCustomBounds || hasCustomEyeModel)
                {
                    // Preserve existing user calibration in a dedicated profile on first upgrade,
                    // keeping Generic Default clean and always one click away.
                    var migrated = new CalibrationProfile
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Name = MigratedProfileName,
                        IsBuiltIn = false,
                        EyeModelPath = NormalizeEyeModelPath(savedEyeModel),
                        Parameters = normalizedSaved,
                        UpdatedUtc = DateTime.UtcNow
                    };
                    _profiles.Add(migrated);
                    _activeProfile = migrated;
                    ApplyParametersLocked(migrated.Parameters);
                }
                else
                {
                    _activeProfile = genericDefault;
                    ApplyParametersLocked(normalizedSaved);
                    _activeProfile.Parameters = SnapshotCurrentSettingsLocked();
                }

                docToPersist = SnapshotDocumentLocked();
            }
        }

        if (docToPersist != null)
            PersistDocumentOnly(docToPersist);

        if (syncParamsToLocal != null)
            _localSettingsService.SaveSetting("CalibrationParams", syncParamsToLocal);

        if (!string.IsNullOrEmpty(syncEyeModelToLocal))
            _localSettingsService.SaveSetting("EyeHome_EyeModel", syncEyeModelToLocal);
    }

    private CalibrationProfile EnsureGenericDefaultLocked()
    {
        var existingIndex = _profiles.FindIndex(p => string.Equals(p.Id, CalibrationProfile.GenericDefaultId, StringComparison.Ordinal));
        if (existingIndex >= 0)
        {
            var existing = _profiles[existingIndex];
            existing.IsBuiltIn = true;
            existing.Name = CalibrationProfile.GenericDefaultName;
            if (existingIndex != 0)
            {
                _profiles.RemoveAt(existingIndex);
                _profiles.Insert(0, existing);
            }
            return existing;
        }

        var genericDefault = new CalibrationProfile
        {
            Id = CalibrationProfile.GenericDefaultId,
            Name = CalibrationProfile.GenericDefaultName,
            IsBuiltIn = true,
            EyeModelPath = EyePipelineManager.DefaultEyeModelName,
            Parameters = CreateFactoryDefaultParameters(),
            UpdatedUtc = DateTime.UtcNow
        };
        _profiles.Insert(0, genericDefault);
        return genericDefault;
    }

    private void ApplyParametersLocked(IReadOnlyDictionary<string, CalibrationParameter>? parameters)
    {
        for (int i = 0; i < ParameterNames.Length; i++)
        {
            var name = ParameterNames[i];
            var param = parameters != null && parameters.TryGetValue(name, out var found) && found != null
                ? new CalibrationParameter(found.Lower, found.Upper, found.Min, found.Max)
                : CreateFactoryDefaultParameter(name);
            Volatile.Write(ref _expressionSettings[i], param);
            Volatile.Write(ref _autoCalLowerFloors[i], ComputeAutoCalLowerFloor(param));
        }
    }

    private static bool IsTongueActive(float[] face) =>
        face.Length > TongueOutFaceIndex &&
        float.IsFinite(face[TongueOutFaceIndex]) &&
        face[TongueOutFaceIndex] >= TongueAutoCalActiveThreshold;

    private bool SwitchToAutoCalibrationProfileLocked(bool copyCurrentBounds, out bool created)
    {
        created = false;
        if (_activeProfile.IsAutoCalibration)
            return false;

        var source = _activeProfile;
        source.Parameters = SnapshotCurrentSettingsLocked();

        var desiredName = source.IsBuiltIn
            ? DefaultAutoCalProfileName
            : $"{source.Name} (Auto-Cal)";

        var existing = _profiles.FirstOrDefault(p =>
            p.IsAutoCalibration &&
            (string.Equals(p.AutoCalSourceProfileId, source.Id, StringComparison.Ordinal) ||
             string.Equals(p.Name, desiredName, StringComparison.OrdinalIgnoreCase)));

        if (existing != null)
        {
            existing.AutoCalSourceProfileId = source.Id;
            existing.EyeModelPath = NormalizeEyeModelPath(source.EyeModelPath);
            if (copyCurrentBounds)
                existing.Parameters = CloneParameters(source.Parameters);
            existing.UpdatedUtc = DateTime.UtcNow;
            _activeProfile = existing;
            ApplyParametersLocked(existing.Parameters);
            return true;
        }

        var working = new CalibrationProfile
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = MakeUniqueNameLocked(desiredName),
            IsBuiltIn = false,
            IsAutoCalibration = true,
            AutoCalSourceProfileId = source.Id,
            EyeModelPath = NormalizeEyeModelPath(source.EyeModelPath),
            Parameters = copyCurrentBounds ? CloneParameters(source.Parameters) : CreateFactoryDefaultParameters(),
            UpdatedUtc = DateTime.UtcNow
        };
        _profiles.Add(working);
        _activeProfile = working;
        ApplyParametersLocked(working.Parameters);
        created = true;
        return true;
    }

    private static float ComputeAutoCalLowerFloor(CalibrationParameter param)
    {
        // An unfinished auto-calibration seed ([0.5, 0.5] or tongue [0.5, 0.8]) must expand freely down to Min.
        // Any other configured Lower bound (e.g. a user's manual rest deadzone in a profile)
        // acts as a floor so auto-calibration cannot wipe it down to 0.
        if (MathF.Abs(param.Lower - AutoCalSeed) < 1e-5f &&
            (MathF.Abs(param.Upper - AutoCalSeed) < 1e-5f ||
             MathF.Abs(param.Upper - TongueAutoCalUpperSeed) < 1e-5f))
            return param.Min;

        return Math.Clamp(param.Lower, param.Min, param.Max);
    }

    private Dictionary<string, CalibrationParameter> SnapshotCurrentSettingsLocked()
    {
        var snapshot = new Dictionary<string, CalibrationParameter>(ParameterNames.Length, StringComparer.Ordinal);
        for (int i = 0; i < ParameterNames.Length; i++)
        {
            var p = _expressionSettings[i];
            snapshot.Add(ParameterNames[i], new CalibrationParameter(p.Lower, p.Upper, p.Min, p.Max));
        }
        return snapshot;
    }

    private CalibrationProfilesDocument? SnapshotDocumentLocked()
    {
        if (string.IsNullOrEmpty(_profilesFilePath))
            return null;

        return new CalibrationProfilesDocument
        {
            Version = 1,
            ActiveProfileId = _activeProfile.Id,
            Profiles = _profiles.Select(p => new CalibrationProfile
            {
                Id = p.Id,
                Name = p.Name,
                IsBuiltIn = p.IsBuiltIn,
                IsAutoCalibration = p.IsAutoCalibration,
                AutoCalSourceProfileId = p.AutoCalSourceProfileId,
                EyeModelPath = p.EyeModelPath,
                Parameters = CloneParameters(p.Parameters),
                UpdatedUtc = p.UpdatedUtc
            }).ToList()
        };
    }

    private static Dictionary<string, CalibrationParameter> CreateFactoryDefaultParameters()
    {
        var defaults = new Dictionary<string, CalibrationParameter>(ParameterNames.Length, StringComparer.Ordinal);
        for (int i = 0; i < ParameterNames.Length; i++)
        {
            var name = ParameterNames[i];
            defaults.Add(name, CreateFactoryDefaultParameter(name));
        }
        return defaults;
    }

    private static CalibrationParameter CreateFactoryDefaultParameter(string name) =>
        // Preserve the original defaults. The right axes were also in the
        // old face map, so their effective default range was [0, 1].
        name is "LeftEyeX" or "LeftEyeY"
            ? new CalibrationParameter(-1f, 1f, -1f, 1f)
            : new CalibrationParameter();

    private static Dictionary<string, CalibrationParameter> NormalizeParameters(
        IReadOnlyDictionary<string, CalibrationParameter>? source)
    {
        var result = new Dictionary<string, CalibrationParameter>(ParameterNames.Length, StringComparer.Ordinal);
        for (int i = 0; i < ParameterNames.Length; i++)
        {
            var name = ParameterNames[i];
            result.Add(name, source != null && source.TryGetValue(name, out var found) && found != null
                ? new CalibrationParameter(found.Lower, found.Upper, found.Min, found.Max)
                : CreateFactoryDefaultParameter(name));
        }
        return result;
    }

    private static Dictionary<string, CalibrationParameter> CloneParameters(
        IReadOnlyDictionary<string, CalibrationParameter> source)
    {
        var clone = new Dictionary<string, CalibrationParameter>(source.Count, StringComparer.Ordinal);
        foreach (var (key, value) in source)
        {
            clone[key] = value != null
                ? new CalibrationParameter(value.Lower, value.Upper, value.Min, value.Max)
                : CreateFactoryDefaultParameter(key);
        }
        return clone;
    }

    private static bool HasCustomParameters(IReadOnlyDictionary<string, CalibrationParameter>? parameters)
    {
        if (parameters == null || parameters.Count == 0)
            return false;

        foreach (var name in ParameterNames)
        {
            if (!parameters.TryGetValue(name, out var param) || param == null)
                continue;

            // Default LocalSettings.json ships RightEyeX/RightEyeY as [-1, 1] while older code used [0, 1].
            if (name is "LeftEyeX" or "LeftEyeY" or "RightEyeX" or "RightEyeY")
            {
                bool isSignedDefault = MathF.Abs(param.Lower - (-1f)) < 1e-5f && MathF.Abs(param.Upper - 1f) < 1e-5f;
                bool isUnitDefault = MathF.Abs(param.Lower) < 1e-5f && MathF.Abs(param.Upper - 1f) < 1e-5f;
                if (!isSignedDefault && !isUnitDefault)
                    return true;
                continue;
            }

            if (MathF.Abs(param.Lower) > 1e-5f || MathF.Abs(param.Upper - 1f) > 1e-5f)
                return true;
        }

        return false;
    }

    private static bool IsDefaultEyeModel(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return true;

        var trimmed = path.Trim();
        if (string.Equals(trimmed, EyePipelineManager.DefaultEyeModelName, StringComparison.OrdinalIgnoreCase))
            return true;

        var bundled = Path.Combine(AppContext.BaseDirectory, EyePipelineManager.DefaultEyeModelName);
        return string.Equals(trimmed, bundled, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeEyeModelPath(string? path) =>
        IsDefaultEyeModel(path) ? EyePipelineManager.DefaultEyeModelName : path!.Trim();

    private static string NormalizeName(string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new ArgumentException("Profile name cannot be empty.", nameof(name));
        return trimmed.Length > 64 ? trimmed[..64] : trimmed;
    }

    private string MakeUniqueNameLocked(string desiredName, string? excludeId = null)
    {
        bool Exists(string candidate) => _profiles.Any(p =>
            !string.Equals(p.Id, excludeId, StringComparison.Ordinal) &&
            string.Equals(p.Name, candidate, StringComparison.OrdinalIgnoreCase));

        if (!Exists(desiredName))
            return desiredName;

        for (int suffix = 2; suffix < 1000; suffix++)
        {
            var candidate = $"{desiredName} ({suffix})";
            if (!Exists(candidate))
                return candidate;
        }

        return $"{desiredName} ({Guid.NewGuid().ToString("N")[..4]})";
    }

    private static CalibrationProfileInfo ToInfo(CalibrationProfile profile) =>
        new(profile.Id, profile.Name, profile.IsBuiltIn, profile.EyeModelPath, profile.UpdatedUtc, profile.IsAutoCalibration);

    public void ResetValues() => ResetBounds(lower: true, upper: true);
    public void ResetMinimums() => ResetBounds(lower: true, upper: false);
    public void ResetMaximums() => ResetBounds(lower: false, upper: true);

    private void ResetBounds(bool lower, bool upper)
    {
        lock (_updateGate)
        {
            if (_disposed) return;
            for (int i = 0; i < _expressionSettings.Length; i++)
            {
                var current = _expressionSettings[i];
                var updated = new CalibrationParameter(
                    lower ? current.Min : current.Lower, upper ? current.Max : current.Upper, current.Min, current.Max);
                Volatile.Write(ref _expressionSettings[i], updated);
                if (lower)
                    Volatile.Write(ref _autoCalLowerFloors[i], current.Min);
            }
            _dirty = true;
        }
        FlushPendingSettings();
    }

    public void ResetAutoCalibration()
    {
        bool profilesChanged = false;
        bool activeChanged = false;
        CalibrationProfilesDocument? docSnapshot = null;
        Dictionary<string, CalibrationParameter>? paramSnapshot = null;

        lock (_updateGate)
        {
            if (_disposed) return;

            // Never wipe a saved manual profile or Generic Default in place; switch to a dedicated Auto-Cal profile first.
            if (!_activeProfile.IsAutoCalibration)
            {
                activeChanged = SwitchToAutoCalibrationProfileLocked(copyCurrentBounds: true, out profilesChanged);
            }

            for (int i = 0; i < FaceExpressionNames.Length; i++)
                SeedRange(i);

            foreach (var (parameter, _) in EyeLidExpressions)
                SeedRange(parameter);

            if (activeChanged)
            {
                _dirty = false;
                _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
                paramSnapshot = SnapshotCurrentSettingsLocked();
                _activeProfile.Parameters = CloneParameters(paramSnapshot);
                _activeProfile.UpdatedUtc = DateTime.UtcNow;
                docSnapshot = SnapshotDocumentLocked();
            }
            else
            {
                _dirty = true;
            }
        }

        if (activeChanged && paramSnapshot != null)
            PersistAll(docSnapshot, paramSnapshot, saveActiveProfileId: true);
        else
            FlushPendingSettings();

        if (profilesChanged)
            ProfilesChanged?.Invoke();
        if (activeChanged)
            ActiveProfileChanged?.Invoke();
        AutoCalibrationReset?.Invoke();
    }

    private void SeedRange(int index)
    {
        var current = _expressionSettings[index];
        var upperSeed = index >= TongueOutFaceIndex && index < FaceExpressionNames.Length
            ? TongueAutoCalUpperSeed
            : AutoCalSeed;
        Volatile.Write(ref _expressionSettings[index], new CalibrationParameter(AutoCalSeed, upperSeed, current.Min, current.Max));
        Volatile.Write(ref _autoCalLowerFloors[index], current.Min);
    }

    public void Dispose()
    {
        lock (_updateGate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        if (_processingLoopService != null)
            _processingLoopService.ExpressionChangeEvent -= UpdateAutoCalibration;
        FlushPendingSettings();
        _saveTimer.Dispose();
    }
}
