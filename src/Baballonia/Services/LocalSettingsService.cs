using Baballonia.Contracts;
using Baballonia.Helpers;
using Baballonia.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;

namespace Baballonia.Services;

/// <summary>
/// Persists application settings to LocalSettings.json.
/// Incorporates atomic writes and corruption-safe recovery from origin/expr-opt (commit 37d2d2c by dan2wik).
/// </summary>
public class LocalSettingsService : ILocalSettingsService, IDisposable
{
    public static readonly string DefaultApplicationDataFolder = Utils.IsSupportedDesktopOS ? "ApplicationData" : "";
    public const string DefaultLocalSettingsFile = "LocalSettings.json";

    private static readonly JsonSerializerOptions JsonSerializerOptions = new()
    {
        WriteIndented = true
    };

    private static readonly ConcurrentDictionary<Type, (PropertyInfo Property, SavedSettingAttribute Attribute)[]> SavedPropertiesCache = new();

    private readonly string _localApplicationData = Utils.PersistentDataDirectory;
    private readonly string _localSettingsFile;
    internal string SettingsFilePath => _localSettingsFile;
    internal bool UsesDefaultLocation { get; }

    private ConcurrentDictionary<string, JsonElement> _settings;
    private long _revision;
    private int _dirty;
    internal long Revision => Volatile.Read(ref _revision);
    internal event Action? SettingsChanged;
    private readonly DebounceFunction _debouncedSave;
    private readonly object _saveLock = new();

    // Set when the file existed but couldn't be read (e.g. transiently locked): we run on an in-memory
    // config this session and refuse to write, rather than overwrite a possibly-good file with empty.
    private bool _saveBlocked;

    private readonly ILogger<LocalSettingsService> _logger;

    public LocalSettingsService(IOptions<LocalSettingsOptions> options, ILogger<LocalSettingsService> logger)
    {
        _logger = logger;
        var opt = options.Value;

        var applicationDataFolder =
            Path.Combine(_localApplicationData, opt.ApplicationDataFolder ?? DefaultApplicationDataFolder);
        UsesDefaultLocation = string.IsNullOrEmpty(opt.LocalSettingsFile) && string.IsNullOrEmpty(opt.ApplicationDataFolder);
        _localSettingsFile = opt.LocalSettingsFile ?? Path.Combine(applicationDataFolder, DefaultLocalSettingsFile);

        _debouncedSave = new DebounceFunction(() =>
        {
            try
            {
                PersistSettings();
            }
            catch (Exception e)
            {
                logger.LogError("Could not save settings file: {}", e);
            }
        }, 2000);

        _settings = new ConcurrentDictionary<string, JsonElement>();

        Initialize();
    }

    private void Initialize()
    {
        var outcome = TryLoad(_localSettingsFile, out var loaded);
        if (outcome == LoadOutcome.Loaded)
        {
            _settings = loaded ?? new ConcurrentDictionary<string, JsonElement>();
            return;
        }

        // The file is missing or unreadable/corrupt. Recover the last-known-good backup if we have one.
        if (TryLoad(_localSettingsFile + ".bak", out var fromBackup) == LoadOutcome.Loaded)
        {
            _settings = fromBackup!;
            _logger.LogWarning("Settings file was {Outcome}; recovered from backup", outcome);
            try { File.Copy(_localSettingsFile + ".bak", _localSettingsFile, overwrite: true); }
            catch (Exception e) { _logger.LogError("Could not restore settings from backup: {}", e.Message); }
            return;
        }

        if (outcome == LoadOutcome.Missing)
        {
            _settings = new ConcurrentDictionary<string, JsonElement>();
            return;
        }

        _settings = new ConcurrentDictionary<string, JsonElement>();

        if (outcome == LoadOutcome.Corrupt)
        {
            // Confirmed-bad content with no usable backup: set it aside for recovery, then start fresh.
            try { File.Move(_localSettingsFile, _localSettingsFile + ".bad", overwrite: true); }
            catch (Exception e) { _logger.LogError("Could not set aside corrupt settings file: {}", e.Message); }
            _logger.LogError("Settings file was corrupt; kept a copy as '.bad' and started fresh");
        }
        else
        {
            // Couldn't read it at all (likely a transient lock). Don't overwrite a possibly-good file.
            _logger.LogError("Settings file could not be read; not overwriting it this session");
            _saveBlocked = true;
        }
    }

    private enum LoadOutcome { Loaded, Missing, Corrupt, Unreadable }

    private LoadOutcome TryLoad(string path, out ConcurrentDictionary<string, JsonElement>? settings)
    {
        settings = null;
        if (!File.Exists(path))
            return LoadOutcome.Missing;

        string json;
        try
        {
            // Synchronous read: ReadAllTextAsync has been observed to hang here indefinitely.
            json = File.ReadAllText(path);
        }
        catch (Exception)
        {
            return LoadOutcome.Unreadable;
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            settings = new ConcurrentDictionary<string, JsonElement>();
            return LoadOutcome.Loaded;
        }

        try
        {
            settings = JsonSerializer.Deserialize<ConcurrentDictionary<string, JsonElement>>(json)
                       ?? new ConcurrentDictionary<string, JsonElement>();
            return LoadOutcome.Loaded;
        }
        catch (Exception)
        {
            return LoadOutcome.Corrupt;
        }
    }

    public T? ReadSetting<T>(string key, T? defaultValue = default, bool forceLocal = false)
    {
        try
        {
            if (_settings.TryGetValue(key, out var obj))
            {
                if (typeof(T) == typeof(JsonElement))
                    return Unsafe.As<JsonElement, T>(ref obj);

                if (typeof(T) == typeof(bool))
                {
                    if (obj.ValueKind == JsonValueKind.True)
                    {
                        var v = true;
                        return Unsafe.As<bool, T>(ref v);
                    }
                    if (obj.ValueKind == JsonValueKind.False)
                    {
                        var v = false;
                        return Unsafe.As<bool, T>(ref v);
                    }
                }
                else if (typeof(T) == typeof(int))
                {
                    if (obj.ValueKind == JsonValueKind.Number && obj.TryGetInt32(out var v))
                        return Unsafe.As<int, T>(ref v);
                }
                else if (typeof(T) == typeof(float))
                {
                    if (obj.ValueKind == JsonValueKind.Number && obj.TryGetSingle(out var v))
                        return Unsafe.As<float, T>(ref v);
                }
                else if (typeof(T) == typeof(double))
                {
                    if (obj.ValueKind == JsonValueKind.Number && obj.TryGetDouble(out var v))
                        return Unsafe.As<double, T>(ref v);
                }
                else if (typeof(T) == typeof(string))
                {
                    if (obj.ValueKind == JsonValueKind.String)
                    {
                        var v = obj.GetString();
                        return Unsafe.As<string?, T>(ref v);
                    }
                    if (obj.ValueKind == JsonValueKind.Null)
                    {
                        string? v = null;
                        return Unsafe.As<string?, T>(ref v);
                    }
                }

                return obj.Deserialize<T>();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("Cannot load {} setting key: {}", key, ex.Message);
        }

        return defaultValue;
    }

    public void ForceSave()
    {
        _debouncedSave.Cancel();
        if (Volatile.Read(ref _dirty) == 0)
            return;

        try
        {
            PersistSettings();
        }
        catch (Exception e)
        {
            _logger.LogError("Could not save settings file: {}", e);
        }
    }

    private void PersistSettings()
    {
        if (_saveBlocked)
            return;

        lock (_saveLock)
        {
            if (Interlocked.Exchange(ref _dirty, 0) == 0)
                return;

            try
            {
                var json = JsonSerializer.Serialize(_settings, JsonSerializerOptions);
                WriteAllTextAtomic(_localSettingsFile, json);
            }
            catch
            {
                Volatile.Write(ref _dirty, 1);
                throw;
            }
        }

        _logger.LogInformation("Saving settings");
    }

    internal static void WriteAllTextAtomic(string path, string contents)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, contents);

        if (!File.Exists(path))
        {
            File.Move(tmp, path);
            return;
        }

        try
        {
            File.Replace(tmp, path, path + ".bak");
        }
        catch (IOException)
        {
            File.Move(tmp, path, overwrite: true);
        }
    }

    public void SaveSetting<T>(string key, T value, bool forceLocal = false)
    {
        if (key == null)
            return;

        JsonElement element;
        try
        {
            element = JsonSerializer.SerializeToElement<T>(value);
        }
        catch (Exception ex)
        {
            _logger.LogError("Cannot save {} setting key: {}", key, ex.Message);
            return;
        }

        if (_settings.TryGetValue(key, out var existing) &&
            JsonElement.DeepEquals(existing, element))
            return;

        _settings[key] = element;
        Volatile.Write(ref _dirty, 1);
        Interlocked.Increment(ref _revision);
        SettingsChanged?.Invoke();
        _debouncedSave.Call();
    }

    private static (PropertyInfo Property, SavedSettingAttribute Attribute)[] GetSavedProperties(Type type) =>
        SavedPropertiesCache.GetOrAdd(type, static t =>
        {
            var properties = t.GetProperties();
            var result = new List<(PropertyInfo, SavedSettingAttribute)>();
            foreach (var property in properties)
            {
                var attributes = property.GetCustomAttributes(typeof(SavedSettingAttribute), false);
                if (attributes.Length > 0)
                    result.Add((property, (SavedSettingAttribute)attributes[0]));
            }
            return result.ToArray();
        });

    public void Load(object instance)
    {
        foreach (var (property, savedSettingAttribute) in GetSavedProperties(instance.GetType()))
        {
            var settingName = savedSettingAttribute.GetName();
            var defaultValue = savedSettingAttribute.Default();

            try
            {
                if (_settings.TryGetValue(settingName, out var setting) &&
                    setting.ValueKind != JsonValueKind.Undefined && setting.ValueKind != JsonValueKind.Null)
                {
                    var value = setting.Deserialize(property.PropertyType);
                    property.SetValue(instance, value);
                }
                else if (defaultValue != null)
                {
                    property.SetValue(instance, defaultValue);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error loading setting {SettingName}", settingName);
                if (defaultValue != null)
                {
                    property.SetValue(instance, defaultValue);
                }
            }
        }
    }

    public void Save(object instance)
    {
        foreach (var (property, savedSettingAttribute) in GetSavedProperties(instance.GetType()))
        {
            var settingName = savedSettingAttribute.GetName();
            SaveSetting(settingName, property.GetValue(instance), savedSettingAttribute.ForceLocal());
        }
    }

    public void Dispose()
    {
        _debouncedSave.Dispose();
    }
}
