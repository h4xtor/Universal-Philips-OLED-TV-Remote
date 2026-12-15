using System.IO.Compression;
using System.Text.Json;

namespace PhilipsRemote.Core.Epg;

/// <summary>
/// Henter TV-guiden nativt fra EPGShare01-feedet (HttpClient + gzip — ingen
/// CORS-begrænsning som i browser-demoen) og cacher den lokalt som JSON, så
/// guiden også virker ved opstart uden net. Fejler hentningen, bruges cachen.
/// </summary>
public sealed class EpgService
{
    /// <summary>Så gammel må cachen være, før der hentes frisk automatisk.</summary>
    public static readonly TimeSpan MaxCacheAge = TimeSpan.FromHours(12);

    private readonly HttpClient _http;
    private readonly string _cachePath;
    private readonly string _feedUrl;
    // Opstartshentning og OPDATÉR GUIDE må ikke skrive cachen samtidig.
    private readonly SemaphoreSlim _gate = new(1, 1);

    public EpgService(HttpClient http, string cachePath, string feedUrl = EpgChannels.FeedUrl)
    {
        _http = http;
        _cachePath = cachePath;
        _feedUrl = feedUrl;
    }

    /// <summary>
    /// Guiden til visning: frisk cache bruges direkte; ellers hentes der
    /// live, og ved netværksfejl faldes der tilbage til cachen (som kan
    /// være null, hvis der aldrig er hentet noget).
    /// </summary>
    public async Task<EpgGuide?> GetGuideAsync(bool forceRefresh = false,
                                               CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var cached = await LoadCacheAsync(cancellationToken).ConfigureAwait(false);
            if (!forceRefresh && cached is not null &&
                DateTimeOffset.UtcNow - cached.FetchedAt < MaxCacheAge)
                return cached;

            try
            {
                return await FetchAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return cached;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Henter feedet live, parser det og gemmer det i cachen.</summary>
    public async Task<EpgGuide> FetchAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync(
            _feedUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var body = await response.Content
            .ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var gzip = new GZipStream(body, CompressionMode.Decompress);

        var now = DateTimeOffset.UtcNow;
        // Behold kun programmer fra de seneste 12 timer og frem.
        var guide = XmlTvParser.Parse(gzip, now, keepFrom: now - TimeSpan.FromHours(12));
        try
        {
            await SaveCacheAsync(guide, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cache er bedst-muligt: den friske guide bruges alligevel.
        }
        return guide;
    }

    /// <summary>Læser cachen fra disk. Null, hvis den mangler eller er beskadiget.</summary>
    public async Task<EpgGuide?> LoadCacheAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(_cachePath))
                return null;
            await using var stream = File.OpenRead(_cachePath);
            var dto = await JsonSerializer.DeserializeAsync<CacheDto>(stream,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            // Version 2: nøgler er YouSee-kanalnumre. Ældre caches (nøglet på
            // TV-preset) kasseres, så programmer ikke havner på forkert kanal.
            if (dto is null || dto.Version != 2)
                return null;
            var byChannel = dto.Channels.ToDictionary(
                kv => int.Parse(kv.Key),
                kv => (IReadOnlyList<EpgProgramme>)kv.Value
                    .Select(p => new EpgProgramme(p.Start, p.End, p.Title, p.Description, p.Category, p.SubTitle))
                    .OrderBy(p => p.Start).ToList());
            return new EpgGuide(dto.FetchedAt, byChannel);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task SaveCacheAsync(EpgGuide guide, CancellationToken cancellationToken)
    {
        var dto = new CacheDto
        {
            Version = 2,
            FetchedAt = guide.FetchedAt,
            Channels = guide.ByChannelNumber.ToDictionary(
                kv => kv.Key.ToString(),
                kv => kv.Value.Select(p => new ProgrammeDto
                {
                    Start = p.Start, End = p.End, Title = p.Title,
                    Description = p.Description, Category = p.Category, SubTitle = p.SubTitle,
                }).ToList()),
        };
        var directory = Path.GetDirectoryName(_cachePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        await using var stream = File.Create(_cachePath);
        await JsonSerializer.SerializeAsync(stream, dto, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private sealed class CacheDto
    {
        public int Version { get; set; }
        public DateTimeOffset FetchedAt { get; set; }
        public Dictionary<string, List<ProgrammeDto>> Channels { get; set; } = new();
    }

    private sealed class ProgrammeDto
    {
        public DateTimeOffset Start { get; set; }
        public DateTimeOffset End { get; set; }
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public string Category { get; set; } = "";
        public string SubTitle { get; set; } = "";
    }
}
