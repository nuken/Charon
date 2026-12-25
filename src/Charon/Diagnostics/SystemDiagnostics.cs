using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Charon.Config;
using Microsoft.Win32;

namespace Charon.Diagnostics;

/// <summary>
/// Best-effort environment reporting for troubleshooting. The startup report runs on a background
/// thread after the server is up, and the change monitors only log when something actually changed.
/// Nothing in here throws: a probe that fails logs "unavailable" and moves on.
///
/// Log format: one fact per line, short enough not to wrap in Charon's default log window.
/// Lists repeat their label on each line, and warnings are a "WARNING:" line followed by an
/// indented "  Fix:" or "  Note:" line. <see cref="WrapForLog"/> is the safety net for long values.
/// </summary>
public static partial class SystemDiagnostics
{
    /// <summary>Longest message after the "[Diag] " prefix (about 106 chars with the timestamp).</summary>
    internal const int MaxDiagMessage = 88;

    private static readonly object Gate = new();
    private static readonly List<string> StartupLines = [];
    private static readonly List<string> ChromeLines = [];

    private static Action<string>? _monitorLog;
    private static CharonConfig? _monitorConfig;
    private static Timer? _networkDebounce;
    private static string _lastNetworkSummary = string.Empty;
    private static string _lastDisplaySummary = string.Empty;
    private static string _lastPowerSource = string.Empty;
    private static string? _lastChromeVersion;

    /// <summary>The most recent startup report plus Chrome capability lines, for /api/diagnostics.</summary>
    public static string GetReportText()
    {
        lock (Gate)
            return string.Join(Environment.NewLine, StartupLines.Concat(ChromeLines));
    }

    internal static void RecordChromeCapabilities(IReadOnlyList<string> lines)
    {
        lock (Gate)
        {
            ChromeLines.Clear();
            ChromeLines.AddRange(lines);
        }
    }

    /// <summary>
    /// Splits a long message into lines of at most <paramref name="max"/> chars, breaking after
    /// "; ", ", " or " | " where possible (else at a space). Continuations are indented two spaces
    /// more than the original line.
    /// </summary>
    internal static IEnumerable<string> WrapForLog(string text, int max)
    {
        if (text.Length <= max)
        {
            yield return text;
            yield break;
        }

        string indent = new(' ', text.Length - text.TrimStart().Length + 2);
        string remaining = text;
        bool first = true;
        while (remaining.Length > 0)
        {
            string prefix = first ? "" : indent;
            int room = max - prefix.Length;
            if (remaining.Length <= room)
            {
                yield return prefix + remaining;
                yield break;
            }

            // Break after ";" or "," (kept on this line), or drop a " | " separator entirely.
            int end = -1, next = -1;
            foreach (string sep in new[] { "; ", " | ", ", " })
            {
                int at = remaining.LastIndexOf(sep, room - 1, StringComparison.Ordinal);
                if (at <= room / 3) continue;
                end = sep == " | " ? at : at + 1;
                next = at + sep.Length;
                break;
            }
            if (end < 0)
            {
                int space = remaining.LastIndexOf(' ', room - 1);
                end = next = space > room / 3 ? space : room;
            }

            yield return prefix + remaining[..end].TrimEnd();
            remaining = remaining[next..].TrimStart();
            first = false;
        }
    }

    #region Startup report

    public static Task LogStartupReportAsync(CharonConfig config, Action<string> log) => Task.Run(() =>
    {
        lock (Gate) StartupLines.Clear();
        void Emit(string line)
        {
            foreach (string part in WrapForLog(line, MaxDiagMessage))
            {
                lock (Gate) StartupLines.Add(part);
                log($"[Diag] {part}");
            }
        }

        // Fast probes (registry, Win32, in-process) first...
        Section(Emit, "Charon", () => [$"Charon v{MainWindow.GetCurrentAppVersion()} | {RuntimeInformation.FrameworkDescription} " +
                                       $"{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()} | {(IsElevated() ? "elevated" : "not elevated")}"]);
        Section(Emit, "Windows", WindowsInfo);
        Section(Emit, "Session", () => [SessionInfo()]);
        Section(Emit, "Machine", MachineInfo);
        Section(Emit, "GPU", GpuInfo);
        Section(Emit, "Displays", DisplayInfo);
        Section(Emit, "Power", PowerInfo);
        Section(Emit, "Network", () => NetworkInfo(config));
        Section(Emit, "Config", () => DescribeConfig(config).Select(l => $"Config: {l}"));
        Section(Emit, "Chrome", () => ChromeInfo(config));

        // ...then the ones that spawn a process or walk COM collections.
        Section(Emit, "FFmpeg", FfmpegInfo);
        Section(Emit, "Firewall", () => FirewallInfo(config));
    });

    private static void Section(Action<string> emit, string label, Func<IEnumerable<string>> probe)
    {
        try
        {
            foreach (string line in probe())
                emit(line);
        }
        catch (Exception ex)
        {
            emit($"{label}: unavailable ({ex.GetType().Name}: {ex.Message})");
        }
    }

    /// <summary>The settings that matter for troubleshooting, as three short lines.</summary>
    public static IReadOnlyList<string> DescribeConfig(CharonConfig c)
    {
        bool autoIp = string.IsNullOrWhiteSpace(c.LanIp) || c.LanIp.Equals("auto", StringComparison.OrdinalIgnoreCase) || c.LanIp.Trim() == "0.0.0.0";
        bool autoChrome = string.IsNullOrWhiteSpace(c.ChromePath) || c.ChromePath.Equals("auto", StringComparison.OrdinalIgnoreCase);
        string placement = c.WindowPlacement == WindowPlacementMode.CustomCoordinates
            ? $"{c.WindowPlacement} ({c.CustomX},{c.CustomY})"
            : c.WindowPlacement.ToString();
        string port = c.ResolvedPort == c.Port ? $"port {c.Port}" : $"port {c.Port} in use, using {c.ResolvedPort}";

        return
        [
            $"{(c.Enable1080p ? "1080p" : "720p")}, {c.MaxConcurrentTuners} tuners, window {placement}, {port}",
            $"LAN IP {(autoIp ? "auto" : "manual")} ({MaskIp(c.ResolvedLanIp)}), Chrome path {(autoChrome ? "auto" : "custom")}, " +
            $"Channels DVR {(string.IsNullOrWhiteSpace(c.ChannelsDvrIp) ? "not set" : "set")}",
            $"health check {(c.EnableSessionHealthCheck ? $"every {c.SessionCheckIntervalHours}h" : "off")}, " +
            $"ntfy {(string.IsNullOrWhiteSpace(c.NtfyTopic) ? "off" : "on")}, {c.ResolvedTrustedOrigins.Count} trusted origins"
        ];
    }

    private static IEnumerable<string> WindowsInfo()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        string product = key?.GetValue("ProductName") as string ?? "Windows";
        string build = key?.GetValue("CurrentBuild") as string ?? Environment.OSVersion.Version.Build.ToString();
        string release = key?.GetValue("DisplayVersion") as string ?? key?.GetValue("ReleaseId") as string ?? "";
        string edition = key?.GetValue("EditionID") as string ?? "";
        string ubr = key?.GetValue("UBR") is int u ? $".{u}" : "";

        // ProductName still says "Windows 10" on Windows 11.
        if (int.TryParse(build, out int buildNumber) && buildNumber >= 22000)
            product = product.Replace("Windows 10", "Windows 11", StringComparison.Ordinal);
        if (product.StartsWith("Windows ", StringComparison.Ordinal))
            product = product["Windows ".Length..];

        yield return $"Windows: {product} {release}, build {build}{ubr} ({edition}), " +
                     $"up {FormatDuration(TimeSpan.FromMilliseconds(Environment.TickCount64))}";

        // "N" editions ship without Media Foundation unless the Media Feature Pack is installed,
        // which removes Chrome's hardware H.264 encode path.
        bool nEdition = edition.EndsWith('N');
        string[] missing = ["mfplat.dll", "mf.dll"];
        missing = missing.Where(f => !File.Exists(Path.Combine(Environment.SystemDirectory, f))).ToArray();
        if (missing.Length > 0)
        {
            yield return $"WARNING: Media Foundation is missing ({string.Join(", ", missing)})" +
                         (nEdition ? " on this Windows \"N\" edition" : "");
            yield return "  Fix: install the Media Feature Pack, or Chrome can't hardware-encode H.264";
        }
        else if (nEdition)
        {
            yield return "Windows: \"N\" edition with the Media Feature Pack installed";
        }

        using var reboot = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
        if (reboot != null)
            yield return "Windows: a restart is pending to finish installing updates";
    }

    private static string SessionInfo()
    {
        bool remote = GetSystemMetrics(SM_REMOTESESSION) != 0;
        using var self = Process.GetCurrentProcess();
        int sessionId = self.SessionId;
        uint consoleSession = WTSGetActiveConsoleSessionId();
        string kind = remote
            ? "Remote Desktop (GPU acceleration may be limited)"
            : sessionId == consoleSession ? "local console" : $"session {sessionId} (console is {consoleSession})";
        return $"Session: {kind}";
    }

    private static IEnumerable<string> MachineInfo()
    {
        using (var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS"))
        {
            string maker = (bios?.GetValue("SystemManufacturer") as string)?.Trim() ?? "?";
            string model = (bios?.GetValue("SystemProductName") as string)?.Trim() ?? "?";
            bool vm = VmPattern().IsMatch($"{maker} {model}");
            yield return $"Machine: {maker} {model}{(vm ? " [virtual machine]" : "")}";
        }

        using (var cpuKey = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
        {
            string cpu = (cpuKey?.GetValue("ProcessorNameString") as string)?.Trim() ?? "?";
            yield return $"CPU: {cpu}, {Environment.ProcessorCount} threads";
        }

        string ram = "?";
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem))
            ram = $"{mem.ullTotalPhys / GB:F1} GB total, {mem.ullAvailPhys / GB:F1} GB free";

        var drive = new DriveInfo(Path.GetPathRoot(AppContext.BaseDirectory) ?? "C:\\");
        double freeGb = drive.AvailableFreeSpace / GB;
        yield return $"Memory: {ram} | Disk: {freeGb:F1} GB free on {drive.Name}";

        if (freeGb < 5)
        {
            yield return $"WARNING: only {freeGb:F1} GB free on {drive.Name}, where Chrome profiles live";
            yield return "  Fix: free up space, or Chrome profiles and caches may fail to write";
        }
    }

    private static IEnumerable<string> GpuInfo()
    {
        const string displayClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        var adapters = new List<string>();
        var microsoftAdapters = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        using (var cls = Registry.LocalMachine.OpenSubKey(displayClass))
        {
            foreach (string sub in cls?.GetSubKeyNames() ?? [])
            {
                if (sub.Length != 4 || !sub.All(char.IsDigit)) continue;
                try
                {
                    using var k = cls!.OpenSubKey(sub);
                    if (k?.GetValue("DriverDesc") is not string desc) continue;

                    // Basic/Remote Display adapters pile up one entry per RDP session; list them once.
                    if (desc.StartsWith("Microsoft ", StringComparison.OrdinalIgnoreCase))
                    {
                        microsoftAdapters.Add(desc);
                        continue;
                    }

                    string version = k.GetValue("DriverVersion") as string ?? "?";
                    string date = k.GetValue("DriverDate") as string ?? "?";
                    string entry = $"GPU: {desc}, driver {version} ({date})";
                    if (!adapters.Contains(entry)) adapters.Add(entry);
                }
                catch { }
            }
        }

        foreach (string adapter in adapters)
            yield return adapter;
        if (microsoftAdapters.Count > 0)
            yield return $"GPU: {(adapters.Count > 0 ? "also " : "")}{string.Join(", ", microsoftAdapters)}";

        if (adapters.Count == 0)
        {
            yield return "WARNING: no vendor GPU driver is installed";
            yield return "  Fix: install the GPU driver; until then Chrome renders and encodes in software";
        }

        using var gfx = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers");
        string hags = gfx?.GetValue("HwSchMode") switch { 2 => "on", 1 => "off", _ => "default" };
        yield return $"GPU: hardware-accelerated GPU scheduling {hags}";
    }

    private static IEnumerable<string> DisplayInfo()
    {
        var lines = DisplayLines();
        _lastDisplaySummary = string.Join("|", lines);
        foreach (string line in lines)
            yield return line;
        if (lines.Count == 1 && lines[0].StartsWith("Displays: none", StringComparison.Ordinal))
            yield return "  Note: a headless PC may need a monitor or HDMI dummy plug for Chrome to render";
    }

    private static List<string> DisplayLines()
    {
        var monitors = new List<string>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMonitor, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMonitor, ref info))
            {
                var r = info.rcMonitor;
                string scale = GetDpiForMonitor(hMonitor, 0, out uint dpiX, out _) == 0 ? $" {dpiX * 100 / 96}%" : "";
                monitors.Add($"{r.Right - r.Left}x{r.Bottom - r.Top} at ({r.Left},{r.Top}){scale}{((info.dwFlags & 1) != 0 ? " [primary]" : "")}");
            }
            return true;
        }, IntPtr.Zero);

        if (monitors.Count == 0)
            return ["Displays: none detected"];
        if (monitors.Count == 1)
            return [$"Display: {monitors[0]}"];
        return monitors.Select((m, i) => $"Display {i + 1}: {m}").ToList();
    }

    private static IEnumerable<string> PowerInfo()
    {
        var parts = new List<string>();
        _lastPowerSource = PowerSourceSummary();
        parts.Add(_lastPowerSource);
        bool sleeps = false;

        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr schemePtr) == 0)
        {
            try
            {
                Guid scheme = Marshal.PtrToStructure<Guid>(schemePtr);
                parts.Add($"{KnownPowerPlan(scheme)} plan");

                Guid sleepGroup = GUID_SLEEP_SUBGROUP, standby = GUID_STANDBY_TIMEOUT;
                if (PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sleepGroup, ref standby, out uint seconds) == 0)
                {
                    sleeps = seconds > 0;
                    parts.Add(sleeps ? $"sleeps after {seconds / 60} min idle on AC" : "never sleeps on AC");
                }
            }
            finally
            {
                LocalFree(schemePtr);
            }
        }

        yield return $"Power: {string.Join(", ", parts)}";
        if (sleeps)
            yield return "  Note: Charon can't be reached while the PC is asleep";
    }

    private static string PowerSourceSummary()
    {
        if (!GetSystemPowerStatus(out var ps)) return "power source unknown";
        string source = ps.ACLineStatus switch
        {
            1 => "AC power",
            0 => $"battery ({ps.BatteryLifePercent}%)",
            _ => "power source unknown"
        };
        return (ps.SystemStatusFlag & 1) != 0 ? $"{source}, battery saver ON" : source;
    }

    private static string KnownPowerPlan(Guid g) => g.ToString() switch
    {
        "381b4222-f694-41f0-9685-ff5bb260df2e" => "Balanced",
        "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c" => "High performance",
        "a1841308-3541-4fab-bc81-f71556f20b4a" => "Power saver",
        "e9a42b02-d5df-448d-aa00-03f14749eb61" => "Ultimate Performance",
        _ => "custom"
    };

    private static IEnumerable<string> NetworkInfo(CharonConfig config)
    {
        var adapters = NetworkLines(config.ResolvedLanIp);
        _lastNetworkSummary = string.Join("|", adapters);
        if (adapters.Count == 0)
            yield return "Network: no active IPv4 adapters";
        foreach (string adapter in adapters)
            yield return $"Network: {adapter}";

        string ip = MaskIp(config.ResolvedLanIp);
        if (config.ResolvedLanIp == "127.0.0.1")
        {
            yield return "WARNING: no LAN IP found; the M3U uses 127.0.0.1, which other devices can't reach";
            yield return "  Fix: set LanIp in config.json";
            yield break;
        }

        var match = UpAdapters().FirstOrDefault(a => a.Ips.Contains(config.ResolvedLanIp));
        if (match.Adapter is null)
        {
            yield return $"WARNING: advertised IP {ip} isn't on any active network adapter";
            yield return "  Fix: restart Charon, or set LanIp in config.json";
        }
        else if (AdapterKind(match.Adapter) is { } kind)
        {
            yield return $"WARNING: advertised IP {ip} is on a {kind} adapter ({match.Adapter.Name})";
            yield return "  Fix: set LanIp in config.json if other devices can't connect";
        }
    }

    /// <summary>One entry per active IPv4 adapter, Charon's own adapter first.</summary>
    private static List<string> NetworkLines(string resolvedLanIp) =>
        UpAdapters()
            .OrderByDescending(a => a.Ips.Contains(resolvedLanIp))
            .Select(a =>
            {
                string kind = AdapterKind(a.Adapter) switch { "VPN" => " [VPN]", "virtual" => " [virtual]", _ => "" };
                return $"{a.Adapter.Name} {string.Join("/", a.Ips.Select(MaskIp))}" +
                       (a.Ips.Contains(resolvedLanIp) ? " (Charon)" : "") + kind;
            })
            .ToList();

    private static IEnumerable<(NetworkInterface Adapter, List<string> Ips)> UpAdapters()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            var ips = ni.GetIPProperties().UnicastAddresses
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                .Select(a => a.Address.ToString())
                .ToList();
            if (ips.Count > 0)
                yield return (ni, ips);
        }
    }

    /// <summary>"VPN", "virtual", or null for a physical adapter.</summary>
    private static string? AdapterKind(NetworkInterface ni)
    {
        string text = $"{ni.Name} {ni.Description}";
        if (ni.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp || VpnAdapterPattern().IsMatch(text))
            return "VPN";
        return VirtualAdapterPattern().IsMatch(text) ? "virtual" : null;
    }

    private static IEnumerable<string> ChromeInfo(CharonConfig config)
    {
        string path = config.ResolvedChromePath;
        if (!File.Exists(path))
        {
            yield return $"WARNING: Chrome not found at {path}";
            yield return "  Fix: install Google Chrome, or set ChromePath in config.json";
            yield break;
        }

        string version = FileVersionInfo.GetVersionInfo(path).ProductVersion ?? "?";
        lock (Gate) _lastChromeVersion = version;
        bool perUser = path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), StringComparison.OrdinalIgnoreCase);
        yield return $"Chrome: {version} ({(perUser ? "per-user" : "system-wide")} install)";

        // Windows per-app GPU preference (Settings > Display > Graphics) matters on hybrid-GPU laptops.
        using (var prefs = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences"))
        {
            if (prefs?.GetValue(path) is string pref)
            {
                string mode = pref.Contains("GpuPreference=1", StringComparison.Ordinal) ? "power saving GPU"
                            : pref.Contains("GpuPreference=2", StringComparison.Ordinal) ? "high performance GPU"
                            : "let Windows decide";
                yield return $"Chrome: Windows graphics preference is {mode}";
            }
        }

        foreach (var (hive, label) in new[] { (Registry.LocalMachine, "HKLM"), (Registry.CurrentUser, "HKCU") })
        {
            using var policies = hive.OpenSubKey(@"SOFTWARE\Policies\Google\Chrome");
            if (policies is null) continue;

            var names = policies.GetValueNames().Concat(policies.GetSubKeyNames()).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            if (names.Count == 0) continue;
            yield return $"Chrome policies ({label}): {names.Count} set: {string.Join(", ", names.Take(30))}{(names.Count > 30 ? ", ..." : "")}";

            if (policies.GetValue("HardwareAccelerationModeEnabled") is 0)
            {
                yield return $"WARNING: Chrome policy ({label}) disables hardware acceleration";
                yield return "  Fix: remove the policy, or capture encodes in software (CPU heavy)";
            }
            if (policies.GetValue("DeveloperToolsAvailability") is 2 || policies.GetValue("RemoteDebuggingAllowed") is 0)
            {
                yield return $"WARNING: Chrome policy ({label}) restricts DevTools/remote debugging";
                yield return "  Fix: remove the policy; Charon needs remote debugging to control tuners";
            }
            if (policies.GetValue("ScreenCaptureAllowed") is 0)
            {
                yield return $"WARNING: Chrome policy ({label}) blocks screen/tab capture";
                yield return "  Fix: remove ScreenCaptureAllowed=0; Charon can't capture tabs without it";
            }
            using var blocklist = policies.OpenSubKey("ExtensionInstallBlocklist");
            if (blocklist?.GetValueNames().Any(n => blocklist.GetValue(n) is "*") == true)
            {
                yield return $"WARNING: Chrome policy ({label}) blocks all extensions";
                yield return "  Fix: allowlist Charon's capture extension, or remove the blocklist";
            }
        }
    }

    private static IEnumerable<string> FfmpegInfo()
    {
        string ffmpegPath = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (!File.Exists(ffmpegPath))
        {
            yield return "WARNING: ffmpeg.exe not found next to Charon.exe";
            yield return "  Fix: reinstall Charon; FFmpeg is required to stream";
            yield break;
        }

        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = "-hide_banner -version",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        });
        if (proc is null)
        {
            yield return "WARNING: FFmpeg failed to start";
            yield break;
        }

        var stdout = proc.StandardOutput.ReadToEndAsync();
        _ = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(5000))
        {
            try { proc.Kill(); } catch { }
            yield return "WARNING: FFmpeg didn't answer -version within 5s";
            yield return "  Fix: check whether antivirus is scanning or blocking ffmpeg.exe";
            yield break;
        }

        string firstLine = stdout.Result.Split('\n', 2)[0].Trim();
        int copyright = firstLine.IndexOf(" Copyright", StringComparison.Ordinal);
        if (copyright > 0) firstLine = firstLine[..copyright];
        yield return $"FFmpeg: {firstLine.Replace("ffmpeg version ", "", StringComparison.Ordinal)}";
    }

    private static IEnumerable<string> FirewallInfo(CharonConfig config)
    {
        Type? policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
        if (policyType is null)
        {
            yield return "Firewall: Windows Firewall API unavailable";
            yield break;
        }

        dynamic policy = Activator.CreateInstance(policyType)!;
        int currentProfiles = (int)policy.CurrentProfileTypes;
        string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Charon.exe");
        int port = config.ResolvedPort;
        var allows = new List<string>();
        var blocks = new List<string>();

        foreach (dynamic rule in policy.Rules)
        {
            try
            {
                if (!(bool)rule.Enabled || (int)rule.Direction != 1 /* inbound */) continue;
                if (((int)rule.Profiles & currentProfiles) == 0) continue;

                string app = (string?)rule.ApplicationName ?? "";
                bool appMatch = app.Length > 0 && PathsEqual(app, exePath);
                int protocol = (int)rule.Protocol; // 6 = TCP, 256 = any
                bool portMatch = app.Length == 0 && (protocol is 6 or 256) && PortListContains((string?)rule.LocalPorts, port);
                if (!appMatch && !portMatch) continue;

                string name = (string?)rule.Name ?? "(unnamed)";
                ((int)rule.Action == 0 ? blocks : allows).Add(name);
            }
            catch { }
        }

        string profile = $"Firewall: {ProfileNames(currentProfiles)} profile";
        string Quoted(IEnumerable<string> names) => string.Join(", ", names.Distinct().Select(n => $"\"{n}\""));

        if (blocks.Count > 0)
        {
            yield return profile;
            yield return $"WARNING: firewall BLOCK rule {Quoted(blocks)} stops other devices from reaching Charon";
            yield return "  Fix: delete it in Windows Defender Firewall > Inbound Rules";
        }
        else if (allows.Count > 0)
        {
            yield return $"{profile}; Charon allowed by {Quoted(allows)}";
        }
        else
        {
            yield return profile;
            yield return $"WARNING: no inbound firewall rule allows Charon or TCP {port}";
            yield return "  Fix: allow Charon in Windows Firewall (ignore if you use a different firewall)";
        }
    }

    private static bool PathsEqual(string rulePath, string exePath)
    {
        try { return string.Equals(Path.GetFullPath(Environment.ExpandEnvironmentVariables(rulePath)), Path.GetFullPath(exePath), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    private static bool PortListContains(string? ports, int port)
    {
        if (string.IsNullOrWhiteSpace(ports)) return false;
        foreach (string part in ports.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part == "*") return true;
            int dash = part.IndexOf('-');
            if (dash > 0 && int.TryParse(part[..dash], out int lo) && int.TryParse(part[(dash + 1)..], out int hi))
            {
                if (port >= lo && port <= hi) return true;
            }
            else if (int.TryParse(part, out int single) && single == port)
            {
                return true;
            }
        }
        return false;
    }

    private static string ProfileNames(int mask)
    {
        var names = new List<string>();
        if ((mask & 1) != 0) names.Add("Domain");
        if ((mask & 2) != 0) names.Add("Private");
        if ((mask & 4) != 0) names.Add("Public");
        return names.Count > 0 ? string.Join("+", names) : "unknown";
    }

    #endregion

    #region Change monitoring

    /// <summary>Logs Chrome updates between tunes. Returns the installed Chrome version (or "?").</summary>
    public static string CheckChromeVersion(string chromePath, Action<string>? log)
    {
        try
        {
            string version = FileVersionInfo.GetVersionInfo(chromePath).ProductVersion ?? "?";
            string? previous;
            lock (Gate)
            {
                previous = _lastChromeVersion;
                _lastChromeVersion = version;
            }
            if (previous != null && previous != version)
                log?.Invoke($"[System] Chrome was updated: {previous} -> {version}");
            return version;
        }
        catch
        {
            return "?";
        }
    }

    public static void StartMonitoring(CharonConfig config, Action<string> log)
    {
        _monitorLog = log;
        _monitorConfig = config;
        _networkDebounce = new Timer(_ => CheckNetworkChanged(), null, Timeout.Infinite, Timeout.Infinite);

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
    }

    public static void StopMonitoring()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _networkDebounce?.Dispose();
        _networkDebounce = null;
        _monitorLog = null;
    }

    private static void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        try
        {
            switch (e.Mode)
            {
                case PowerModes.Suspend:
                    _monitorLog?.Invoke("[System] Windows is going to sleep; active streams will drop.");
                    break;
                case PowerModes.Resume:
                    _monitorLog?.Invoke("[System] Windows resumed from sleep.");
                    break;
                case PowerModes.StatusChange:
                    string source = PowerSourceSummary();
                    if (source != _lastPowerSource)
                    {
                        _lastPowerSource = source;
                        _monitorLog?.Invoke($"[System] Power source changed: {source}");
                    }
                    break;
            }
        }
        catch { }
    }

    private static void OnSessionSwitch(object? sender, SessionSwitchEventArgs e) =>
        _monitorLog?.Invoke($"[System] Windows session change: {e.Reason}");

    private static void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        try
        {
            var lines = DisplayLines();
            string summary = string.Join("|", lines);
            if (summary == _lastDisplaySummary) return;
            _lastDisplaySummary = summary;
            _monitorLog?.Invoke("[System] Display configuration changed:");
            foreach (string line in lines)
                _monitorLog?.Invoke($"[System]   {line}");
        }
        catch { }
    }

    // Address changes arrive in bursts (DHCP, VPN connect); wait for them to settle.
    private static void OnNetworkAddressChanged(object? sender, EventArgs e) =>
        _networkDebounce?.Change(3000, Timeout.Infinite);

    private static void CheckNetworkChanged()
    {
        try
        {
            if (_monitorConfig is null) return;
            var lines = NetworkLines(_monitorConfig.ResolvedLanIp);
            string summary = string.Join("|", lines);
            if (summary == _lastNetworkSummary) return;
            _lastNetworkSummary = summary;

            _monitorLog?.Invoke("[System] Network changed:");
            foreach (string line in lines)
                _monitorLog?.Invoke($"[System]   {line}");

            if (!UpAdapters().Any(a => a.Ips.Contains(_monitorConfig.ResolvedLanIp)))
            {
                _monitorLog?.Invoke($"[System] WARNING: advertised IP {MaskIp(_monitorConfig.ResolvedLanIp)} is no longer on this PC");
                _monitorLog?.Invoke("[System]   Fix: restart Charon, or set LanIp in config.json");
            }
        }
        catch { }
    }

    #endregion

    #region Helpers & interop

    private const double GB = 1024d * 1024 * 1024;

    /// <summary>
    /// Logs get pasted publicly, so hide addresses that identify the user beyond their LAN:
    /// Tailscale/CGNAT (100.64.0.0/10) and public IPv4 keep only the first octet. Private LAN,
    /// loopback and link-local addresses are left as-is since they're needed for troubleshooting.
    /// </summary>
    internal static string MaskIp(string ip)
    {
        if (!System.Net.IPAddress.TryParse(ip, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            return ip;

        byte[] b = address.GetAddressBytes();
        bool isPrivate = b[0] == 10 || b[0] == 127 ||
                         (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                         (b[0] == 192 && b[1] == 168) ||
                         (b[0] == 169 && b[1] == 254);
        bool isCgnat = b[0] == 100 && (b[1] & 0xC0) == 64;

        return isPrivate && !isCgnat ? ip : $"{b[0]}.xxx.xxx.xxx";
    }

    internal static string FormatDuration(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h" :
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:D2}m" :
        t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m {t.Seconds:D2}s" :
        $"{t.TotalSeconds:F1}s";

    private static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    [GeneratedRegex("VMware|VirtualBox|innotek|QEMU|KVM|Xen|Parallels|Virtual Machine|Bochs|Proxmox", RegexOptions.IgnoreCase)]
    private static partial Regex VmPattern();

    [GeneratedRegex("VPN|TAP-|WireGuard|Tailscale|ZeroTier|NordLynx|OpenVPN|Wintun|AnyConnect|Fortinet", RegexOptions.IgnoreCase)]
    private static partial Regex VpnAdapterPattern();

    [GeneratedRegex("Hyper-V|vEthernet|VirtualBox|VMware|Npcap", RegexOptions.IgnoreCase)]
    private static partial Regex VirtualAdapterPattern();

    private static readonly Guid GUID_SLEEP_SUBGROUP = new("238c9fa8-0aad-41ed-83f4-97be242c8f20");
    private static readonly Guid GUID_STANDBY_TIMEOUT = new("29f6c1db-86da-48c5-9fdb-f2b67b1f44da");
    private const int SM_REMOTESESSION = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, out uint acValueIndex);

    #endregion
}
