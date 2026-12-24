using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace VRCFaceTracking.Baballonia;

public static class BabbleConfig
{
    // Older Baballonia clients set the receiver endpoint and mode in this file.
    // Some v4 installations have no file. In that case, accept OSC on loopback only.
    public static Config GetBabbleConfig(ILogger logger)
    {
        var directory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        var path = Path.Combine(directory, "BabbleConfig.json");
        if (File.Exists(path))
        {
            try
            {
                var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(path));
                if (config is { Port: > 0 and <= 65535 } &&
                    IPAddress.TryParse(config.Host, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                    return config;
                logger.LogWarning("Ignoring invalid BabbleConfig.json endpoint.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogWarning(error, "Could not load BabbleConfig.json.");
            }
        }

        return new Config("127.0.0.1", 8888, false, true);
    }
}
