using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace Wsl2Tray;

internal sealed record DistroInfo(string Name, int Version, string? OsName, bool IsDefault);

internal sealed record WslSnapshot(
    bool UtilityVmRunning,
    long MemoryBytes,
    IReadOnlyList<DistroInfo> Distros,
    IReadOnlyList<string> RunningDistros)
{
    public bool IsRunning(string distro) => RunningDistros.Contains(distro, StringComparer.OrdinalIgnoreCase);
}

internal static class Wsl
{
    private const string UtilityVmProcessName = "VmmemWSL";
    private const string LxssKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Lxss";

    public static string? SettingsAppPath
    {
        get
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "WSL", "wslsettings", "wslsettings.exe");
            return File.Exists(path) ? path : null;
        }
    }

    public static bool IsUtilityVmRunning()
    {
        try
        {
            return Process.GetProcessesByName(UtilityVmProcessName).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static long GetUtilityVmMemoryBytes()
    {
        try
        {
            long total = 0;
            foreach (var process in Process.GetProcessesByName(UtilityVmProcessName))
            {
                using (process)
                {
                    try
                    {
                        total += process.WorkingSet64;
                    }
                    catch
                    {
                    }
                }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    // listFallback allows "wsl --list" when the registry is empty; keep it off for idle polling.
    public static async Task<WslSnapshot> GetSnapshotAsync(bool listFallback, CancellationToken ct = default)
    {
        IReadOnlyList<DistroInfo> distros = GetInstalledDistrosFromRegistry();
        if (distros.Count == 0 && listFallback)
        {
            distros = (await GetInstalledDistrosAsync(ct))
                .Select(name => new DistroInfo(name, 0, null, false))
                .ToList();
        }

        if (!IsUtilityVmRunning())
        {
            return new WslSnapshot(false, 0, distros, Array.Empty<string>());
        }

        var running = await GetRunningDistrosAsync(ct);
        return new WslSnapshot(true, GetUtilityVmMemoryBytes(), distros, running);
    }

    public static async Task<IReadOnlyList<string>> GetRunningDistrosAsync(CancellationToken ct = default)
    {
        var (_, output) = await RunAsync(ct, "--list", "--running", "--quiet");
        return ParseLines(output);
    }

    public static List<DistroInfo> GetInstalledDistrosFromRegistry()
    {
        var result = new List<DistroInfo>();
        using var key = Registry.CurrentUser.OpenSubKey(LxssKeyPath);
        if (key is null)
        {
            return result;
        }

        var defaultId = key.GetValue("DefaultDistribution") as string;
        foreach (var subKeyName in key.GetSubKeyNames())
        {
            using var subKey = key.OpenSubKey(subKeyName);
            if (subKey is null)
            {
                continue;
            }
            if (subKey.GetValue("State") is int state && state != 1)
            {
                continue;
            }
            if (subKey.GetValue("DistributionName") is not string { Length: > 0 } name)
            {
                continue;
            }

            int version = subKey.GetValue("Version") is int v ? v : 0;
            bool isDefault = string.Equals(subKeyName, defaultId, StringComparison.OrdinalIgnoreCase);
            result.Add(new DistroInfo(name, version, GetOsName(subKey), isDefault));
        }

        result.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return result;
    }

    // Modern WSL distributions record "Flavor" (ubuntu) and "OsVersion" (26.04) in the registry.
    private static string? GetOsName(RegistryKey distroKey)
    {
        if (distroKey.GetValue("Flavor") is not string { Length: > 0 } flavor)
        {
            return null;
        }
        var name = char.ToUpperInvariant(flavor[0]) + flavor[1..];
        return distroKey.GetValue("OsVersion") is string { Length: > 0 } version ? $"{name} {version}" : name;
    }

    public static async Task<IReadOnlyList<string>> GetInstalledDistrosAsync(CancellationToken ct = default)
    {
        var (_, output) = await RunAsync(ct, "--list", "--quiet");
        return ParseLines(output);
    }

    public static void OpenFolder(string distro)
    {
        var path = $@"\\wsl.localhost\{distro}\";
        // Returns null when the folder opens in the already running explorer.exe;
        // real failures throw Win32Exception.
        using var process = Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = true,
        });
    }

    public static async Task TerminateAsync(string distro, CancellationToken ct = default)
    {
        await RunAsync(ct, "--terminate", distro);
    }

    public static async Task StartBackgroundAsync(string distro, CancellationToken ct = default)
    {
        await RunAsync(ct, "-d", distro, "-e", "true");
    }

    public static void OpenTerminal(string distro)
    {
        var psi = new ProcessStartInfo("wsl.exe")
        {
            UseShellExecute = false,
        };
        // Without --cd the shell would start in this app's working directory.
        foreach (var arg in new[] { "-d", distro, "--cd", "~" })
        {
            psi.ArgumentList.Add(arg);
        }
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Не удалось запустить wsl.exe");
    }

    public static void OpenSettings()
    {
        var path = SettingsAppPath ?? throw new InvalidOperationException("Параметры WSL не найдены");
        using var process = Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = true,
        });
    }

    public static async Task ShutdownAsync(CancellationToken ct = default)
    {
        await RunAsync(ct, "--shutdown");
    }

    public static async Task WaitForUtilityVmAsync(bool shouldBeRunning, TimeSpan timeout, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (IsUtilityVmRunning() == shouldBeRunning)
            {
                return;
            }
            await Task.Delay(500, ct);
        }
    }

    public static async Task WaitForDistroAsync(string distro, bool shouldBeRunning, TimeSpan timeout, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            bool running = IsUtilityVmRunning()
                && (await GetRunningDistrosAsync(ct)).Contains(distro, StringComparer.OrdinalIgnoreCase);
            if (running == shouldBeRunning)
            {
                return;
            }
            await Task.Delay(500, ct);
        }
    }

    public static string FormatMemory(long bytes)
    {
        const double Gib = 1024d * 1024 * 1024;
        return bytes >= Gib ? $"{bytes / Gib:0.0} ГБ" : $"{bytes / (1024 * 1024)} МБ";
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("wsl.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Не удалось запустить wsl.exe");

        using var buffer = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(buffer, 81920, ct);
        await process.WaitForExitAsync(ct);

        return (process.ExitCode, Decode(buffer.ToArray()));
    }

    private static string Decode(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        Encoding encoding;
        int offset = 0;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            encoding = Encoding.Unicode;
            offset = 2;
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            encoding = Encoding.BigEndianUnicode;
            offset = 2;
        }
        else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            encoding = Encoding.UTF8;
            offset = 3;
        }
        else if (bytes.Length >= 2 && bytes[1] == 0)
        {
            encoding = Encoding.Unicode;
        }
        else
        {
            encoding = Encoding.UTF8;
        }

        return encoding.GetString(bytes, offset, bytes.Length - offset).Replace("\0", "");
    }

    private static List<string> ParseLines(string output)
    {
        var result = new List<string>();
        foreach (var raw in output.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0
                || line.Contains("Windows Subsystem for Linux", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Подсистема Windows для Linux", StringComparison.OrdinalIgnoreCase)
                || line.Contains("wsl.exe", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            result.Add(line);
        }
        return result;
    }
}
