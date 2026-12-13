namespace PhilipsRemote.Core.Models;

/// <summary>TV-systeminfo fra GET /6/system (HTTP 1925, uden credentials).</summary>
public sealed record SystemInfo(string? Name, string? Model, string? SerialNumber, string? SoftwareVersion,
    int? ApiVersion = null)
{
    public bool IsReachable => Name is not null || Model is not null;
}

/// <summary>Lydtilstand fra GET /6/audio/volume. Current ligger mellem Min og Max (typisk 0–60).</summary>
public sealed record VolumeState(int Current, bool Muted, int? Min = null, int? Max = null);

/// <summary>Kanal fra TV'ets kanaldatabase. Favoritter er lokale flueben pr. Ccid.</summary>
public sealed record Channel(int Ccid, int Preset, string Name, string ListId = "all")
{
    public bool IsFavorite { get; init; }
}

/// <summary>Installeret app på TV'et. Intent-objektet bevares råt til activities/launch.</summary>
public sealed record TvApplication(string Id, string Label, string? IntentJson = null);

/// <summary>Én Ambilight-stil fra GET /6/ambilight/supportedstyles.</summary>
public sealed record AmbilightStyle(string StyleName, IReadOnlyList<string> Algorithms);

/// <summary>Aktiv Ambilight-konfiguration fra GET /6/ambilight/currentconfiguration.</summary>
public sealed record AmbilightConfiguration(string? StyleName, string? MenuSetting, bool IsExpert = false);
