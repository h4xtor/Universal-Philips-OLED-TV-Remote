using System.Diagnostics;
using System.IO;

namespace PhilipsRemote.App;

/// <summary>
/// Forberedt ADB-integration til APK-fanen: finder adb, tjekker godkendte
/// enheder og installerer en APK med `adb install -r`.
/// SKAL testes mod en fysisk enhed med godkendt ADB-forbindelse — se PLAN.md.
/// </summary>
public sealed class AdbService
{
    public string? FindAdb()
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator))
        {
            var candidate = Path.Combine(dir, "adb.exe");
            if (File.Exists(candidate)) return candidate;
        }
        var sdk = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Android", "Sdk", "platform-tools", "adb.exe");
        return File.Exists(sdk) ? sdk : null;
    }

    public async Task<(bool Ok, string Message)> CheckDevicesAsync()
    {
        var adb = FindAdb();
        if (adb is null) return (false, "ADB: adb.exe ikke fundet (installér Android SDK Platform-Tools).");
        var (code, output) = await RunAsync(adb, "devices");
        if (code != 0) return (false, $"ADB: fejl ved 'adb devices' ({code}).");
        var authorized = output.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.EndsWith("\tdevice", StringComparison.Ordinal))
            .ToList();
        return authorized.Count > 0
            ? (true, $"ADB: {authorized.Count} godkendt enhed fundet.")
            : (false, "ADB: ingen godkendt enhed — tilslut enhed og godkend computeren på enheden.");
    }

    public async Task<(bool Ok, string Message)> InstallApkAsync(string apkPath)
    {
        var adb = FindAdb();
        if (adb is null) return (false, "ADB: adb.exe ikke fundet.");
        if (!File.Exists(apkPath)) return (false, "APK: filen findes ikke.");
        var (code, output) = await RunAsync(adb, $"install -r \"{apkPath}\"");
        return code == 0 && output.Contains("Success", StringComparison.OrdinalIgnoreCase)
            ? (true, "APK installeret.")
            : (false, $"APK-installation fejlede: {output.Trim()}");
    }

    private static async Task<(int Code, string Output)> RunAsync(string file, string args)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = Process.Start(psi)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, output + error);
    }
}
