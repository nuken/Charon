using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Charon.Config;

public enum WindowPlacementMode
{
    AutoOffScreen,
    CustomCoordinates,
    VisibleDebug
}

public class CharonConfig
{
    public string LanIp { get; set; } = "auto";
    public int Port { get; set; } = 48590;
    public string ChromePath { get; set; } = "auto";    
    public string VideoBitrate { get; set; } = "8M";
    public int MaxConcurrentTuners { get; set; } = 2;
    public bool Enable1080p { get; set; } = false;
    public int VideoBitrateMbps { get; set; } = 0; // 0 = Auto (8 Mbps @ 720p, 12 Mbps @ 1080p)

    [JsonIgnore]
    public int ResolvedVideoBitrateMbps =>
        VideoBitrateMbps > 0 ? Math.Clamp(VideoBitrateMbps, 2, 20) : (Enable1080p ? 12 : 8);
    // Saved Channels DVR Server settings for Gracenote StationId resolution (blank on first run)
    public string ChannelsDvrIp { get; set; } = string.Empty;
    public int ChannelsDvrPort { get; set; } = 8089;
    public string LastSelectedProviderId { get; set; } = string.Empty;
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public WindowPlacementMode WindowPlacement { get; set; } = WindowPlacementMode.AutoOffScreen;
    public int CustomX { get; set; } = -3200;
    public int CustomY { get; set; } = 0;
	public bool EnableSessionHealthCheck { get; set; } = true;
    public int SessionCheckIntervalHours { get; set; } = 12;
    public string NtfyServerUrl { get; set; } = "https://ntfy.sh";
    public string NtfyTopic { get; set; } = string.Empty;
    public string NtfyAccessToken { get; set; } = string.Empty;
    // Origins (scheme://host[:port]) another app may ask Charon to tune via /stream/url, e.g. a
    // FastChannels server at http://192.168.1.20:5523. Chrome also treats these origins as secure,
    // so DRM (EME/Widevine) works on their pages even over plain http on the LAN.
    public List<string> TrustedOrigins { get; set; } = [];

    /// <summary>Returns "scheme://host[:port]" (lower-case, default port omitted), or null if not an http(s) URL.</summary>
    public static string? NormalizeOrigin(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrEmpty(uri.Host))
            return null;

        return uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
    }

    [JsonIgnore]
    public IReadOnlyList<string> ResolvedTrustedOrigins =>
        TrustedOrigins.Select(NormalizeOrigin).OfType<string>().Distinct().ToList();

    public bool IsTrustedOrigin(Uri uri) =>
        NormalizeOrigin(uri.AbsoluteUri) is { } origin && ResolvedTrustedOrigins.Contains(origin);

    [JsonIgnore]
    public string ResolvedLanIp { get; private set; } = "127.0.0.1";

    [JsonIgnore]
    public int ResolvedPort { get; private set; } = 48590;

    [JsonIgnore]
    public string ResolvedChromePath { get; private set; } = string.Empty;

    private static readonly string ConfigFilePath = Path.Combine(AppContext.BaseDirectory, "config.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static CharonConfig LoadOrCreate()
    {
        CharonConfig config;
        if (File.Exists(ConfigFilePath))
        {
            try
            {
                string json = File.ReadAllText(ConfigFilePath);
                config = JsonSerializer.Deserialize<CharonConfig>(json, JsonOptions) ?? new CharonConfig();
            }
            catch
            {
                config = new CharonConfig();
            }
        }
        else
        {
            config = new CharonConfig();
            config.Save();
        }

        config.ResolveRuntimeValues();
        return config;
    }

    public void Save()
    {
        string json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(ConfigFilePath, json);
    }

    public void ResolveRuntimeValues()
    {
        bool useAutoIp = string.IsNullOrWhiteSpace(LanIp) ||
                         LanIp.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
                         LanIp.Trim() == "0.0.0.0";

        ResolvedLanIp = useAutoIp
            ? DetectLocalLanIp()
            : LanIp.Trim(); 

        // Give an exiting/updating instance a moment to release the saved port,
        // and never overwrite the user's saved Port in config.json on a temporary fallback.
        ResolvedPort = ResolveAvailablePort(Port);

        ResolvedChromePath = (string.IsNullOrWhiteSpace(ChromePath) || ChromePath.Equals("auto", StringComparison.OrdinalIgnoreCase))
            ? DetectChromeExecutable()
            : ChromePath;
    }

    private static int ResolveAvailablePort(int preferredPort)
    {
        // Retry preferred port for up to ~3 seconds in case a previous instance is still shutting down
        for (int attempt = 0; attempt < 12; attempt++)
        {
            if (IsPortAvailable(preferredPort))
                return preferredPort;

            Thread.Sleep(250);
        }

        return FindNextAvailablePort(preferredPort + 1);
    }

    private static bool IsPortAvailable(int port)
    {
        var activeListeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
        if (activeListeners.Any(e => e.Port == port))
            return false;

        try
        {
            using var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsUsableLanIPv4(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork &&
        !IPAddress.IsLoopback(address) &&
        !address.Equals(IPAddress.Any) &&
        !address.ToString().StartsWith("169.254.", StringComparison.Ordinal);

    private static string DetectLocalLanIp()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            socket.Connect("8.8.8.8", 65530);
            if (socket.LocalEndPoint is IPEndPoint endPoint && IsUsableLanIPv4(endPoint.Address))
            {
                return endPoint.Address.ToString();
            }
        }
        catch
        {
        }

        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (IsUsableLanIPv4(ua.Address))
                    return ua.Address.ToString();
            }
        }

        return "127.0.0.1";
    }

    private static int FindNextAvailablePort(int startingPort)
    {
        for (int port = startingPort; port < 49150; port++)
        {
            if (IsPortAvailable(port))
                return port;
        }

        return startingPort;
    }
	
    private static string DetectChromeExecutable()
    {
        string[] candidatePaths =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe")
        ];

        foreach (var path in candidatePaths)
        {
            if (File.Exists(path))
                return path;
        }

        return candidatePaths[0];
    }
}