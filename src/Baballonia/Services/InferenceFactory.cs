using Baballonia.Contracts;
using Microsoft.Extensions.Logging;
using System.IO;

namespace Baballonia.Services;

public class InferenceFactory
{
    private readonly ILogger<InferenceFactory> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILocalSettingsService _localSettings;

    public InferenceFactory(ILogger<InferenceFactory> logger, ILocalSettingsService localSettings,
        ILoggerFactory loggerFactory)
    {
        _logger = logger;
        _localSettings = localSettings;
        _loggerFactory = loggerFactory;
    }

    public DefaultInferenceRunner Create(string modelPath, bool isEyeModel = false)
    {
        var useGpu = _localSettings.ReadSetting<bool>("AppSettings_UseGPU", false);

        var inference = new DefaultInferenceRunner(_loggerFactory);

        inference.Setup(modelPath, useGpu, isEyeModel);
        if (_logger.IsEnabled(LogLevel.Trace))
        {
            _logger.LogTrace("Loaded model {filename} with hash {ModelHash}", Path.GetFileName(modelPath), Utils.GenerateMD5(modelPath));
        }
        else if (_logger.IsEnabled(LogLevel.Debug))
        {
            var info = new FileInfo(modelPath);
            _logger.LogDebug("Loaded model {filename} ({Length} bytes, modified {LastWriteTimeUtc:O})",
                info.Name, info.Length, info.LastWriteTimeUtc);
        }

        return inference;
    }
}
