using PhilipsRemote.Core.Config;
using PhilipsRemote.Core.Epg;
using PhilipsRemote.Core.Reminders;

namespace PhilipsRemote.Tests;

/// <summary>
/// Tests for feature-runden: guide-tidslinjens geometri/filtre
/// (GuideTimeline), program-påmindelser (ProgrammeReminder/ReminderStore)
/// og UI-præferencer (UiPreferencesStore). Alle tider er faste med
/// eksplicit offset, så tests er deterministiske uanset maskinens ur.
/// </summary>
public class GuideTimelineTests
{
    private static readonly TimeSpan Cet = TimeSpan.FromHours(1);

    private static DateTimeOffset At(int day, int hour, int minute = 0, int second = 0) =>
        new(2026, 12, day, hour, minute, second, Cet);

    private static EpgProgramme Prog(
        DateTimeOffset start, DateTimeOffset end, string title = "Program",
        string category = "", string subTitle = "", string description = "") =>
        new(start, end, title, description, category, subTitle);

    // --- Vinduer -------------------------------------------------------

    [Fact]
    public void WindowFor_Now_FloorTilHalvTimeMinus60Minutter()
    {
        var window = GuideTimeline.WindowFor(GuideWindowKind.Now, At(15, 20, 47, 33));

        Assert.Equal(At(15, 19, 30), window.Start);
        Assert.Equal(At(16, 1, 30), window.End);
        Assert.Equal(TimeSpan.FromHours(6), window.Duration);
        Assert.Equal(Cet, window.Start.Offset);
    }

    [Theory]
    [InlineData(20, 0, 19, 0)]    // præcis hel time: floor er timen selv
    [InlineData(20, 29, 19, 0)]
    [InlineData(20, 30, 19, 30)]  // præcis halv time: floor er den selv
    [InlineData(20, 59, 19, 30)]
    public void WindowFor_Now_HalvtimerFloor(int hour, int minute, int startHour, int startMinute)
    {
        var window = GuideTimeline.WindowFor(GuideWindowKind.Now, At(15, hour, minute, 59));

        Assert.Equal(At(15, startHour, startMinute), window.Start);
        Assert.Equal(window.Start + TimeSpan.FromHours(6), window.End);
    }

    [Fact]
    public void WindowFor_Now_EfterMidnatGaarTilbageTilForrigeDag()
    {
        var window = GuideTimeline.WindowFor(GuideWindowKind.Now, At(16, 0, 10));

        Assert.Equal(At(15, 23, 0), window.Start);
        Assert.Equal(At(16, 5, 0), window.End);
    }

    [Fact]
    public void WindowFor_Evening_IDagKl18Plus6Timer()
    {
        var window = GuideTimeline.WindowFor(GuideWindowKind.Evening, At(15, 10, 15));

        Assert.Equal(At(15, 18), window.Start);
        Assert.Equal(At(16, 0), window.End);
        Assert.Equal(TimeSpan.FromHours(6), window.Duration);
    }

    [Fact]
    public void WindowFor_Evening_EfterKl18ErStadigIDagKl18()
    {
        var window = GuideTimeline.WindowFor(GuideWindowKind.Evening, At(15, 21, 45));

        Assert.Equal(At(15, 18), window.Start);
        Assert.Equal(At(16, 0), window.End);
    }

    [Fact]
    public void WindowFor_TomorrowEvening_IMorgenKl18Plus6Timer()
    {
        var window = GuideTimeline.WindowFor(GuideWindowKind.TomorrowEvening, At(15, 21, 45));

        Assert.Equal(At(16, 18), window.Start);
        Assert.Equal(At(17, 0), window.End);
    }

    [Fact]
    public void WindowFor_BrugerNowsOffsetSomLokalVaegtid()
    {
        // 00:30 lokal tid (+01) er stadig 23:30 UTC dagen før; aftenvinduet
        // skal følge vægtiden i now, ikke UTC-datoen.
        var now = At(16, 0, 30);
        var window = GuideTimeline.WindowFor(GuideWindowKind.Evening, now);

        Assert.Equal(At(16, 18), window.Start);
        Assert.Equal(Cet, window.Start.Offset);

        // Anden offset (sommertid) bevares også.
        var summer = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.FromHours(2));
        var summerWindow = GuideTimeline.WindowFor(GuideWindowKind.Evening, summer);
        Assert.Equal(new DateTimeOffset(2026, 7, 1, 18, 0, 0, TimeSpan.FromHours(2)),
                     summerWindow.Start);
    }

    [Fact]
    public void WindowFor_UkendtSlagsKaster()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => GuideTimeline.WindowFor((GuideWindowKind)99, At(15, 20)));
    }

    [Fact]
    public void Shift_FlytterBeggeEnderOgBeholderLaengden()
    {
        var window = GuideTimeline.WindowFor(GuideWindowKind.Evening, At(15, 10));

        var forward = GuideTimeline.Shift(window, TimeSpan.FromHours(2));
        Assert.Equal(At(15, 20), forward.Start);
        Assert.Equal(At(16, 2), forward.End);
        Assert.Equal(window.Duration, forward.Duration);

        var back = GuideTimeline.Shift(window, TimeSpan.FromMinutes(-90));
        Assert.Equal(At(15, 16, 30), back.Start);
        Assert.Equal(At(15, 22, 30), back.End);
    }

    // --- Geometri ------------------------------------------------------

    private static readonly GuideTimeWindow EveningWindow =
        new(At(15, 18), At(16, 0)); // 360 minutter

    [Fact]
    public void XForTime_OgWidthForDuration_UdenClamp()
    {
        Assert.Equal(0, GuideTimeline.XForTime(EveningWindow, At(15, 18), 2));
        Assert.Equal(120, GuideTimeline.XForTime(EveningWindow, At(15, 19), 2));
        Assert.Equal(720, GuideTimeline.XForTime(EveningWindow, At(16, 0), 2));
        // Før/efter vinduet: negativ / over bredden, ingen clamp.
        Assert.Equal(-60, GuideTimeline.XForTime(EveningWindow, At(15, 17, 30), 2));
        Assert.Equal(840, GuideTimeline.XForTime(EveningWindow, At(16, 1), 2));

        Assert.Equal(90, GuideTimeline.WidthForDuration(TimeSpan.FromMinutes(45), 2));
        Assert.Equal(0, GuideTimeline.WidthForDuration(TimeSpan.Zero, 2));
    }

    [Fact]
    public void BlockBounds_ProgramIndeIVinduet()
    {
        var bounds = GuideTimeline.BlockBounds(
            EveningWindow, Prog(At(15, 19), At(15, 20, 30)), pixelsPerMinute: 2);

        Assert.NotNull(bounds);
        Assert.Equal(120, bounds.Value.Left);
        Assert.Equal(180, bounds.Value.Width);
    }

    [Fact]
    public void BlockBounds_KlippesIVenstreEnde()
    {
        // Startede før vinduet: venstre kant klippes til 0.
        var bounds = GuideTimeline.BlockBounds(
            EveningWindow, Prog(At(15, 17), At(15, 18, 45)), pixelsPerMinute: 2);

        Assert.NotNull(bounds);
        Assert.Equal(0, bounds.Value.Left);
        Assert.Equal(90, bounds.Value.Width);
    }

    [Fact]
    public void BlockBounds_KlippesIHoejreEnde()
    {
        var bounds = GuideTimeline.BlockBounds(
            EveningWindow, Prog(At(15, 23, 30), At(16, 1)), pixelsPerMinute: 2);

        Assert.NotNull(bounds);
        Assert.Equal(660, bounds.Value.Left);
        Assert.Equal(60, bounds.Value.Width);
    }

    [Fact]
    public void BlockBounds_KlippesIBeggeEnder()
    {
        // Programmet dækker hele vinduet og mere til.
        var bounds = GuideTimeline.BlockBounds(
            EveningWindow, Prog(At(15, 12), At(16, 6)), pixelsPerMinute: 2);

        Assert.NotNull(bounds);
        Assert.Equal(0, bounds.Value.Left);
        Assert.Equal(720, bounds.Value.Width);
    }

    [Fact]
    public void BlockBounds_UdenOverlapErNull()
    {
        Assert.Null(GuideTimeline.BlockBounds(
            EveningWindow, Prog(At(15, 16), At(15, 17, 59)), 2)); // helt før
        Assert.Null(GuideTimeline.BlockBounds(
            EveningWindow, Prog(At(16, 0, 1), At(16, 1)), 2));    // helt efter
        Assert.Null(GuideTimeline.BlockBounds(
            EveningWindow, Prog(At(15, 17), At(15, 18)), 2));     // slutter præcis ved start
        Assert.Null(GuideTimeline.BlockBounds(
            EveningWindow, Prog(At(16, 0), At(16, 1)), 2));       // starter præcis ved slut
        Assert.Null(GuideTimeline.BlockBounds(
            EveningWindow, Prog(At(15, 20), At(15, 20)), 2));     // nul varighed
    }

    [Fact]
    public void NowLineX_IndeOgUde()
    {
        Assert.Equal(0, GuideTimeline.NowLineX(EveningWindow, At(15, 18), 2));
        Assert.Equal(240, GuideTimeline.NowLineX(EveningWindow, At(15, 20), 2));
        Assert.Null(GuideTimeline.NowLineX(EveningWindow, At(15, 17, 59), 2));
        Assert.Null(GuideTimeline.NowLineX(EveningWindow, At(16, 0), 2)); // slut er eksklusiv
        Assert.Null(GuideTimeline.NowLineX(EveningWindow, At(16, 3), 2));
    }

    [Fact]
    public void ProgressPercent_FoerMellemEfter()
    {
        var programme = Prog(At(15, 20), At(15, 21));

        Assert.Equal(0, GuideTimeline.ProgressPercent(programme, At(15, 19, 30)));
        Assert.Equal(0, GuideTimeline.ProgressPercent(programme, At(15, 20)));
        Assert.Equal(25, GuideTimeline.ProgressPercent(programme, At(15, 20, 15)));
        Assert.Equal(50, GuideTimeline.ProgressPercent(programme, At(15, 20, 30)));
        Assert.Equal(100, GuideTimeline.ProgressPercent(programme, At(15, 21)));
        Assert.Equal(100, GuideTimeline.ProgressPercent(programme, At(15, 22)));
    }

    // --- Søge-/genre-filter ---------------------------------------------

    private static readonly EpgProgramme Film = Prog(
        At(15, 20), At(15, 22), title: "Beck: Vilhelm", category: "Film",
        subTitle: "Svensk krimi", description: "En detektiv i Stockholm.");

    [Fact]
    public void Matches_TomQueryOgIngenGenreMatcherAlt()
    {
        Assert.True(GuideTimeline.Matches(Film, null, null));
        Assert.True(GuideTimeline.Matches(Film, "", ""));
        Assert.True(GuideTimeline.Matches(Film, "   ", "Alle"));
        Assert.True(GuideTimeline.Matches(Film, null, "alle"));
        Assert.True(GuideTimeline.Matches(Film, null, " ALLE "));
    }

    [Fact]
    public void Matches_QuerySoegerCaseInsensitivtITitelUndertitelBeskrivelse()
    {
        Assert.True(GuideTimeline.Matches(Film, "beck", null));       // titel
        Assert.True(GuideTimeline.Matches(Film, "VILHELM", null));    // titel, store bogstaver
        Assert.True(GuideTimeline.Matches(Film, "krimi", null));      // undertitel
        Assert.True(GuideTimeline.Matches(Film, "stockholm", null));  // beskrivelse
        Assert.True(GuideTimeline.Matches(Film, "  beck  ", null));   // trimmes
        Assert.False(GuideTimeline.Matches(Film, "nyheder", null));
    }

    [Fact]
    public void Matches_GenreMatcherKategoriCaseInsensitivtMenPraecist()
    {
        Assert.True(GuideTimeline.Matches(Film, null, "Film"));
        Assert.True(GuideTimeline.Matches(Film, null, "film"));
        Assert.False(GuideTimeline.Matches(Film, null, "Fil"));   // ikke delstreng
        Assert.False(GuideTimeline.Matches(Film, null, "Serier"));
    }

    [Fact]
    public void Matches_QueryOgGenreSkalBeggeHolde()
    {
        Assert.True(GuideTimeline.Matches(Film, "beck", "Film"));
        Assert.False(GuideTimeline.Matches(Film, "beck", "Serier"));
        Assert.False(GuideTimeline.Matches(Film, "nyheder", "Film"));
    }

    [Fact]
    public void Genres_SorteretEfterHyppighedDerefterNavn()
    {
        var programmes = new[]
        {
            Prog(At(15, 18), At(15, 19), category: "Serier"),
            Prog(At(15, 19), At(15, 20), category: "Film"),
            Prog(At(15, 20), At(15, 21), category: "Nyheder"),
            Prog(At(15, 21), At(15, 22), category: "Film"),
            Prog(At(15, 22), At(15, 23), category: "Film"),
            Prog(At(15, 23), At(16, 0), category: "Serier"),
            Prog(At(16, 0), At(16, 1), category: "Sport"),
            Prog(At(16, 1), At(16, 2), category: "Børn"),
        };

        // Film x3, Serier x2, derefter Børn/Nyheder/Sport x1 alfabetisk.
        Assert.Equal(new[] { "Film", "Serier", "Børn", "Nyheder", "Sport" },
                     GuideTimeline.Genres(programmes));
    }

    [Fact]
    public void Genres_UdeladerTommeOgSlaarCaseVarianterSammen()
    {
        var programmes = new[]
        {
            Prog(At(15, 18), At(15, 19), category: ""),
            Prog(At(15, 19), At(15, 20), category: "   "),
            Prog(At(15, 20), At(15, 21), category: "Film"),
            Prog(At(15, 21), At(15, 22), category: "film"),
            Prog(At(15, 22), At(15, 23), category: " Film "),
        };

        Assert.Equal(new[] { "Film" }, GuideTimeline.Genres(programmes));
        Assert.Empty(GuideTimeline.Genres(Array.Empty<EpgProgramme>()));
    }
}

public class ReminderTests
{
    private static readonly TimeSpan Cet = TimeSpan.FromHours(1);
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 19, 0, 0, Cet);

    private static DateTimeOffset At(int hour, int minute = 0) =>
        new(2026, 12, 15, hour, minute, 0, Cet);

    private static EpgProgramme Prog(int startHour, int endHour, string title = "Aftenfilm",
                                     string category = "Film") =>
        new(At(startHour), At(endHour), title, "", category, "");

    private static ProgrammeReminder Reminder(int startHour, int endHour, string title = "Aftenfilm",
                                              string channel = "DR1", int? preset = 1, int ccid = 101) =>
        ProgrammeReminder.TryCreate(channel, preset, ccid, Prog(startHour, endHour, title), Now)
        ?? throw new InvalidOperationException("Test-påmindelse skulle kunne oprettes.");

    /// <summary>Temp-fil, der ryddes op efter testen (også .tmp-rester).</summary>
    private sealed class TempFile : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"philips-reminders-{Guid.NewGuid():N}.json");

        public void Dispose()
        {
            if (File.Exists(Path)) File.Delete(Path);
            if (File.Exists(Path + ".tmp")) File.Delete(Path + ".tmp");
        }
    }

    // --- TryCreate / IsDue / IsExpired ----------------------------------

    [Fact]
    public void TryCreate_KommendeProgram_GiverPaamindelseMedFelter()
    {
        var reminder = ProgrammeReminder.TryCreate("DR1", 1, 101, Prog(20, 22), Now);

        Assert.NotNull(reminder);
        Assert.Equal("DR1", reminder.ChannelName);
        Assert.Equal(1, reminder.Preset);
        Assert.Equal(101, reminder.Ccid);
        Assert.Equal("Aftenfilm", reminder.Title);
        Assert.Equal(At(20), reminder.Start);
        Assert.Equal(At(22), reminder.End);
        Assert.Equal("Film", reminder.Category);
        Assert.False(string.IsNullOrWhiteSpace(reminder.Id));
    }

    [Fact]
    public void TryCreate_StartetProgramAfvises()
    {
        // Start præcis nu, igangværende og afsluttet: ingen påmindelse.
        Assert.Null(ProgrammeReminder.TryCreate("DR1", 1, 101, Prog(19, 20), Now));
        Assert.Null(ProgrammeReminder.TryCreate("DR1", 1, 101, Prog(18, 20), Now));
        Assert.Null(ProgrammeReminder.TryCreate("DR1", 1, 101, Prog(16, 18), Now));
        // Et minut før start er stadig ok.
        Assert.NotNull(ProgrammeReminder.TryCreate(
            "DR1", 1, 101, Prog(20, 21), At(19, 59)));
    }

    [Fact]
    public void TryCreate_IdErDeterministisk()
    {
        var a = Reminder(20, 22);
        var b = Reminder(20, 22);
        Assert.Equal(a.Id, b.Id);

        // Samme starttidspunkt skrevet med anden offset giver samme Id.
        var utcProgramme = new EpgProgramme(
            new DateTimeOffset(2026, 12, 15, 19, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 15, 21, 0, 0, TimeSpan.Zero),
            "Aftenfilm", "", "Film", "");
        var c = ProgrammeReminder.TryCreate("DR1", 1, 101, utcProgramme, At(18));
        Assert.NotNull(c);
        Assert.Equal(a.Id, c.Id);

        // Anden titel, kanal eller starttid giver andet Id.
        Assert.NotEqual(a.Id, Reminder(20, 22, title: "Anden film").Id);
        Assert.NotEqual(a.Id, Reminder(20, 22, channel: "TV 2").Id);
        Assert.NotEqual(a.Id, Reminder(21, 22).Id);
    }

    [Fact]
    public void IsDue_OgIsExpired_Graenser()
    {
        var reminder = Reminder(20, 22);

        Assert.False(reminder.IsDue(At(19, 59)));
        Assert.True(reminder.IsDue(At(20)));       // start er med
        Assert.True(reminder.IsDue(At(21, 59)));
        Assert.False(reminder.IsDue(At(22)));      // slut er ikke med

        Assert.False(reminder.IsExpired(At(21, 59)));
        Assert.True(reminder.IsExpired(At(22)));   // slut = udløbet
        Assert.True(reminder.IsExpired(At(23)));
    }

    // --- ReminderStore ---------------------------------------------------

    [Fact]
    public void Store_AddSortererEfterStartOgAfviserDublet()
    {
        using var file = new TempFile();
        var store = new ReminderStore(file.Path);
        Assert.Empty(store.Reminders);

        Assert.True(store.Add(Reminder(22, 23, title: "Sen film")));
        Assert.True(store.Add(Reminder(20, 21, title: "Tidlig film")));
        Assert.False(store.Add(Reminder(20, 21, title: "Tidlig film"))); // dublet
        Assert.Equal(2, store.Reminders.Count);
        Assert.Equal("Tidlig film", store.Reminders[0].Title);
        Assert.Equal("Sen film", store.Reminders[1].Title);
    }

    [Fact]
    public void Store_Remove()
    {
        using var file = new TempFile();
        var store = new ReminderStore(file.Path);
        var reminder = Reminder(20, 21);
        store.Add(reminder);

        Assert.False(store.Remove("findes-ikke"));
        Assert.True(store.Remove(reminder.Id));
        Assert.Empty(store.Reminders);
        Assert.False(store.Remove(reminder.Id));
        Assert.Empty(new ReminderStore(file.Path).Reminders); // gemt
    }

    [Fact]
    public void Store_PersistensPaaTvaersAfNyInstans()
    {
        using var file = new TempFile();
        var store = new ReminderStore(file.Path);
        store.Add(Reminder(20, 22));
        store.Add(Reminder(21, 22, title: "Nyheder", channel: "TV 2 News",
                           preset: null, ccid: 202));

        var reloaded = new ReminderStore(file.Path);
        Assert.Equal(2, reloaded.Reminders.Count);
        var first = reloaded.Reminders[0];
        Assert.Equal("DR1", first.ChannelName);
        Assert.Equal(1, first.Preset);
        Assert.Equal(101, first.Ccid);
        Assert.Equal("Aftenfilm", first.Title);
        Assert.Equal(At(20), first.Start);
        Assert.Equal(At(22), first.End);
        Assert.Equal("Film", first.Category);
        Assert.Null(reloaded.Reminders[1].Preset); // null-preset overlever
        Assert.Equal(store.Reminders.Select(r => r.Id),
                     reloaded.Reminders.Select(r => r.Id));
    }

    [Fact]
    public void Store_TakeDue_ReturnererForfaldneFjernerUdlobneOgPersisterer()
    {
        using var file = new TempFile();
        var store = new ReminderStore(file.Path);
        // Oprettet "tidligere" (Now=19:00), så alle starter i fremtiden dengang.
        store.Add(Reminder(20, 21, title: "Udløbet"));    // slut før take-tidspunkt
        store.Add(Reminder(21, 23, title: "Forfalden"));  // igangværende
        store.Add(Reminder(23, 23, title: "Kommende") with { End = At(23, 59) });

        var due = store.TakeDue(At(21, 30));

        Assert.Single(due);
        Assert.Equal("Forfalden", due[0].Title);
        // Både forfalden og udløbet er væk; kun den kommende er tilbage.
        Assert.Single(store.Reminders);
        Assert.Equal("Kommende", store.Reminders[0].Title);
        // Persisteret: ny instans ser samme lager.
        var reloaded = new ReminderStore(file.Path);
        Assert.Single(reloaded.Reminders);
        Assert.Equal("Kommende", reloaded.Reminders[0].Title);
        // Anden TakeDue på samme tidspunkt giver ingenting.
        Assert.Empty(store.TakeDue(At(21, 30)));
    }

    [Fact]
    public void Store_TakeDue_KunUdlobne_RydderOpUdenAtReturnere()
    {
        using var file = new TempFile();
        var store = new ReminderStore(file.Path);
        store.Add(Reminder(20, 21));

        var due = store.TakeDue(At(22));

        Assert.Empty(due);                 // udløbne vises aldrig
        Assert.Empty(store.Reminders);     // men ryddes væk
        Assert.Empty(new ReminderStore(file.Path).Reminders);
    }

    [Fact]
    public void Store_PruneExpired_FjernerKunUdlobne()
    {
        using var file = new TempFile();
        var store = new ReminderStore(file.Path);
        store.Add(Reminder(20, 21, title: "Udløbet 1"));
        store.Add(Reminder(20, 21, title: "Udløbet 2", channel: "TV 2"));
        store.Add(Reminder(21, 23, title: "Igangværende"));
        store.Add(Reminder(23, 23, title: "Kommende") with { End = At(23, 59) });

        var pruned = store.PruneExpired(At(21, 30));

        Assert.Equal(2, pruned.Count);
        Assert.Equal(2, store.Reminders.Count);
        Assert.Equal("Igangværende", store.Reminders[0].Title);
        Assert.Equal(2, new ReminderStore(file.Path).Reminders.Count);
        Assert.Empty(store.PruneExpired(At(21, 30))); // intet mere at rydde
    }

    [Fact]
    public void Store_ManglendeOgBeskadigetFilGiverTomListe()
    {
        using var file = new TempFile();
        Assert.Empty(new ReminderStore(file.Path).Reminders); // mangler

        File.WriteAllText(file.Path, "dette er ikke json {{{");
        Assert.Empty(new ReminderStore(file.Path).Reminders);

        File.WriteAllText(file.Path, "{\"forkert\": \"form\"}");
        Assert.Empty(new ReminderStore(file.Path).Reminders);

        File.WriteAllText(file.Path, "42");
        Assert.Empty(new ReminderStore(file.Path).Reminders);

        File.WriteAllText(file.Path, "");
        Assert.Empty(new ReminderStore(file.Path).Reminders);
    }

    [Fact]
    public void Store_BeskadigetFilKanOverskrivesMedNyPaamindelse()
    {
        using var file = new TempFile();
        File.WriteAllText(file.Path, "ødelagt");

        var store = new ReminderStore(file.Path);
        Assert.True(store.Add(Reminder(20, 21)));
        Assert.Single(new ReminderStore(file.Path).Reminders);
    }

    [Fact]
    public void Store_DubletterIFilenDeduplikeresVedIndlaesning()
    {
        using var file = new TempFile();
        var store = new ReminderStore(file.Path);
        var reminder = Reminder(20, 21);
        store.Add(reminder);

        // Håndredigeret fil med samme påmindelse to gange.
        var json = File.ReadAllText(file.Path).Trim();
        var inner = json[1..^1]; // fjern [ ]
        File.WriteAllText(file.Path, $"[{inner},{inner}]");

        Assert.Single(new ReminderStore(file.Path).Reminders);
    }
}

public class UiPreferencesTests
{
    private sealed class TempFile : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"philips-uiprefs-{Guid.NewGuid():N}.json");

        public void Dispose()
        {
            if (File.Exists(Path)) File.Delete(Path);
            if (File.Exists(Path + ".tmp")) File.Delete(Path + ".tmp");
        }
    }

    [Fact]
    public void Defaults_ManglendeFil()
    {
        using var file = new TempFile();
        var store = new UiPreferencesStore(file.Path);

        Assert.False(store.Current.MiniMode);
        Assert.True(store.Current.GuideGridView);
        Assert.Equal(new UiPreferences(), store.Current);
    }

    [Fact]
    public void Set_PersistererOgBeholderDetAndetFelt()
    {
        using var file = new TempFile();
        var store = new UiPreferencesStore(file.Path);

        store.SetMiniMode(true);
        Assert.True(store.Current.MiniMode);
        Assert.True(store.Current.GuideGridView); // urørt

        store.SetGuideGridView(false);
        Assert.True(store.Current.MiniMode);      // urørt
        Assert.False(store.Current.GuideGridView);

        var reloaded = new UiPreferencesStore(file.Path);
        Assert.True(reloaded.Current.MiniMode);
        Assert.False(reloaded.Current.GuideGridView);

        reloaded.SetMiniMode(false);
        var again = new UiPreferencesStore(file.Path);
        Assert.False(again.Current.MiniMode);
        Assert.False(again.Current.GuideGridView);
    }

    [Fact]
    public void BeskadigetFilGiverDefaultsOgKanOverskrives()
    {
        using var file = new TempFile();
        File.WriteAllText(file.Path, "ikke json {{{");

        var store = new UiPreferencesStore(file.Path);
        Assert.Equal(new UiPreferences(), store.Current);

        store.SetMiniMode(true);
        Assert.True(new UiPreferencesStore(file.Path).Current.MiniMode);
    }

    [Fact]
    public void HalvOgUkendtJsonLaesesRobust()
    {
        using var file = new TempFile();

        // Kun ét felt: det andet får default.
        File.WriteAllText(file.Path, "{\"MiniMode\": true}");
        var partial = new UiPreferencesStore(file.Path);
        Assert.True(partial.Current.MiniMode);
        Assert.True(partial.Current.GuideGridView);

        // Forkert type ignoreres, ukendte felter ignoreres.
        File.WriteAllText(file.Path,
            "{\"MiniMode\": \"ja\", \"GuideGridView\": false, \"FremtidigtFelt\": 123}");
        var robust = new UiPreferencesStore(file.Path);
        Assert.False(robust.Current.MiniMode);
        Assert.False(robust.Current.GuideGridView);

        // Ikke et objekt: defaults.
        File.WriteAllText(file.Path, "[1,2,3]");
        Assert.Equal(new UiPreferences(), new UiPreferencesStore(file.Path).Current);
    }
}
