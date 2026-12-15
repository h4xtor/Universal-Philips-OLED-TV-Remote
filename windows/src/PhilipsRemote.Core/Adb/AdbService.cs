using System.Diagnostics;
using System.IO.Compression;

namespace PhilipsRemote.Core.Adb;

/// <summary>Resultat af en ekstern proces (adb).</summary>
public sealed record ProcessResult(int ExitCode, string Output);

/// <summary>Abstraktion over proceskørsel, så ADB-logik kan testes uden rigtig adb.</summary>
public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(string file, IReadOnlyList<string> args,
        IProgress<string>? progress = null, CancellationToken ct = default);
}

/// <summary>Rigtig proces-runner: argumenter via ArgumentList (ingen shell-quoting).</summary>
public sealed class SystemProcessRunner : IProcessRunner
{
    public async Task<ProcessResult> RunAsync(string file, IReadOnlyList<string> args,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)
            ?? throw new IOException($"Kunne ikke starte {Path.GetFileName(file)}.");
        var lines = new List<string>();
        async Task Pump(StreamReader reader)
        {
            // Rå adb-output er engelsk og rapporteres aldrig til UI'et;
            // AdbService oversætter selv til danske statusbeskeder.
            while (await reader.ReadLineAsync() is { } line)
            {
                lock (lines) lines.Add(line);
            }
        }
        var stdout = Pump(process.StandardOutput);
        var stderr = Pump(process.StandardError);
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // Timeout/annullering: dræb processen, så adb ikke hænger videre.
            try { process.Kill(entireProcessTree: true); } catch { /* allerede væk */ }
            throw;
        }
        await Task.WhenAll(stdout, stderr);
        return new ProcessResult(process.ExitCode, string.Join("\n", lines));
    }
}

/// <summary>Én enhed fra `adb devices`.</summary>
public sealed record AdbDevice(string Serial, string State)
{
    public bool IsAuthorized => State == "device";
    public bool IsUnauthorized => State == "unauthorized";
    public bool IsNetwork => Serial.Contains(':');
}

/// <summary>
/// ADB-integration til APK-installation på TV'et:
/// - Finder adb.exe på PATH eller i almindelige Android SDK-placeringer;
///   findes den ikke, downloades Googles platform-tools automatisk til
///   LocalApplicationData — ingen manuel installation nødvendig.
/// - Forbinder til TV'et over netværket (adb connect IP:5555) og
///   understøtter også USB-tilsluttet enhed.
/// - Installerer med `adb install -r` og oversætter fejl til dansk handling.
/// Al status rapporteres på dansk via progress-callbacken.
/// </summary>
public sealed class AdbService
{
    public const string PlatformToolsUrl =
        "https://dl.google.com/android/repository/platform-tools-latest-windows.zip";
    public const int TvAdbPort = 5555;

    private readonly IProcessRunner _runner;
    private readonly HttpClient _http;
    private readonly string _localAppDataDir;
    private readonly string? _pathEnv;

    public AdbService(IProcessRunner? runner = null, HttpClient? http = null,
        string? localAppDataDir = null, string? pathEnv = null)
    {
        _runner = runner ?? new SystemProcessRunner();
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        _localAppDataDir = localAppDataDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PhilipsRemote");
        _pathEnv = pathEnv ?? Environment.GetEnvironmentVariable("PATH");
    }

    private string DownloadedAdbPath =>
        Path.Combine(_localAppDataDir, "platform-tools", "adb.exe");

    /// <summary>Find adb.exe uden at downloade: PATH, SDK-placeringer, tidligere download.</summary>
    public string? FindAdb()
    {
        foreach (var dir in (_pathEnv ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var candidate = Path.Combine(dir.Trim(), "adb.exe");
            if (File.Exists(candidate)) return candidate;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new[]
        {
            DownloadedAdbPath,
            Path.Combine(localAppData, "Android", "Sdk", "platform-tools", "adb.exe"),
            Path.Combine(programFiles, "Android", "android-sdk", "platform-tools", "adb.exe"),
            Path.Combine(programFiles, "Android", "Sdk", "platform-tools", "adb.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Sørg for at adb findes: brug eksisterende, ellers download Googles
    /// platform-tools til LocalApplicationData. Dansk status undervejs.
    /// </summary>
    public async Task<string> EnsureAdbAsync(IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var existing = FindAdb();
        if (existing is not null) return existing;

        progress?.Report("adb blev ikke fundet — downloader Android platform-tools fra Google …");
        Directory.CreateDirectory(_localAppDataDir);
        var zipPath = Path.Combine(_localAppDataDir, "platform-tools.zip");
        try
        {
            using var response = await _http.GetAsync(PlatformToolsUrl,
                HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using (var file = File.Create(zipPath))
                await response.Content.CopyToAsync(file, ct);

            progress?.Report("Pakker platform-tools ud …");
            ZipFile.ExtractToDirectory(zipPath, _localAppDataDir, overwriteFiles: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
        {
            throw new IOException(
                "Kunne ikke downloade Android platform-tools automatisk. " +
                "Tjek internetforbindelsen, eller installér Android SDK Platform-Tools manuelt.", ex);
        }
        finally
        {
            try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { /* oprydning */ }
        }

        if (!File.Exists(DownloadedAdbPath))
            throw new IOException("platform-tools blev downloadet, men adb.exe mangler i pakken.");
        progress?.Report("adb er klar (downloadet automatisk).");
        return DownloadedAdbPath;
    }

    /// <summary>Parse output fra `adb devices`.</summary>
    public static IReadOnlyList<AdbDevice> ParseDevices(string output)
    {
        var devices = new List<AdbDevice>();
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("*", StringComparison.Ordinal))
                continue;
            var parts = line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
                devices.Add(new AdbDevice(parts[0], parts[1]));
        }
        return devices;
    }

    public async Task<IReadOnlyList<AdbDevice>> GetDevicesAsync(string adb,
        CancellationToken ct = default)
    {
        var result = await _runner.RunAsync(adb, new[] { "devices" }, null, ct);
        return ParseDevices(result.Output);
    }

    /// <summary>
    /// Forbind til TV'et over netværket og returnér den godkendte enhed.
    /// USB-enhed bruges, hvis den allerede er godkendt. Fejl forklares på
    /// dansk med præcis, hvad brugeren skal gøre på TV'et.
    /// </summary>
    public async Task<AdbDevice> ConnectToTvAsync(string adb, string? tvHost,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var devices = await GetDevicesAsync(adb, ct);

        if (string.IsNullOrWhiteSpace(tvHost))
        {
            // Uden kendt TV-adresse er en godkendt USB-enhed eneste mulighed.
            var usb = devices.FirstOrDefault(d => d.IsAuthorized && !d.IsNetwork);
            if (usb is not null)
            {
                progress?.Report($"Bruger USB-tilsluttet enhed ({usb.Serial}).");
                return usb;
            }
            throw new IOException(
                "Ingen ADB-enhed fundet, og TV-adressen kendes ikke endnu. " +
                "Forbind til TV'et først (SØG TV eller CONNECT), eller tilslut en enhed med USB.");
        }

        if (!Network.PrivateIp.IsPrivate(tvHost.Trim()))
            throw new IOException(
                $"'{tvHost.Trim()}' er ikke en privat LAN-adresse. " +
                "ADB forbindes kun til TV'et på det lokale netværk.");

        var serial = $"{tvHost.Trim()}:{TvAdbPort}";
        var existing = devices.FirstOrDefault(d => d.Serial == serial);
        if (existing is { IsAuthorized: true })
        {
            progress?.Report($"TV'et er allerede forbundet via ADB ({serial}).");
            return existing;
        }

        progress?.Report($"Forbinder til TV'et via ADB ({serial}) …");
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(30));
        ProcessResult connect;
        try
        {
            connect = await _runner.RunAsync(adb, new[] { "connect", serial }, null,
                connectTimeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException(
                "ADB-forbindelsen til TV'et tog for lang tid. Tjek, at TV'et er tændt, " +
                "på samme netværk, og at netværksdebugging er slået til på TV'et.");
        }
        devices = await GetDevicesAsync(adb, ct);
        var device = devices.FirstOrDefault(d => d.Serial == serial);

        if (device is { IsAuthorized: true })
        {
            progress?.Report("Forbundet til TV'et via ADB.");
            return device;
        }
        if (device is { IsUnauthorized: true } ||
            connect.Output.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException(
                "TV'et venter på godkendelse: Se på TV-skærmen og vælg " +
                "\"Tillad USB-debugging?\" → Tillad (sæt gerne flueben i \"Tillad altid\"). " +
                "Tryk derefter INSTALLÉR APK igen.");
        }
        throw new IOException(
            "Kunne ikke forbinde til TV'et via ADB. Tjek på TV'et: " +
            "Indstillinger → Enhedspræferencer → Om → tryk 7 gange på Build for at slå " +
            "udviklerindstillinger til, og slå derefter USB-debugging / netværksdebugging til " +
            "under Udviklerindstillinger. TV og computer skal være på samme netværk.");
    }

    /// <summary>TJEK ADB-FORBINDELSE: reel status på dansk.</summary>
    public async Task<(bool Ok, string Message)> CheckAsync(string? tvHost,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        string adb;
        try
        {
            adb = await EnsureAdbAsync(progress, ct);
        }
        catch (IOException ex)
        {
            return (false, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, "ADB kunne ikke klargøres. Tjek internetforbindelsen og prøv igen.");
        }

        IReadOnlyList<AdbDevice> devices;
        try
        {
            devices = await GetDevicesAsync(adb, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, "ADB svarede ikke. Luk og åbn appen igen, eller genstart TV'et.");
        }
        var authorized = devices.Where(d => d.IsAuthorized).ToList();
        if (authorized.Count > 0)
            return (true, $"ADB klar ({adb}). Godkendt enhed: {string.Join(", ", authorized.Select(d => d.Serial))}.");
        if (devices.Any(d => d.IsUnauthorized))
            return (false, "ADB fundet, men enheden venter på godkendelse: vælg \"Tillad USB-debugging?\" → Tillad på TV-skærmen.");
        if (!string.IsNullOrWhiteSpace(tvHost))
        {
            try
            {
                var device = await ConnectToTvAsync(adb, tvHost, progress, ct);
                return (true, $"ADB klar ({adb}). TV forbundet og godkendt ({device.Serial}).");
            }
            catch (IOException ex)
            {
                return (false, ex.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (false, "ADB-forbindelsen fejlede uventet. Prøv igen om lidt.");
            }
        }
        return (false, $"ADB fundet ({adb}), men ingen enhed er forbundet endnu. " +
                       "Forbind til TV'et først, så kan appen forbinde via netværket.");
    }

    /// <summary>Installér en APK på TV'et (netværk eller USB) med dansk fremdrift/resultat.</summary>
    public async Task<(bool Ok, string Message)> InstallApkAsync(string apkPath, string? tvHost,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (!File.Exists(apkPath))
            return (false, "APK-filen findes ikke længere — vælg den igen med VÆLG APK.");
        if (!apkPath.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            return (false, "Den valgte fil er ikke en .apk-fil.");

        string adb;
        AdbDevice device;
        try
        {
            adb = await EnsureAdbAsync(progress, ct);
            device = await ConnectToTvAsync(adb, tvHost, progress, ct);
        }
        catch (IOException ex)
        {
            return (false, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, "ADB kunne ikke klargøres. Tjek internetforbindelsen og prøv igen.");
        }

        progress?.Report($"Installerer {Path.GetFileName(apkPath)} på TV'et … (kan tage et minut)");
        using var installTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        installTimeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            var result = await _runner.RunAsync(adb,
                new[] { "-s", device.Serial, "install", "-r", apkPath }, null,
                installTimeout.Token);
            return ParseInstallResult(result, Path.GetFileName(apkPath));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false,
                "Installationen tog for lang tid og blev afbrudt. Tjek TV-skærmen for en " +
                "godkendelsesdialog, og prøv igen.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, "Installationen fejlede uventet. Prøv igen om lidt.");
        }
    }

    /// <summary>Oversæt `adb install`-output til dansk resultat/handling.</summary>
    public static (bool Ok, string Message) ParseInstallResult(ProcessResult result, string fileName)
    {
        var output = result.Output;
        if (result.ExitCode == 0 && output.Contains("Success", StringComparison.OrdinalIgnoreCase))
            return (true, $"APK installeret på TV'et: {fileName}. Find appen under Apps på TV'et.");

        var failure = ExtractFailureCode(output);
        var explanation = failure switch
        {
            "INSTALL_FAILED_VERSION_DOWNGRADE" =>
                "Den installerede version på TV'et er nyere end APK'en. Afinstallér den gamle app på TV'et først, eller brug en nyere APK.",
            "INSTALL_FAILED_INSUFFICIENT_STORAGE" =>
                "Der er ikke plads nok på TV'et. Slet nogle apps på TV'et og prøv igen.",
            "INSTALL_FAILED_NO_MATCHING_ABIS" =>
                "APK'en passer ikke til TV'ets processor-arkitektur. Brug en APK bygget til TV'et (typisk armeabi-v7a/arm64).",
            "INSTALL_FAILED_INVALID_APK" or "INSTALL_PARSE_FAILED_NOT_APK" =>
                "Filen er ikke en gyldig APK, eller den er beskadiget. Hent den igen og prøv en gang til.",
            "INSTALL_FAILED_UPDATE_INCOMPATIBLE" or "INSTALL_FAILED_SHARED_USER_INCOMPATIBLE" =>
                "APK'en er signeret med en anden nøgle end den installerede app. Afinstallér den gamle app på TV'et først.",
            "INSTALL_FAILED_OLDER_SDK" =>
                "APK'en kræver en nyere Android-version, end TV'et har.",
            "INSTALL_FAILED_NEWER_SDK" =>
                "APK'en er bygget til en ældre Android-version, end TV'et accepterer.",
            "INSTALL_FAILED_USER_RESTRICTED" =>
                "TV'et blokerede installationen. Tillad installation fra ukendte kilder på TV'et og prøv igen.",
            _ => null
        };
        if (explanation is not null)
            return (false, $"Installation fejlede ({failure}): {explanation}");
        // Ukendt fejl: vis kun fejlkoden, aldrig rå engelsk adb-output.
        return (false, "Installation fejlede" +
                       (failure is not null ? $" ({failure})" : "") +
                       ". Tjek TV-skærmen for en godkendelsesdialog, og prøv igen.");
    }

    private static string? ExtractFailureCode(string output)
    {
        var marker = "Failure [";
        var start = output.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        start += marker.Length;
        var end = output.IndexOf(']', start);
        if (end <= start) return null;
        return output[start..end].Split(':')[0].Trim();
    }

}
