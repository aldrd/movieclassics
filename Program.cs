// MovieClassics — builder of the "cinema classics" tables.
//
//   IMDb: official bulk datasets (title.basics + title.ratings) give ratings
//         and vote counts for every title; the top of each year is taken by
//         the number of votes.
//   TMDB: find by IMDb id, then details in ru/en — poster path, Russian and
//         English titles/descriptions. Cached locally so monthly runs only
//         fetch what is new.
//
// Output: docs/ with data/movies.json, data/series.json, data/meta.json and
// index.html — ready to be published to GitHub Pages.

using System.IO.Compression;
using System.Net.Http.Json;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

// ---- configuration --------------------------------------------------------

const string TmdbKey = "ae8be8be239638a89b02d125bf8d5458";
const int MovieFirstYear = 1937;
const int MovieYearQuota = 50;
const int SeriesFirstYear = 1980;
const int SeriesYearQuota = 50;
// Yearly composition: 80% of the quota is the most voted titles with a RU
// description, the rest are the highest-rated of the year's top-200 by votes
// that missed the votes part. Candidates are overfetched to the whole
// top-200 so the rating picks (and description backfill) are covered.
const int PoolPerYear = 200;
// Kids movies: a top of their own on the same principle, 25 a year (20 by
// votes + 5 by rating). The pool is the year's most voted movies whose
// genres could pass the kids rule; the age rating is checked after TMDB.
// Fewer than 25 when the year has no more with a description and a poster.
const int KidsYearQuota = 25;
const int KidsPoolPerYear = 100;
const int KidsMinVotes = 1000;
// Titles rated below this never enter a top: the next candidate of the year
// takes the slot.
const double MinRating = 5.0;
// New releases are still gathering votes and would miss the top until they
// catch up: a title out less than five months with enough votes and a high
// rating enters its year's top on top of the quota.
const int FreshDays = 153;
const int FreshMinVotes = 1000;
const double FreshMinRating = 7.0;
// Russian tops from Kinopoisk (poiskkino.dev API), shown merged with the
// IMDb tops in the Russian UI: the same yearly principle, rated by KP.
const int RuMovieYearQuota = 20;
const int RuSeriesYearQuota = 10;
const int RuPoolPerYear = 100;
const int RuMinVotes = 1000;        // past years
const int RuMinVotesCurrent = 100;  // the current year is still gathering votes
// Russian books (LitRes, LiveLib's ratings): per year written.
const int RuBookYearQuota = 15;
const int RuBookPoolPerYear = 60;
const int RuBookMinRatings = 500;         // LiveLib's ratings, past years
const int RuBookMinRatingsLast = 100;     // last year: still gathering them
const int RuBookMinRatingsCurrent = 30;   // the current year
const double RuBookMinRating = 3.6;
const int RuBookCardsPerRun = 3000;
// The years' books from Hardcover (the top beside Wikidata's classics).
const int HcFirstYear = 1950;
const int HcYearQuota = 15;
const int HcPoolPerYear = 60;
const int HcMinUsers = 300;          // readers, past years
const int HcMinUsersLast = 100;      // last year: still coming
const int HcMinUsersCurrent = 30;    // the current year
const double HcMinRating = 3.5;
// The yearly quota leaves no room for new Russian releases (a year's hits
// take it): one out less than five months, rated above 7 by enough people,
// joins its year's top on top of the quota — a few series a month.
const int RuFreshMinVotes = 1000;
const double RuFreshMinRating = 7.0;
// Russian series: the year's ten as above, then the new releases, then
// the notable ones (rated 7+ by 10 000+ people, most voted first) and the
// rest by votes up to thirty a year at least. A series rated above 7 by
// more than 10 000 people is always in, past the thirty.
const int RuSeriesYearMin = 30;
const int RuNotableMinVotes = 10000;
const double RuNotableMinRating = 7.0;
const int RuMustMinVotes = 10000;
const double RuMustMinRating = 7.0;

var smoke = args.Contains("--smoke"); // small run to validate the pipeline fast

var root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "MovieClassics.csproj")))
{
    var parent = Path.GetDirectoryName(root);
    if (parent == null) throw new InvalidOperationException("project root not found");
    root = parent;
}
var cacheDir = Path.Combine(root, "cache");
var docsDir = Path.Combine(root, "docs");
Directory.CreateDirectory(cacheDir);
Directory.CreateDirectory(Path.Combine(docsDir, "data"));

// The data as published before this run, kept aside: a file that comes out
// empty or much shorter (a source down, a failed request) is put back
// before meta.json is written (PublishGuard at the end).
var lastGoodDir = Path.Combine(cacheDir, "last-good");
var lastGood = PublishGuard.Snapshot(Path.Combine(docsDir, "data"), lastGoodDir);

var currentYear = DateTime.UtcNow.Year;
// LitRes's Russian sections: modern Russian prose, Russian classics, Russian
// fantasy, poetry, drama, Old Russian; (genre, pages of popular, pages of new).
var RuBookGenres = new (int Genre, int Popular, int New)[] { (5210, 15, 3), (5297, 10, 1), (5229, 10, 3), (10815, 3, 1), (201703, 3, 1), (5302, 2, 0) };
var yearFraction = Math.Clamp(
    DateTime.UtcNow.DayOfYear / (DateTime.IsLeapYear(DateTime.UtcNow.Year) ? 366.0 : 365.0),
    0.0, 1.0);

int YearQuota(int quota, int year) =>
    year == currentYear ? Math.Max(1, (int)Math.Round(quota * yearFraction)) : quota;

Console.WriteLine($"MovieClassics: фильмы {MovieFirstYear}+, сериалы {SeriesFirstYear}+ " +
                  $"(по {MovieYearQuota}/год: 40 по голосам + 10 по рейтингу из топ-{PoolPerYear}); {currentYear}: " +
                  $"{YearQuota(MovieYearQuota, currentYear)} фильмов / {YearQuota(SeriesYearQuota, currentYear)} сериалов " +
                  $"({yearFraction:P0} года прошло){(smoke ? " [SMOKE]" : "")}");

using var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All });
http.Timeout = TimeSpan.FromSeconds(30);
http.DefaultRequestHeaders.UserAgent.ParseAdd("MovieClassics/1.0");

// ---- IMDb datasets ---------------------------------------------------------

var basicsPath = Path.Combine(cacheDir, "title.basics.tsv.gz");
var ratingsPath = Path.Combine(cacheDir, "title.ratings.tsv.gz");
// Votes change daily (new releases gain thousands a week), so the small
// ratings file is fetched every run; the big titles file only weekly — a
// title is listed there long before its release.
await DownloadIfNeededAsync("title.ratings.tsv.gz", ratingsPath, TimeSpan.FromHours(20));
await DownloadIfNeededAsync("title.basics.tsv.gz", basicsPath, TimeSpan.FromDays(7));

Console.WriteLine("Читаю рейтинги…");
var votes = new Dictionary<string, (double Rating, int Count)>();
foreach (var (tconst, rating, count) in ReadRatings(ratingsPath))
{
    votes[tconst] = (rating, count);
}
Console.WriteLine($"  {votes.Count:N0} титлов с рейтингом");

// ---- search catalog (one-off: dotnet run -- --catalog) -----------------------
// The most voted 20 000 movies and 10 000 series of all years, as a compact
// TSV the app ships for title hints: tt-id, year, m/s, votes, RU title, EN title,
// original title (empty when the same as EN), poster path.
if (args.Contains("--catalog"))
{
    const int CatalogMovies = 20_000;
    const int CatalogSeries = 10_000;
    var all = ReadBasics(basicsPath, votes, 1890, 1940, currentYear).ToList();
    var picks = all.Where(r => r.Kind == "movie").OrderByDescending(r => r.Votes).Take(CatalogMovies)
        .Concat(all.Where(r => r.Kind == "series").OrderByDescending(r => r.Votes).Take(CatalogSeries))
        .ToList();

    var catalogCachePath = Path.Combine(cacheDir, "tmdb-cache.json");
    var catalogCache = File.Exists(catalogCachePath)
        ? JsonSerializer.Deserialize<Dictionary<string, TmdbEntry>>(File.ReadAllText(catalogCachePath), new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new()
        : new Dictionary<string, TmdbEntry>();
    var missing = picks.Where(r => !catalogCache.TryGetValue(r.ImdbId, out var e) || (e.TmdbId == null && !e.NotFound)).ToList();
    Console.WriteLine($"Каталог: {picks.Count:N0} титлов, {missing.Count:N0} без данных TMDB");

    var catalogGate = new SemaphoreSlim(8);
    var catalogLock = new object();
    var fetched = 0;
    await Task.WhenAll(missing.Select(async row =>
    {
        await catalogGate.WaitAsync();
        try
        {
            var entry = await FetchTmdbAsync(http, row);
            lock (catalogLock)
            {
                catalogCache[row.ImdbId] = entry;
                if (++fetched % 500 == 0)
                {
                    Console.Write($"\r  TMDB {fetched}/{missing.Count}");
                    SaveCache(catalogCachePath, catalogCache);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"\n  ! {row.ImdbId} {row.Title}: {ex.Message}");
        }
        finally { catalogGate.Release(); }
    }));
    SaveCache(catalogCachePath, catalogCache);
    Console.WriteLine($"\r  TMDB {fetched}/{missing.Count} готово   ");

    static string Clean(string? text) => (text ?? string.Empty).Replace('\t', ' ').Replace('\n', ' ').Trim();
    var lines = picks.Select(row =>
    {
        catalogCache.TryGetValue(row.ImdbId, out var e);
        var en = Clean(e?.TitleEn ?? row.Title);
        var ru = Clean(e?.TitleRu);
        var original = Clean(row.OriginalTitle);
        return string.Join('\t',
            row.ImdbId[2..],
            row.Year,
            row.Kind == "movie" ? "m" : "s",
            row.Votes,
            ru == en ? string.Empty : ru,
            en,
            original == en ? string.Empty : original,
            e?.PosterPath ?? string.Empty);
    });
    var catalogPath = Path.Combine(docsDir, "data", "catalog.tsv");
    File.WriteAllText(catalogPath, string.Join('\n', lines), new UTF8Encoding(false));
    Console.WriteLine($"Готово: {catalogPath} ({new FileInfo(catalogPath).Length / 1024:N0} КБ)");
    return;
}

Console.WriteLine("Читаю базу титлов…");
int movieFirst = smoke ? currentYear - 2 : MovieFirstYear;
int seriesFirst = smoke ? currentYear - 2 : SeriesFirstYear;
var byYear = new Dictionary<string, Dictionary<int, List<TitleRow>>>(); // kind → year → rows
foreach (var row in ReadBasics(basicsPath, votes, movieFirst, seriesFirst, currentYear))
{
    var years = byYear.GetOrAdd(row.Kind, () => new Dictionary<int, List<TitleRow>>());
    years.GetOrAdd(row.Year, () => new List<TitleRow>()).Add(row);
}

var kindConfigs = new[]
{
    (Kind: "movie", Quota: MovieYearQuota, FirstYear: movieFirst),
    (Kind: "series", Quota: SeriesYearQuota, FirstYear: seriesFirst)
};

// Pass 1: the whole top-200 of each year by votes; the votes/rating split
// and the description cut happen after TMDB enrichment.
var candidates = new Dictionary<string, List<TitleRow>>();
var freshCandidates = new HashSet<string>();
bool MaybeFresh(TitleRow r) => r.Votes > FreshMinVotes && r.Rating > FreshMinRating;
foreach (var (kind, quota, firstYear) in kindConfigs)
{
    var picked = new List<TitleRow>();
    foreach (var year in Enumerable.Range(firstYear, currentYear - firstYear + 1).OrderBy(y => y))
    {
        if (!byYear.TryGetValue(kind, out var rows) || !rows.TryGetValue(year, out var list)) continue;
        list.Sort((a, b) => b.Votes.CompareTo(a.Votes));
        picked.AddRange(list.Take(PoolPerYear));
        if (year >= currentYear - 1)
        {
            // Possible new releases past the top-200; their release date
            // (TMDB) decides in pass 2.
            var extra = list.Skip(PoolPerYear).Where(MaybeFresh).ToList();
            picked.AddRange(extra);
            freshCandidates.UnionWith(extra.Select(r => r.ImdbId));
        }
    }
    candidates[kind] = picked;
    Console.WriteLine($"  {kind}: {picked.Count:N0} кандидатов (топ-{PoolPerYear} года)");
}

var kidsCandidates = new List<TitleRow>();
foreach (var year in Enumerable.Range(movieFirst, currentYear - movieFirst + 1))
{
    if (!byYear.TryGetValue("movie", out var rows) || !rows.TryGetValue(year, out var list)) continue;
    kidsCandidates.AddRange(list // votes desc already
        .Where(r => r.Votes >= KidsMinVotes && MaybeForKids(r))
        .Take(KidsPoolPerYear));
}
Console.WriteLine($"  kids: {kidsCandidates.Count:N0} кандидатов (топ-{KidsPoolPerYear} года по жанрам)");

// ---- TMDB enrichment (cached) ----------------------------------------------

var cachePath = Path.Combine(cacheDir, "tmdb-cache.json");
// Web defaults: the file is written camelCase, and matching must be
// case-INsensitive — the case-sensitive default deserializer silently
// produced all-null shells out of perfectly good entries (the "shell
// incident": every run refetched everything it needed).
var cacheJsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var cache = File.Exists(cachePath)
    ? JsonSerializer.Deserialize<Dictionary<string, TmdbEntry>>(File.ReadAllText(cachePath), cacheJsonOpts) ?? new()
    : new Dictionary<string, TmdbEntry>();
Console.WriteLine($"  кэш: {cache.Count:N0} записей, " +
                  $"{cache.Values.Count(e => e.TmdbId == null && !e.NotFound):N0} пустых, " +
                  $"{cache.Values.Count(e => e.ReleaseDate != null):N0} с датой");

var work = new List<(TitleRow Row, bool DateOnly, TmdbEntry? Entry)>();
foreach (var row in candidates.Values.SelectMany(l => l).Concat(kidsCandidates).DistinctBy(r => r.ImdbId))
{
    if (!cache.TryGetValue(row.ImdbId, out var entry) || (entry.TmdbId == null && !entry.NotFound))
    {
        // No entry, or an empty shell (no data and no NotFound marker) —
        // treat as missing so the run refetches instead of publishing blanks.
        work.Add((row, false, null));
    }
    else if (entry.TmdbId != null && !entry.NotFound && entry.ReleaseDate == null && !entry.NoReleaseDate)
    {
        // Enriched before release dates were kept — one light details call.
        work.Add((row, true, entry));
    }
}
Console.WriteLine($"TMDB: {work.Count(w => !w.DateOnly):N0} новых титлов, " +
                  $"{work.Count(w => w.DateOnly):N0} дат, {cache.Count:N0} в кэше");

var done = 0;
var gate = new SemaphoreSlim(4);
var saveLock = new object();
var tasks = work.Select(async w =>
{
    await gate.WaitAsync();
    try
    {
        if (w.DateOnly)
        {
            await FetchReleaseDateAsync(http, w.Row, w.Entry!);
        }
        else
        {
            var entry = await FetchTmdbAsync(http, w.Row);
            lock (saveLock) { cache[w.Row.ImdbId] = entry; }
        }
        var n = Interlocked.Increment(ref done);
        if (n % 500 == 0)
        {
            Console.Write($"\r  TMDB {n}/{work.Count}");
            lock (saveLock) { SaveCache(cachePath, cache); }
        }
    }
    catch (Exception ex)
    {
        // Network hiccups: leave the title uncached so the next run retries it.
        Console.WriteLine($"\n  ! {w.Row.ImdbId} {w.Row.Title}: {ex.Message}");
    }
    finally { gate.Release(); }
}).ToList();
await Task.WhenAll(tasks);
Console.WriteLine($"\r  TMDB {done}/{work.Count} готово   ");
Console.WriteLine($"  перед сохранением кэша: {cache.Count:N0} записей");
SaveCache(cachePath, cache);

// Pass 2: 80% of the yearly quota = most voted titles with a RU description;
// the rest = highest-rated of the year's top-200 by votes that missed the
// votes part. Within a year everything is ordered by release date (undated
// last), votes descending as the tie-break.
var selected = new Dictionary<string, List<TitleRow>>();
foreach (var (kind, quota, firstYear) in kindConfigs)
{
    var final = new List<TitleRow>();
    var droppedNoDescription = 0;
    var totalVotesPart = 0;
    var totalRatingPart = 0;
    var totalFreshPart = 0;

    foreach (var year in Enumerable.Range(firstYear, currentYear - firstYear + 1).OrderBy(y => y))
    {
        var quotaY = YearQuota(quota, year);
        var votesQuota = (int)Math.Round(quotaY * 0.8);
        var ratingQuota = quotaY - votesQuota;

        var yearRows = candidates[kind].Where(r => r.Year == year && r.Rating >= MinRating).ToList();
        var pool = yearRows.Where(r => !freshCandidates.Contains(r.ImdbId)).ToList(); // votes desc already
        bool HasRuDescription(TitleRow r) =>
            cache.TryGetValue(r.ImdbId, out var e) && !string.IsNullOrWhiteSpace(e.OverviewRu);
        string ReleaseDateOf(TitleRow r) =>
            cache.TryGetValue(r.ImdbId, out var e) ? e.ReleaseDate ?? "9999-99-99" : "9999-99-99";

        var votesPart = new List<TitleRow>();
        foreach (var row in pool)
        {
            if (votesPart.Count == votesQuota) break;
            if (HasRuDescription(row)) votesPart.Add(row);
            else droppedNoDescription++;
        }

        var ratingPart = pool.Except(votesPart)
            .OrderByDescending(r => r.Rating)
            .ThenByDescending(r => r.Votes)
            .Where(HasRuDescription)
            .Take(ratingQuota)
            .ToList();

        bool IsFresh(TitleRow r) =>
            MaybeFresh(r) &&
            cache.TryGetValue(r.ImdbId, out var e) &&
            DateTime.TryParse(e.ReleaseDate, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var released) &&
            released <= DateTime.UtcNow.Date &&
            released >= DateTime.UtcNow.Date.AddDays(-FreshDays);
        var freshPart = yearRows.Except(votesPart).Except(ratingPart)
            .Where(r => IsFresh(r) && HasRuDescription(r))
            .ToList();

        totalVotesPart += votesPart.Count;
        totalRatingPart += ratingPart.Count;
        totalFreshPart += freshPart.Count;
        final.AddRange(votesPart.Concat(ratingPart).Concat(freshPart)
            .OrderBy(ReleaseDateOf)
            .ThenByDescending(r => r.Votes));
    }

    selected[kind] = final;
    Console.WriteLine($"  {kind}: {final.Count:N0} отобрано ({totalVotesPart} по голосам + {totalRatingPart} по рейтингу + " +
                      $"{totalFreshPart} новинок), " +
                      $"{droppedNoDescription} без описания исключено");
}

// ---- age ratings (cached; only titles that made the tops) -------------------

var certWork = selected.Values.SelectMany(l => l).Concat(kidsCandidates).DistinctBy(r => r.ImdbId)
    .Where(r => cache.TryGetValue(r.ImdbId, out var e) && e.TmdbId != null && e.Certifications == null)
    .ToList();
Console.WriteLine($"Возрастные рейтинги: {certWork.Count:N0} новых");
var certDone = 0;
await Task.WhenAll(certWork.Select(async row =>
{
    await gate.WaitAsync();
    try
    {
        var entry = cache[row.ImdbId];
        entry.Certifications = await FetchCertificationsAsync(http, row, entry.TmdbId!.Value);
        if (Interlocked.Increment(ref certDone) % 500 == 0)
        {
            Console.Write($"\r  рейтинги {certDone}/{certWork.Count}");
            lock (saveLock) { SaveCache(cachePath, cache); }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"\n  ! {row.ImdbId} рейтинг: {ex.Message}");
    }
    finally { gate.Release(); }
}));
SaveCache(cachePath, cache);
Console.WriteLine($"\r  рейтинги {certDone}/{certWork.Count} готово   ");

// ---- seasons of the series (daily; long-ended ones monthly) ------------------
// A series whose latest season premiered within a year is shown again in the
// app at that premiere, with the season and the episodes aired so far.

var today = DateTime.UtcNow.Date;
bool SeasonsDue(TmdbEntry e)
{
    if (e.SeasonsCheckedAt is not { } checkedAt) return true;
    var ended = e.TvStatus is "Ended" or "Canceled" &&
                DateTime.TryParse(e.LastAirDate, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var lastAir) &&
                lastAir < today.AddDays(-400);
    return checkedAt < DateTime.UtcNow - (ended ? TimeSpan.FromDays(30) : TimeSpan.FromHours(20));
}
var seasonWork = selected["series"]
    .Where(r => cache.TryGetValue(r.ImdbId, out var e) && e.TmdbId != null && SeasonsDue(e))
    .ToList();
Console.WriteLine($"Сезоны: {seasonWork.Count:N0} к проверке");
var seasonDone = 0;
await Task.WhenAll(seasonWork.Select(async row =>
{
    await gate.WaitAsync();
    try
    {
        await FetchSeasonsAsync(http, cache[row.ImdbId]);
        if (Interlocked.Increment(ref seasonDone) % 500 == 0)
        {
            Console.Write($"\r  сезоны {seasonDone}/{seasonWork.Count}");
            lock (saveLock) { SaveCache(cachePath, cache); }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"\n  ! {row.ImdbId} сезоны: {ex.Message}");
    }
    finally { gate.Release(); }
}));
SaveCache(cachePath, cache);
Console.WriteLine($"\r  сезоны {seasonDone}/{seasonWork.Count} готово   ");

// The season to show: premiered within a year and already on air.
bool CurrentSeason(TmdbEntry? e) =>
    e?.Season is > 0 && e.EpisodesAired is > 0 &&
    DateTime.TryParse(e.SeasonDate, System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.None, out var premiere) &&
    premiere <= today && premiere > today.AddDays(-365);
Console.WriteLine($"  сезон за год: {selected["series"].Count(r => CurrentSeason(cache.GetValueOrDefault(r.ImdbId)))} " +
                  $"(продолжений: {selected["series"].Count(r => CurrentSeason(cache.GetValueOrDefault(r.ImdbId)) && cache[r.ImdbId].Season > 1)})");

// ---- people: who made the titles (the app's recommendations) ------------------
// Directors and writers of movies rated above 6.5; for series rated above 7.2
// the director, the writer and the creator (showrunner) — each only when the
// series has one person in that role (a crew of many says nothing). Fetched
// once per title and cached.

const double PeopleMovieRating = 6.5;
const double PeopleSeriesRating = 7.2;
var peopleRows = selected["movie"].Where(r => r.Rating > PeopleMovieRating)
    .Concat(selected["series"].Where(r => r.Rating > PeopleSeriesRating))
    .Where(r => cache.TryGetValue(r.ImdbId, out var e) && e.TmdbId != null)
    .ToList();
var peopleWork = peopleRows.Where(r => cache[r.ImdbId].People == null).ToList();
Console.WriteLine($"Создатели: {peopleWork.Count:N0} к загрузке из {peopleRows.Count:N0}");
var peopleDone = 0;
await Task.WhenAll(peopleWork.Select(async row =>
{
    await gate.WaitAsync();
    try
    {
        var entry = cache[row.ImdbId];
        entry.People = await FetchPeopleAsync(http, row.Kind, entry.TmdbId!.Value);
        if (Interlocked.Increment(ref peopleDone) % 500 == 0)
        {
            Console.Write($"\r  создатели {peopleDone}/{peopleWork.Count}");
            lock (saveLock) { SaveCache(cachePath, cache); }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"\n  ! {row.ImdbId} создатели: {ex.Message}");
    }
    finally { gate.Release(); }
}));
SaveCache(cachePath, cache);
Console.WriteLine($"\r  создатели {peopleDone}/{peopleWork.Count} готово   ");

// The link table: a person counts only when they connect two titles or more.
var titlesByPerson = new Dictionary<int, List<string>>();
foreach (var row in peopleRows)
{
    foreach (var person in cache[row.ImdbId].People ?? new List<string>())
    {
        var id = int.Parse(person.Split(':')[1]);
        titlesByPerson.GetOrAdd(id, () => new List<string>()).Add(row.ImdbId);
    }
}
var sharedPeople = titlesByPerson.Where(kv => kv.Value.Distinct().Count() > 1).Select(kv => kv.Key).ToHashSet();
var peopleLinks = new Dictionary<string, List<string>>();
var peopleNames = new Dictionary<string, string>();
foreach (var row in peopleRows)
{
    var credits = (cache[row.ImdbId].People ?? new List<string>())
        .Where(person => sharedPeople.Contains(int.Parse(person.Split(':')[1])))
        .ToList();
    if (credits.Count == 0) continue;
    peopleLinks[row.ImdbId] = credits.Select(person => string.Join(':', person.Split(':').Take(2))).Distinct().ToList();
    foreach (var person in credits)
    {
        var parts = person.Split(':', 3);
        peopleNames[parts[1]] = parts[2];
    }
}
Console.WriteLine($"  связи: {peopleLinks.Count:N0} титлов, {peopleNames.Count:N0} человек");

// ---- in cinemas, not yet online ----------------------------------------------
// A movie is "in cinemas" from its first theatrical release (any country)
// for up to half a year, until a digital release appears anywhere. Checked
// daily for TMDB's "now playing" lists and the recent movie candidates; a
// movie already online, or out for long, is not asked again.

var cinemaCachePath = Path.Combine(cacheDir, "cinema-cache.json");
var cinemaCache = File.Exists(cinemaCachePath)
    ? JsonSerializer.Deserialize<Dictionary<int, CinemaEntry>>(File.ReadAllText(cinemaCachePath)) ?? new()
    : new Dictionary<int, CinemaEntry>();
var cinemaIds = new HashSet<int>();
foreach (var region in new[] { "US", "RU", "GB", "DE", "KZ" })
{
    for (var page = 1; page <= 10; page++)
    {
        using var doc = JsonDocument.Parse(await http.GetStringAsync(
            $"https://api.themoviedb.org/3/movie/now_playing?api_key={TmdbKey}&region={region}&page={page}"));
        foreach (var movie in doc.RootElement.GetProperty("results").EnumerateArray())
        {
            cinemaIds.Add(movie.GetProperty("id").GetInt32());
        }
        if (page >= doc.RootElement.GetProperty("total_pages").GetInt32()) break;
    }
}
Console.WriteLine($"Кино: {cinemaIds.Count} в прокате по TMDB");
foreach (var row in candidates["movie"].Where(r => r.Year >= currentYear - 1))
{
    if (cache.TryGetValue(row.ImdbId, out var e) && e.TmdbId is { } id) cinemaIds.Add(id);
}
bool CinemaDue(CinemaEntry? c) =>
    c == null ||
    (c.DigitalDate is not { } digital || digital > today) &&
    (c.TheatricalDate is not { } theatrical || theatrical > today.AddDays(-200)) &&
    c.CheckedAt < DateTime.UtcNow.AddHours(-20);
var cinemaWork = cinemaIds.Where(id => CinemaDue(cinemaCache.GetValueOrDefault(id))).ToList();
Console.WriteLine($"  даты выхода: {cinemaWork.Count:N0} к проверке");
await Task.WhenAll(cinemaWork.Select(async id =>
{
    await gate.WaitAsync();
    try
    {
        var entry = await FetchCinemaAsync(http, id);
        lock (cinemaCache) { cinemaCache[id] = entry; }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  ! кино {id}: {ex.Message}");
    }
    finally { gate.Release(); }
}));
File.WriteAllText(cinemaCachePath, JsonSerializer.Serialize(cinemaCache));
var inCinema = cinemaCache.Values
    .Where(c => c.ImdbId != null && c.TheatricalDate is { } theatrical &&
                theatrical <= today && theatrical > today.AddDays(-180) &&
                (c.DigitalDate is not { } digital || digital > today))
    .ToList();
var inCinemaIds = inCinema.Select(c => c.ImdbId!).ToHashSet();
Console.WriteLine($"  в кино без цифрового релиза: {inCinema.Count}");

// Kids top: 80% most voted, the rest highest rated of the remaining pool;
// only titles the age rating confirms, with a RU description and a poster.
var kidsSelected = new List<TitleRow>();
foreach (var year in Enumerable.Range(movieFirst, currentYear - movieFirst + 1))
{
    var quotaY = YearQuota(KidsYearQuota, year);
    var votesQuota = (int)Math.Round(quotaY * 0.8);
    var pool = kidsCandidates
        .Where(r => r.Year == year && r.Rating >= MinRating && cache.TryGetValue(r.ImdbId, out var e) &&
                    !string.IsNullOrWhiteSpace(e.OverviewRu) && e.PosterPath != null &&
                    IsForKids(r, e.Certifications))
        .ToList();
    var votesPart = pool.Take(votesQuota).ToList();
    var ratingPart = pool.Skip(votesQuota)
        .OrderByDescending(r => r.Rating)
        .ThenByDescending(r => r.Votes)
        .Take(quotaY - votesPart.Count)
        .ToList();
    kidsSelected.AddRange(votesPart.Concat(ratingPart)
        .OrderBy(r => cache[r.ImdbId].ReleaseDate ?? "9999-99-99")
        .ThenByDescending(r => r.Votes));
}
Console.WriteLine($"  kids: {kidsSelected.Count:N0} отобрано");

// ---- output ----------------------------------------------------------------

var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false,
    // Keep Cyrillic as UTF-8: \uXXXX escaping roughly doubles the payload.
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
};

selected["kids"] = kidsSelected;

// ---- creators: who made each title (the app's opened card) -------------------
// For every title of the tops: its director and writer, and for a series its
// creator (showrunner); several people in one role are named (CreatorsShown),
// the one whose best known other title has the most votes first, each with that title. Candidates
// (the most popular few per role) are cached per title, the people's works
// per person (cache/tmdb-persons.json): only new titles and people are
// asked. creators.json holds person ids per title, names and works once each.

const int CreatorCandidates = 4;
// Named per role: a film's co-writers («Кин-дза-дза!»: Данелия and
// Габриадзе) and co-directors; a series' creators, but of its many episode
// directors and writers only the best known one.
static int CreatorsShown(char role, bool series) => role switch
{
    'c' => 3,
    'd' => series ? 1 : 2,
    _ => series ? 1 : 3
};
const int PersonRefreshDays = 120;
var creatorRows = selected["movie"].Concat(selected["series"]).Concat(kidsSelected)
    .Where(r => cache.TryGetValue(r.ImdbId, out var e) && e.TmdbId != null)
    .DistinctBy(r => r.ImdbId)
    .ToList();
var crewWork = creatorRows.Where(r => cache[r.ImdbId].Crew == null).ToList();
Console.WriteLine($"Авторы: {crewWork.Count:N0} титлов к загрузке из {creatorRows.Count:N0}");
var crewDone = 0;
await Task.WhenAll(crewWork.Select(async row =>
{
    await gate.WaitAsync();
    try
    {
        var entry = cache[row.ImdbId];
        entry.Crew = await FetchCrewAsync(http, row.Kind, entry.TmdbId!.Value, CreatorCandidates);
        if (Interlocked.Increment(ref crewDone) % 500 == 0)
        {
            Console.Write($"\r  авторы {crewDone}/{crewWork.Count}");
            lock (saveLock) { SaveCache(cachePath, cache); }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"\n  ! {row.ImdbId} авторы: {ex.Message}");
    }
    finally { gate.Release(); }
}));
SaveCache(cachePath, cache);
Console.WriteLine($"\r  авторы {crewDone}/{crewWork.Count} готово   ");

var personsPath = Path.Combine(cacheDir, "tmdb-persons.json");
var persons = File.Exists(personsPath)
    ? JsonSerializer.Deserialize<Dictionary<int, PersonEntry>>(File.ReadAllText(personsPath), cacheJsonOpts) ?? new()
    : new Dictionary<int, PersonEntry>();
var personIds = creatorRows.SelectMany(r => cache[r.ImdbId].Crew ?? new List<string>())
    .Select(c => int.Parse(c.Split(':')[1]))
    .ToHashSet();
var newPersons = personIds.Count(id => !persons.ContainsKey(id));
var personWork = personIds
    .Where(id => !persons.TryGetValue(id, out var p) || p.CheckedAt < DateTime.UtcNow.AddDays(-PersonRefreshDays))
    // New people first, then the longest unchecked; a few thousand a run.
    .OrderBy(id => persons.TryGetValue(id, out var p) ? p.CheckedAt : DateTime.MinValue)
    .Take(Math.Max(3000, newPersons))
    .ToList();
Console.WriteLine($"  люди: {personWork.Count:N0} к загрузке из {personIds.Count:N0}");
var personDone = 0;
var personLock = new object();
void SavePersons()
{
    var tmp = personsPath + ".tmp";
    File.WriteAllText(tmp, JsonSerializer.Serialize(persons, cacheJsonOpts));
    File.Move(tmp, personsPath, overwrite: true);
}
await Task.WhenAll(personWork.Select(async id =>
{
    await gate.WaitAsync();
    try
    {
        var person = await FetchPersonAsync(http, id);
        lock (personLock)
        {
            persons[id] = person;
            if (++personDone % 500 == 0)
            {
                Console.Write($"\r  люди {personDone}/{personWork.Count}");
                SavePersons();
            }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"\n  ! человек {id}: {ex.Message}");
    }
    finally { gate.Release(); }
}));
SavePersons();
Console.WriteLine($"\r  люди {personDone}/{personWork.Count} готово   ");

// TMDB has a Russian name for fewer than half of them ("Fritz Lang");
// Wikidata, found by the TMDB person id, has most of the rest ("Фриц Ланг").
// Kept in cache/wikidata-names.json; those it did not know ("") are asked
// again each run. The people of the recommendations (people.json) too.
static bool Cyrillic(string? text) => text != null && text.Any(c => c is >= 'А' and <= 'я' or 'Ё' or 'ё');
var wikiNamesPath = Path.Combine(cacheDir, "wikidata-names.json");
var wikiNames = File.Exists(wikiNamesPath)
    ? JsonSerializer.Deserialize<Dictionary<int, string>>(File.ReadAllText(wikiNamesPath)) ?? new()
    : new Dictionary<int, string>();
var wikiWork = personIds.Union(peopleNames.Keys.Select(int.Parse))
    .Where(id => !Cyrillic(persons.GetValueOrDefault(id)?.NameRu) && string.IsNullOrEmpty(wikiNames.GetValueOrDefault(id)))
    .ToList();
var wikiFound = 0;
foreach (var chunk in wikiWork.Chunk(300))
{
    try
    {
        var query = "SELECT ?tmdb ?label WHERE { VALUES ?tmdb {" + string.Join(" ", chunk.Select(id => $"\"{id}\"")) +
                    "} ?p wdt:P4985 ?tmdb. ?p rdfs:label ?label FILTER(lang(?label)=\"ru\") }";
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://query.wikidata.org/sparql")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["query"] = query })
        };
        request.Headers.Accept.ParseAdd("application/sparql-results+json");
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var id in chunk)
        {
            wikiNames[id] = string.Empty;
        }
        foreach (var row in doc.RootElement.GetProperty("results").GetProperty("bindings").EnumerateArray())
        {
            if (int.TryParse(row.GetProperty("tmdb").GetProperty("value").GetString(), out var id) &&
                row.GetProperty("label").GetProperty("value").GetString() is { } label && Cyrillic(label))
            {
                wikiNames[id] = label;
                wikiFound++;
            }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  ! wikidata: {ex.Message}");
    }
}
File.WriteAllText(wikiNamesPath, JsonSerializer.Serialize(wikiNames));
Console.WriteLine($"  русские имена из Wikidata: {wikiFound:N0} из {wikiWork.Count:N0} запрошенных");

// Works: "Тёмный рыцарь|The Dark Knight" (the original title only when it
// differs); names: "Кристофер Нолан|Christopher Nolan" (the same way).
var creatorWorks = new List<string>();
var creatorWorkIndex = new Dictionary<string, int>();
var creatorNames = new Dictionary<string, string>();
var creatorTitles = new Dictionary<string, List<string>>();
// Russian writers are named without the patronymic: «Фёдор Михайлович
// Достоевский» → «Фёдор Достоевский».
static string WithoutPatronymic(string name) =>
    System.Text.RegularExpressions.Regex.Replace(name, @"^(\S+) \S+(?:вич|вна|ична|ич) (\S.*)$", "$1 $2");

static string Pair(string ru, string? other) =>
    string.IsNullOrWhiteSpace(other) || other == ru ? ru : $"{ru}|{other}";
foreach (var row in creatorRows)
{
    var entry = cache[row.ImdbId];
    var media = row.Kind == "series" ? "tv" : "movie";
    var byRole = (entry.Crew ?? new List<string>())
        .Select(c => c.Split(':', 4))
        .GroupBy(p => p[0][0])
        .ToDictionary(g => g.Key, g => g.Select(p => (
            Id: int.Parse(p[1]),
            Popularity: double.Parse(p[2], System.Globalization.CultureInfo.InvariantCulture),
            NameEn: p[3])).ToList());
    var chosen = new List<(char Role, int Id, string NameEn, PersonWork? Work)>();
    foreach (var role in new[] { 'c', 'd', 'w' })
    {
        if (!byRole.TryGetValue(role, out var people)) continue;
        var ranked = people
            .Select(p => (Person: p, Work: persons.GetValueOrDefault(p.Id)?.Works
                .Where(w => w.Department == PersonEntry.Department(role) && !(w.Media == media && w.TmdbId == entry.TmdbId))
                .MaxBy(w => w.Votes)))
            .OrderByDescending(p => p.Work?.Votes ?? -1)
            .ThenByDescending(p => p.Person.Popularity);
        foreach (var (person, knownFor) in ranked.Take(CreatorsShown(role, row.Kind == "series")))
        {
            chosen.Add((role, person.Id, person.NameEn, knownFor));
        }
    }
    if (chosen.Count == 0) continue;
    var credits = new List<string>();
    foreach (var group in chosen.GroupBy(c => c.Id))
    {
        var first = group.First();
        var nameRu = persons.GetValueOrDefault(first.Id)?.NameRu;
        if (!Cyrillic(nameRu) && !string.IsNullOrEmpty(wikiNames.GetValueOrDefault(first.Id)))
        {
            nameRu = wikiNames[first.Id];
        }
        creatorNames[first.Id.ToString()] = Pair(string.IsNullOrWhiteSpace(nameRu) ? first.NameEn : nameRu, first.NameEn);
        var credit = $"{string.Concat(group.Select(c => c.Role))}:{first.Id}";
        if (group.Select(c => c.Work).FirstOrDefault(w => w != null) is { } bestWork)
        {
            var text = Pair(bestWork.TitleRu, bestWork.TitleOriginal);
            if (!creatorWorkIndex.TryGetValue(text, out var index))
            {
                creatorWorkIndex[text] = index = creatorWorks.Count;
                creatorWorks.Add(text);
            }
            credit += $":{index}";
        }
        credits.Add(credit);
    }
    creatorTitles[row.ImdbId] = credits;
}
// "dw:525:17": roles (c creator, d director, w writer), person id, work index.
File.WriteAllText(Path.Combine(docsDir, "data", "creators.json"),
    JsonSerializer.Serialize(new { names = creatorNames, works = creatorWorks, titles = creatorTitles }, jsonOpts));
Console.WriteLine($"  creators.json: {creatorTitles.Count:N0} титлов, {creatorNames.Count:N0} человек, {creatorWorks.Count:N0} работ");

// IMDb's datasets keep three genres, the first in the alphabet: Fantasy,
// Mystery, Sci-Fi fall off behind Action, Adventure, Drama («Кольца власти»).
// Wikidata's genres (P136, by the IMDb id) give back those that could have
// fallen off — after IMDb's third one in the alphabet. Cached two months.
var wikiGenresPath = Path.Combine(cacheDir, "wikidata-genres.json");
var wikiGenres = File.Exists(wikiGenresPath)
    ? JsonSerializer.Deserialize<Dictionary<string, WikiGenres>>(File.ReadAllText(wikiGenresPath)) ?? new()
    : new Dictionary<string, WikiGenres>();
async Task FetchWikiGenresAsync(IEnumerable<string> ids)
{
    var wanted = ids.Distinct()
        .Where(id => !wikiGenres.TryGetValue(id, out var known) || DateTime.UtcNow - known.At > TimeSpan.FromDays(60))
        .ToList();
    var found = 0;
    foreach (var chunk in wanted.Chunk(300))
    {
        try
        {
            var query = "SELECT ?imdb ?label WHERE { VALUES ?imdb {" + string.Join(" ", chunk.Select(id => $"\"{id}\"")) +
                        "} ?item wdt:P345 ?imdb; wdt:P136 ?genre. ?genre rdfs:label ?label FILTER(lang(?label)=\"en\") }";
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://query.wikidata.org/sparql")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["query"] = query })
            };
            request.Headers.Accept.ParseAdd("application/sparql-results+json");
            using var response = await http.SendAsync(request);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var labels = new Dictionary<string, HashSet<string>>();
            foreach (var row in doc.RootElement.GetProperty("results").GetProperty("bindings").EnumerateArray())
            {
                var id = row.GetProperty("imdb").GetProperty("value").GetString()!;
                if (!labels.TryGetValue(id, out var set))
                {
                    labels[id] = set = new HashSet<string>();
                }
                set.Add(row.GetProperty("label").GetProperty("value").GetString()!.ToLowerInvariant());
            }
            foreach (var id in chunk)
            {
                var genres = WikiGenre.ToImdb(labels.GetValueOrDefault(id) ?? new HashSet<string>());
                wikiGenres[id] = new WikiGenres(string.Join(",", genres), DateTime.UtcNow);
                found += genres.Count > 0 ? 1 : 0;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  ! wikidata genres: {ex.Message}");
        }
    }
    File.WriteAllText(wikiGenresPath, JsonSerializer.Serialize(wikiGenres));
    Console.WriteLine($"  жанры из Wikidata: {found:N0} из {wanted.Count:N0} запрошенных");
}
// IMDb's genres and those Wikidata gives back.
string[] FullGenres(string imdbId, string[] genres)
{
    if (genres.Length < 3 || !wikiGenres.TryGetValue(imdbId, out var wiki) || wiki.Genres.Length == 0)
    {
        return genres;
    }
    var last = genres.Max(StringComparer.Ordinal)!;
    var back = wiki.Genres.Split(',').Where(g => !genres.Contains(g) && string.CompareOrdinal(g, last) > 0);
    return genres.Concat(back).ToArray();
}
await FetchWikiGenresAsync(new[] { "movie", "series", "kids" }.SelectMany(kind => selected[kind])
    .Where(row => row.Genres.Length >= 3).Select(row => row.ImdbId));

foreach (var (kind, fileName) in new[] { ("movie", "movies.json"), ("series", "series.json"), ("kids", "kids-movies.json") })
{
    var items = new List<Dictionary<string, object?>>();
    foreach (var row in selected[kind]) // year asc, release date asc inside a year
    {
        cache.TryGetValue(row.ImdbId, out var tmdb);
        items.Add(new Dictionary<string, object?>
        {
            ["imdbId"] = row.ImdbId,
            ["tmdbId"] = tmdb?.TmdbId,
            ["kind"] = kind == "series" ? "сериал" : "фильм",
            ["year"] = row.Year,
            ["releaseDate"] = tmdb?.ReleaseDate,
            ["rating"] = row.Rating,
            ["votes"] = row.Votes,
            // IMDb's genres ("Action,Drama"): the app's card game draws on them.
            ["genres"] = row.Genres.Length > 0 ? string.Join(",", FullGenres(row.ImdbId, row.Genres)) : null,
            ["titleOriginal"] = row.OriginalTitle,
            ["titleEn"] = tmdb?.TitleEn ?? row.Title,
            ["titleRu"] = tmdb?.TitleRu,
            ["overviewEn"] = tmdb?.OverviewEn,
            ["overviewRu"] = tmdb?.OverviewRu,
            ["poster"] = tmdb?.PosterPath is null ? null : "https://image.tmdb.org/t/p/w500" + tmdb.PosterPath,
            ["posterSmall"] = tmdb?.PosterPath is null ? null : "https://image.tmdb.org/t/p/w185" + tmdb.PosterPath,
            // Every series has its latest season; the premiere only within a
            // year (the app shows the series again there).
            ["season"] = kind == "series" && tmdb?.Season > 0 ? tmdb.Season : null,
            ["seasonDate"] = kind == "series" && CurrentSeason(tmdb) ? tmdb!.SeasonDate : null,
            ["episodesAired"] = kind == "series" && tmdb?.Season > 0 ? tmdb.EpisodesAired : null,
            ["episodesTotal"] = kind == "series" && tmdb?.Season > 0 ? tmdb.EpisodesTotal : null,
            ["inCinema"] = kind != "series" && inCinemaIds.Contains(row.ImdbId) ? true : null,
            // Series: the year it ended, or on air still (the app writes
            // «2019–2023» / «2019–<this year>»).
            ["endYear"] = kind == "series" ? SeriesEndYear(tmdb) : null,
            ["onAir"] = kind == "series" && SeriesOnAir(tmdb) ? true : null
        });
    }
    var path = Path.Combine(docsDir, "data", fileName);
    File.WriteAllText(path, JsonSerializer.Serialize(items, jsonOpts));
    Console.WriteLine($"  {fileName}: {items.Count:N0} записей");

    // App display shape: only the fields it shows, empty ones left out
    // (a dictionary ignores WhenWritingNull; most titles have no season).
    static Dictionary<string, object?> ToAppShape(Dictionary<string, object?> m) => new Dictionary<string, object?>
    {
        ["imdbId"] = m["imdbId"],
        ["year"] = m["year"],
        ["releaseDate"] = m["releaseDate"],
        ["rating"] = m["rating"],
        ["votes"] = m["votes"],
        ["genres"] = m["genres"],
        ["titleOriginal"] = m["titleOriginal"],
        ["titleEn"] = m["titleEn"],
        ["titleRu"] = m["titleRu"],
        ["overviewRu"] = m["overviewRu"],
        // The English UI's description (never the Russian one there).
        ["overviewEn"] = m.GetValueOrDefault("overviewEn"),
        ["posterSmall"] = m["posterSmall"],
        ["season"] = m["season"],
        ["seasonDate"] = m["seasonDate"],
        ["episodesAired"] = m["episodesAired"],
        ["episodesTotal"] = m["episodesTotal"],
        ["inCinema"] = m["inCinema"],
        ["endYear"] = m["endYear"],
        ["onAir"] = m["onAir"]
    }.Where(field => field.Value is not null).ToDictionary(field => field.Key, field => field.Value);

    var slimPath = Path.Combine(docsDir, "data", fileName.Replace(".json", "-slim.json"));
    File.WriteAllText(slimPath, JsonSerializer.Serialize(items.Select(ToAppShape), jsonOpts));
    Console.WriteLine($"  {Path.GetFileName(slimPath)}: {items.Count:N0} записей");

    // Tail with just the newest 50: the app shows it instantly while the
    // full file downloads in the background.
    var latestPath = Path.Combine(docsDir, "data", fileName.Replace(".json", "-latest.json"));
    var latest = items.Skip(Math.Max(0, items.Count - 50)).Select(ToAppShape);
    File.WriteAllText(latestPath, JsonSerializer.Serialize(latest, jsonOpts));
    Console.WriteLine($"  {Path.GetFileName(latestPath)}: {items.Skip(Math.Max(0, items.Count - 50)).Count():N0} записей");
}

// Who made what: "d:123" (director), "w:…" (writer), "c:…" (creator).
// namesRu: the Russian names known (the app falls back to names).
var peopleNamesRu = new Dictionary<string, string>();
foreach (var key in peopleNames.Keys)
{
    var id = int.Parse(key);
    var nameRu = persons.GetValueOrDefault(id)?.NameRu;
    if (!Cyrillic(nameRu))
    {
        nameRu = wikiNames.GetValueOrDefault(id);
    }
    if (Cyrillic(nameRu))
    {
        peopleNamesRu[key] = nameRu!;
    }
}
File.WriteAllText(Path.Combine(docsDir, "data", "people.json"),
    JsonSerializer.Serialize(new { names = peopleNames, namesRu = peopleNamesRu, links = peopleLinks }, jsonOpts));
Console.WriteLine($"  people.json: {peopleLinks.Count} титлов, русских имён {peopleNamesRu.Count} из {peopleNames.Count}");

// Every movie in cinemas, for the app's own lists (not only the tops).
File.WriteAllText(Path.Combine(docsDir, "data", "cinema.json"), JsonSerializer.Serialize(
    inCinema.OrderByDescending(c => c.TheatricalDate).Select(c => new { imdbId = c.ImdbId, title = c.Title }), jsonOpts));
Console.WriteLine($"  cinema.json: {inCinema.Count} записей");

// Out of the cinema and online (TMDB's digital release) in the last three
// months: the app raises such a title in «Хочу» once, if it saw it in the
// cinema list before (a theatrical run left without a digital date is not here).
var online = cinemaCache.Values
    .Where(c => c.ImdbId != null && c.DigitalDate is { } digital && digital <= today && digital > today.AddDays(-90) &&
                c.TheatricalDate is { } theatrical && theatrical < digital && theatrical > today.AddDays(-400))
    .OrderByDescending(c => c.DigitalDate)
    .ToList();
File.WriteAllText(Path.Combine(docsDir, "data", "online.json"), JsonSerializer.Serialize(
    online.Select(c => new { imdbId = c.ImdbId, title = c.Title, date = c.DigitalDate!.Value.ToString("yyyy-MM-dd") }), jsonOpts));
Console.WriteLine($"  online.json: {online.Count} записей");

// ---- Russian tops (Kinopoisk) ------------------------------------------------
// The key lives in kp.key (not in git). The first run downloads every Russian
// title with enough votes (a few dozen requests); later runs refresh only the
// current year. Requests go slowly, one at a time.

var kpKeyPath = Path.Combine(root, "kp.key");
var ruCounts = new Dictionary<string, int>();
var ruTops = new Dictionary<string, List<KpTitle>>();
// IMDb's genres of every title read: the Russian tops' titles take theirs.
var imdbGenres = byYear.Values.SelectMany(years => years.Values).SelectMany(rows => rows)
    .Where(row => row.Genres.Length > 0)
    .GroupBy(row => row.ImdbId)
    .ToDictionary(group => group.Key, group => string.Join(",", group.First().Genres));
if (File.Exists(kpKeyPath) && !smoke)
{
    var kpKey = File.ReadAllText(kpKeyPath).Trim();
    var kpDir = Path.Combine(cacheDir, "kp");
    Directory.CreateDirectory(kpDir);
    foreach (var (kind, types, quota, fileName) in new[]
             {
                 ("movie", new[] { "movie", "cartoon" }, RuMovieYearQuota, "ru-movies.json"),
                 ("series", new[] { "tv-series", "animated-series" }, RuSeriesYearQuota, "ru-series.json")
             })
    {
        var kpCachePath = Path.Combine(kpDir, $"{kind}.json");
        var known = File.Exists(kpCachePath)
            ? JsonSerializer.Deserialize<Dictionary<int, KpTitle>>(File.ReadAllText(kpCachePath)) ?? new()
            : new Dictionary<int, KpTitle>();
        var fresh = new List<KpTitle>();
        try
        {
            // Everything once (year ranges small enough for the free tier's
            // 10 pages), then the current year every day (and the last one
            // in January–March).
            var fullMark = Path.Combine(kpDir, $"{kind}.full");
            if (!File.Exists(fullMark))
            {
                await FetchKpRangeAsync(kpKey, types, 1900, currentYear, RuMinVotes, fresh);
                File.WriteAllText(fullMark, DateTime.UtcNow.ToString("o")); // reached only without errors
            }
            else
            {
                // Until April last year's titles are still gathering votes too.
                var fromYear = today.Month <= 3 ? currentYear - 1 : currentYear;
                await FetchKpRangeAsync(kpKey, types, fromYear, currentYear, RuMinVotesCurrent, fresh);
            }
            // The series' years (end, on air) came later: everything once more.
            var yearsMark = Path.Combine(kpDir, $"{kind}.years.full");
            if (kind == "series" && !File.Exists(yearsMark))
            {
                await FetchKpRangeAsync(kpKey, types, 1900, currentYear, RuMinVotes, fresh);
                await FetchKpRangeAsync(kpKey, types, 1900, 1992, RuMinVotes, fresh, "СССР");
                File.WriteAllText(yearsMark, DateTime.UtcNow.ToString("o"));
            }
            // Soviet titles too, once: their years are over.
            var ussrMark = Path.Combine(kpDir, $"{kind}.ussr.full");
            if (!File.Exists(ussrMark))
            {
                await FetchKpRangeAsync(kpKey, types, 1900, 1992, RuMinVotes, fresh, "СССР");
                File.WriteAllText(ussrMark, DateTime.UtcNow.ToString("o"));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  ! КП {kind}: {ex.Message}");
        }
        // What arrived is kept, also after a failure.
        foreach (var title in fresh)
        {
            known[title.Id] = title;
        }
        File.WriteAllText(kpCachePath, JsonSerializer.Serialize(known));
        Console.WriteLine($"  КП {kind}: {fresh.Count:N0} загружено, {known.Count:N0} в кэше");

        // Per year: 80% most voted, the rest highest rated of the year's
        // most voted; only with a description and a poster, rated 5+.
        var ruSelected = new List<KpTitle>();
        var ruFreshCount = 0;
        foreach (var yearGroup in known.Values.Where(t => t.Year >= 1900 && t.Year <= currentYear).GroupBy(t => t.Year).OrderBy(g => g.Key))
        {
            var quotaY = YearQuota(quota, yearGroup.Key);
            var votesQuota = (int)Math.Round(quotaY * 0.8);
            var pool = yearGroup
                .Where(t => t.Rating >= MinRating && !string.IsNullOrWhiteSpace(t.Description) && t.Poster != null)
                .OrderByDescending(t => t.Votes)
                .Take(RuPoolPerYear)
                .ToList();
            var votesPart = pool.Take(votesQuota).ToList();
            var ratingPart = pool.Skip(votesQuota).OrderByDescending(t => t.Rating).ThenByDescending(t => t.Votes)
                .Take(quotaY - votesPart.Count).ToList();
            var freshPart = yearGroup.Except(votesPart).Except(ratingPart)
                .Where(t => Math.Round(t.Rating, 1) > RuFreshMinRating && t.Votes >= RuFreshMinVotes &&
                            !string.IsNullOrWhiteSpace(t.Description) && t.Poster != null &&
                            DateTime.TryParse(t.ReleaseDate, System.Globalization.CultureInfo.InvariantCulture,
                                System.Globalization.DateTimeStyles.None, out var released) &&
                            released <= today && released >= today.AddDays(-FreshDays))
                .ToList();
            var chosen = votesPart.Concat(ratingPart).ToList();
            if (kind == "series")
            {
                bool Shown(KpTitle t) => !string.IsNullOrWhiteSpace(t.Description) && t.Poster != null;
                chosen.AddRange(freshPart);
                chosen.AddRange(yearGroup.Except(chosen)
                    .Where(t => Math.Round(t.Rating, 1) >= RuNotableMinRating && t.Votes >= RuNotableMinVotes && Shown(t))
                    .OrderByDescending(t => t.Votes)
                    .Take(Math.Max(0, RuSeriesYearMin - chosen.Count)));
                chosen.AddRange(yearGroup.Except(chosen)
                    .Where(t => t.Rating >= MinRating && Shown(t))
                    .OrderByDescending(t => t.Votes)
                    .Take(Math.Max(0, RuSeriesYearMin - chosen.Count)));
                chosen.AddRange(yearGroup.Except(chosen)
                    .Where(t => Math.Round(t.Rating, 1) > RuMustMinRating && t.Votes > RuMustMinVotes && Shown(t)));
            }
            else
            {
                chosen.AddRange(freshPart);
            }
            ruFreshCount += freshPart.Count;
            ruSelected.AddRange(chosen
                .OrderBy(t => t.ReleaseDate ?? "9999-99-99")
                .ThenByDescending(t => t.Votes));
        }
        ruCounts[kind] = ruSelected.Count;
        ruTops[kind] = ruSelected;

        // The app's shape; titles without an IMDb id are keyed "kp<id>".
        await FetchWikiGenresAsync(ruSelected.Where(t => t.ImdbId != null && imdbGenres.ContainsKey(t.ImdbId)).Select(t => t.ImdbId!));
        string? RuGenres(KpTitle t)
        {
            var imdb = t.ImdbId != null && imdbGenres.TryGetValue(t.ImdbId, out var imdbG) ? FullGenres(t.ImdbId, imdbG.Split(',')) : Array.Empty<string>();
            var all = imdb.Union(t.Genres ?? Array.Empty<string>()).ToArray();
            return all.Length > 0 ? string.Join(",", all) : null;
        }
        var ruItems = ruSelected.Select(t => new Dictionary<string, object?>
        {
            ["imdbId"] = t.ImdbId ?? $"kp{t.Id}",
            ["kpId"] = t.Id,
            ["year"] = t.Year,
            ["releaseDate"] = t.ReleaseDate,
            ["rating"] = Math.Round(t.Rating, 1),
            ["kpRating"] = Math.Round(t.Rating, 1),
            ["votes"] = t.Votes,
            ["titleOriginal"] = t.TitleOriginal,
            ["titleEn"] = t.TitleEn,
            ["titleRu"] = t.TitleRu,
            ["overviewRu"] = t.Description,
            ["posterSmall"] = t.Poster,
            // IMDb's genres (with Wikidata's given back) and Kinopoisk's,
            // which are not cut to three.
            ["genres"] = RuGenres(t),
            ["endYear"] = kind == "series" ? t.EndYear : null,
            ["onAir"] = kind == "series" && t.OnAir == true ? true : null
        }).ToList();
        File.WriteAllText(Path.Combine(docsDir, "data", fileName.Replace(".json", "-slim.json")), JsonSerializer.Serialize(ruItems, jsonOpts));
        File.WriteAllText(Path.Combine(docsDir, "data", fileName.Replace(".json", "-latest.json")),
            JsonSerializer.Serialize(ruItems.Skip(Math.Max(0, ruItems.Count - 50)), jsonOpts));
        Console.WriteLine($"  {fileName.Replace(".json", "-slim.json")}: {ruItems.Count:N0} записей ({ruFreshCount} новинок)");
    }
}
else
{
    Console.WriteLine("КП: нет kp.key — российские топы не обновляются");
}

// ---- news: what joined the tops, newest first --------------------------------
// The day each title (and each new season, from the second on) first showed
// up in the movie or series top is kept in cache/added-history.json. The
// first run rebuilds it from the published history in git; titles that came
// with an algorithm change are not news, unless they were fresh releases
// (dated by their release then). news.json lists the last half year.

const int NewsDays = 183;
var historyPath = Path.Combine(cacheDir, "added-history.json");
var added = File.Exists(historyPath)
    ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(historyPath)) ?? new()
    : RebuildAddedHistory(root);
var todayText = today.ToString("yyyy-MM-dd");
var currentKeys = new List<(string Key, string ImdbId, string Kind, int? Season, int Year)>();
foreach (var kind in new[] { "movie", "series" })
{
    foreach (var row in selected[kind])
    {
        var prefix = kind == "movie" ? "m" : "s";
        currentKeys.Add(($"{prefix}:{row.ImdbId}", row.ImdbId, kind, null, row.Year));
        if (kind == "series" && cache.TryGetValue(row.ImdbId, out var e) && CurrentSeason(e) && e.Season > 1)
        {
            currentKeys.Add(($"s:{row.ImdbId}:S{e.Season}", row.ImdbId, kind, e.Season, row.Year));
        }
    }
}
// The Russian tops (keyed like the app: IMDb id or "kp<id>"). The run that
// first adds them — or first runs a new selection of them (RuSelection) —
// takes what is there as the base; only fresh releases are news then,
// dated by their premiere.
const string RuSelection = "ru:v6"; // v3: 30+ Russian series a year; v4: Soviet titles; v5: series 10 000+ votes; v6: digital premieres
var ruBootstrap = ruTops.Count > 0 && !added.ContainsKey(RuSelection);
foreach (var (kind, titles) in ruTops)
{
    foreach (var t in titles)
    {
        var id = t.ImdbId ?? $"kp{t.Id}";
        var key = $"{(kind == "movie" ? "m" : "s")}:{id}";
        if (ruBootstrap)
        {
            var fresh = DateTime.TryParse(t.ReleaseDate, System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.None, out var released) &&
                        released <= today && released >= today.AddDays(-NewsDays);
            added.TryAdd(key, fresh ? released.ToString("yyyy-MM-dd") : "base");
        }
        currentKeys.Add((key, id, kind, null, t.Year));
    }
}
if (ruBootstrap)
{
    added[RuSelection] = "base";
}
var newToday = 0;
foreach (var (key, _, _, _, _) in currentKeys.DistinctBy(k => k.Key))
{
    if (added.TryAdd(key, todayText)) newToday++;
}
File.WriteAllText(historyPath, JsonSerializer.Serialize(added));
var newsFrom = today.AddDays(-NewsDays).ToString("yyyy-MM-dd");
var news = currentKeys
    .DistinctBy(k => k.Key)
    .Where(k => added.TryGetValue(k.Key, out var at) && at != "base" && string.CompareOrdinal(at, newsFrom) >= 0)
    // A new season is news; a title only when it is a recent release: an
    // old one that joins a top (its votes crossed a threshold — 23 Russian
    // series of 1960–2023 at once on 26.11.2026, «Баллада о бомбере» 2011)
    // is not.
    .Where(k => k.Season != null || k.Year >= currentYear - 1)
    .Select(k => new { imdbId = k.ImdbId, kind = k.Kind, season = k.Season, addedAt = added[k.Key] })
    .OrderByDescending(n => n.addedAt, StringComparer.Ordinal)
    .ToList();
File.WriteAllText(Path.Combine(docsDir, "data", "news.json"), JsonSerializer.Serialize(news, jsonOpts));
Console.WriteLine($"  news.json: {news.Count} записей ({newToday} новых сегодня)");

// Russian (or Soviet) titles of these years: the free tier serves only 10 pages of a
// query, so a range that has more is split in two. Whatever arrived before a
// failure is kept (the caller saves it).
async Task FetchKpRangeAsync(string key, string[] types, int from, int to, int minVotes, List<KpTitle> into, string country = "Россия")
{
    const int MaxPages = 10;
    var pages = await FetchKpAsync(key, types, from, to, minVotes, into, MaxPages, country);
    if (pages > MaxPages && from < to)
    {
        var middle = (from + to) / 2;
        // The halves fetch their titles anew; duplicates collapse by id.
        await FetchKpRangeAsync(key, types, from, middle, minVotes, into, country);
        await FetchKpRangeAsync(key, types, middle + 1, to, minVotes, into, country);
    }
}

// One query, up to maxPages pages; returns how many pages it has in all.
async Task<int> FetchKpAsync(string key, string[] types, int from, int to, int minVotes, List<KpTitle> result, int maxPages, string country)
{
    var query = $"limit=250&countries.name={Uri.EscapeDataString(country)}&votes.kp={minVotes}-999999999&sortField=votes.kp&sortType=-1" +
                string.Concat(types.Select(t => $"&type={t}")) +
                (from == to ? $"&year={from}" : $"&year={from}-{to}") +
                string.Concat(new[] { "id", "name", "alternativeName", "enName", "year", "rating", "votes", "externalId",
                    "premiere", "description", "shortDescription", "poster", "type", "genres", "releaseYears" }.Select(f => $"&selectFields={f}"));
    for (var page = 1; ; page++)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.poiskkino.dev/v1.4/movie?{query}&page={page}");
        request.Headers.Add("X-API-KEY", key);
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var m in doc.RootElement.GetProperty("docs").EnumerateArray())
        {
            if (KpTitle.From(m) is { } title)
            {
                result.Add(title);
            }
        }

        var pages = doc.RootElement.TryGetProperty("pages", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 1;
        await Task.Delay(TimeSpan.FromSeconds(2)); // slowly
        if (pages > maxPages && from < to)
        {
            // Too big for the free tier: the caller splits the range.
            Console.WriteLine($"  КП {country} {string.Join('/', types)} {from}-{to}: {pages} стр., делю");
            return pages;
        }
        Console.WriteLine($"  КП {country} {string.Join('/', types)} {from}-{to}: стр. {page}/{pages}");
        if (page >= Math.Min(pages, maxPages))
        {
            return pages;
        }
    }
}

// ---- books: what the liked titles were made from (the app's magic page) ------
// Wikidata: every title with an IMDb id "based on" (P144) a work with an
// author (P50), then the authors' works known enough to have Wikipedia
// articles in two languages or more (fame = the number of articles).
// Open Library: readers' ratings and covers, a hundred works a request.
// Wikipedia: the articles' pictures (a cover, as a rule), fifty a request —
// the app's covers first: Open Library's come through archive.org, which
// often does not answer from Russia.
// The top of books: every literary or written work with Wikipedia articles
// in 12 languages or more (about five thousand), whoever wrote it.
// Asked again once a week (Wikidata) and every two months (Open Library);
// a failure keeps the books.json published before.
try
{
    await BuildBooksAsync();
}
catch (Exception ex)
{
    Console.WriteLine($"  ! книги: {ex.Message}");
}

async Task BuildBooksAsync()
{
    var wikiPath = Path.Combine(cacheDir, "books-wikidata.json");
    BooksWiki? wiki = null;
    if (File.Exists(wikiPath))
    {
        wiki = JsonSerializer.Deserialize<BooksWiki>(File.ReadAllText(wikiPath));
    }
    if (wiki == null || wiki.Top == null || !wiki.Deaths || DateTime.UtcNow - wiki.At > TimeSpan.FromDays(7))
    {
        var fresh = await FetchBooksWikiAsync();
        if (fresh.Films.Count > 1000 && fresh.Works.Count > 1000)
        {
            wiki = fresh;
            File.WriteAllText(wikiPath, JsonSerializer.Serialize(wiki));
        }
        else
        {
            Console.WriteLine($"  ! книги: Wikidata ответила неполно ({fresh.Films.Count} экранизаций), беру прежнее");
        }
    }
    if (wiki == null)
    {
        return;
    }

    // Open Library, cached per work.
    var olPath = Path.Combine(cacheDir, "openlibrary.json");
    var ol = File.Exists(olPath)
        ? JsonSerializer.Deserialize<Dictionary<string, OlWork>>(File.ReadAllText(olPath)) ?? new()
        : new Dictionary<string, OlWork>();
    var olWork = wiki.Works.Values.Select(w => w.Ol).Where(id => !string.IsNullOrEmpty(id))
        .Distinct()
        .Where(id => !ol.TryGetValue(id!, out var known) || known.Year == null || DateTime.UtcNow - known.At > TimeSpan.FromDays(60))
        .Take(smoke ? 200 : 20000)
        .ToList();
    var olAsked = 0;
    foreach (var chunk in olWork.Chunk(100))
    {
        try
        {
            var query = "key:(" + string.Join(" OR ", chunk.Select(id => "/works/" + id)) + ")";
            var url = "https://openlibrary.org/search.json?fields=key,ratings_average,ratings_count,cover_i,want_to_read_count,first_publish_year&limit=100&q=" +
                      Uri.EscapeDataString(query);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await http.SendAsync(request);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            foreach (var id in chunk)
            {
                ol[id!] = new OlWork(0, 0, 0, 0, DateTime.UtcNow, 0); // not found: asked again in two months
            }
            foreach (var d in doc.RootElement.GetProperty("docs").EnumerateArray())
            {
                var key = d.GetProperty("key").GetString()?.Replace("/works/", "");
                if (key == null)
                {
                    continue;
                }
                ol[key] = new OlWork(
                    d.TryGetProperty("ratings_average", out var avg) ? avg.GetDouble() : 0,
                    d.TryGetProperty("ratings_count", out var count) ? count.GetInt32() : 0,
                    d.TryGetProperty("cover_i", out var cover) ? cover.GetInt64() : 0,
                    d.TryGetProperty("want_to_read_count", out var want) ? want.GetInt32() : 0,
                    DateTime.UtcNow,
                    d.TryGetProperty("first_publish_year", out var first) && first.TryGetInt32(out var firstYear) ? firstYear : 0);
            }
            olAsked += chunk.Length;
            Console.Write($"\r  Open Library {olAsked}/{olWork.Count}   ");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"\n  ! Open Library: {ex.Message}");
            break; // the rest waits for the next run
        }
    }
    File.WriteAllText(olPath, JsonSerializer.Serialize(ol));
    Console.WriteLine();

    // Wikipedia pictures, cached per article ("ru:Title" → "c/File.jpg",
    // "en/File.jpg" for a file of the English Wikipedia; "" none).
    var picturesPath = Path.Combine(cacheDir, "wiki-pictures-any.json");
    var pictures = File.Exists(picturesPath)
        ? JsonSerializer.Deserialize<Dictionary<string, WikiPicture>>(File.ReadAllText(picturesPath)) ?? new()
        : new Dictionary<string, WikiPicture>();
    string? Picture(string lang, string? title) =>
        title != null && pictures.TryGetValue($"{lang}:{title}", out var known) && known.File.Length > 0 ? known.File : null;
    foreach (var lang in new[] { "ru", "en" })
    {
        var wanted = wiki.Works.Values
            .Select(w => lang == "ru" ? w.WikiRu : w.WikiEn)
            .Where(title => title != null)
            .Select(title => title!)
            .Distinct()
            .Where(title => !pictures.TryGetValue($"{lang}:{title}", out var known) || DateTime.UtcNow - known.At > TimeSpan.FromDays(60))
            .ToList();
        var done = 0;
        foreach (var chunk in wanted.Chunk(50))
        {
            try
            {
                var url = $"https://{lang}.wikipedia.org/w/api.php?action=query&prop=pageimages&piprop=thumbnail%7Cname&pithumbsize=330&pilicense=any&format=json&formatversion=2&titles=" +
                          Uri.EscapeDataString(string.Join('|', chunk));
                // Wikimedia asks for a telling User-Agent and a calm pace;
                // "too many requests" waits and tries again.
                string json;
                for (var attempt = 0; ; attempt++)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.UserAgent.ParseAdd("MovieClassics/1.0 (https://aldrd.github.io/movieclassics/; book covers for a personal app)");
                    using var response = await http.SendAsync(request);
                    if ((int)response.StatusCode == 429 && attempt < 4)
                    {
                        await Task.Delay(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(20 * (attempt + 1)));
                        continue;
                    }
                    response.EnsureSuccessStatusCode();
                    json = await response.Content.ReadAsStringAsync();
                    break;
                }
                await Task.Delay(400);
                using var doc = JsonDocument.Parse(json);
                foreach (var title in chunk)
                {
                    pictures[$"{lang}:{title}"] = new WikiPicture(string.Empty, DateTime.UtcNow);
                }
                var query = doc.RootElement.GetProperty("query");
                // The asked title may come back normalized.
                var asked = new Dictionary<string, string>();
                if (query.TryGetProperty("normalized", out var normalized))
                {
                    foreach (var n in normalized.EnumerateArray())
                    {
                        asked[n.GetProperty("to").GetString()!] = n.GetProperty("from").GetString()!;
                    }
                }
                foreach (var page in query.GetProperty("pages").EnumerateArray())
                {
                    if (!page.TryGetProperty("thumbnail", out var thumb) || !page.TryGetProperty("pageimage", out var file))
                    {
                        continue;
                    }
                    var source = thumb.GetProperty("source").GetString() ?? string.Empty;
                    var repo = source.Contains("/wikipedia/commons/") ? "c" : source.Contains("/wikipedia/en/") ? "en" : source.Contains("/wikipedia/ru/") ? "ru" : null;
                    if (repo == null)
                    {
                        continue;
                    }
                    var title = page.GetProperty("title").GetString()!;
                    pictures[$"{lang}:{asked.GetValueOrDefault(title, title)}"] = new WikiPicture($"{repo}/{file.GetString()}", DateTime.UtcNow);
                }
                done += chunk.Length;
                Console.Write($"\r  Википедия ({lang}): картинки {done}/{wanted.Count}   ");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"\n  ! Википедия ({lang}): {ex.Message}");
                break;
            }
        }
        Console.WriteLine();
    }
    File.WriteAllText(picturesPath, JsonSerializer.Serialize(pictures));

    // books.json: "authors" Q → "Имя|Name"; "books" Q → [title "Ру|En",
    // year, fame, rating ×10, ratings, cover id, Open Library id,
    // "ru article|en article", author Qs "Q1 Q2", Wikipedia picture
    // "c/File.jpg", the rating's source: "h" Hardcover, "l" LiveLib, ""
    // Open Library, LitRes's cover path (its books: "L" + its id), LiveLib's
    // rating ×10 and count (for the Russian UI alone), Hardcover's cover and
    // description (its books: "H" + its id), for a translation with no
    // Russian article: LitRes's annotation and its LitRes id]; "top": Wikidata's famous books
    // and the years' books of Hardcover; "ru": the Russian books' top
    // (LitRes, LiveLib's ratings), for the Russian UI alone.
    // "films" IMDb id → book Qs.
    // Per author the 15 best known works and every one that was filmed.
    var filmed = wiki.Films.Values.SelectMany(b => b).ToHashSet();
    var topIds = (wiki.Top ?? new List<string>()).Where(wiki.Works.ContainsKey).ToList();
    var keep = wiki.Works
        .Where(pair => pair.Value.Ru != null || pair.Value.En != null)
        .SelectMany(pair => pair.Value.Authors.Select(author => (Author: author, Id: pair.Key, Work: pair.Value)))
        .GroupBy(x => x.Author)
        .SelectMany(g => g.OrderByDescending(x => x.Work.Fame).Where((x, i) => i < 15 || filmed.Contains(x.Id)))
        .Select(x => x.Id)
        .Concat(topIds.Where(id => wiki.Works[id].Ru != null || wiki.Works[id].En != null))
        .ToHashSet();
    // Hardcover: readers' ratings, a larger and livelier readership than
    // Open Library's (whose ratings stay where Hardcover has no book).
    // Its average and count may be shown, named as Hardcover's. The key
    // lives in hardcover.key (not in git); found by the Open Library work
    // (500 a request), else by the English title with the author's surname
    // checked, the best known books first, at most 1 500 searches a run
    // (the free key gives 5 000 requests a day). Cached for two months.
    var hcPath = Path.Combine(cacheDir, "hardcover.json");
    var hc = File.Exists(hcPath)
        ? JsonSerializer.Deserialize<Dictionary<string, HcRating>>(File.ReadAllText(hcPath)) ?? new()
        : new Dictionary<string, HcRating>();
    var hcKeyPath = Path.Combine(root, "hardcover.key");
    if (File.Exists(hcKeyPath))
    {
        using var hcHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };
        hcHttp.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", File.ReadAllText(hcKeyPath).Trim());
        hcHttp.DefaultRequestHeaders.UserAgent.ParseAdd("MovieClassics/1.0 (book ratings for the MovieNote app)");
        async Task<JsonElement?> Hardcover(string query, object variables)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                await Task.Delay(1100); // 60 a minute
                using var response = await hcHttp.PostAsync("https://api.hardcover.app/v1/graphql",
                    new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json"));
                if ((int)response.StatusCode == 429)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30 * (attempt + 1)));
                    continue;
                }
                response.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                return doc.RootElement.TryGetProperty("data", out var data) ? data.Clone() : null;
            }
            return null;
        }
        bool Fresh(string id) => hc.TryGetValue(id, out var known) && DateTime.UtcNow - known.At < TimeSpan.FromDays(60);
        try
        {
            // By the Open Library work.
            var byOl = keep.Where(id => !Fresh(id) && wiki.Works[id].Ol is { Length: > 0 })
                .GroupBy(id => "/works/" + wiki.Works[id].Ol)
                .ToDictionary(group => group.Key, group => group.ToList());
            var olDone = 0;
            foreach (var chunk in byOl.Keys.Chunk(500))
            {
                var data = await Hardcover(
                    "query($ids:[String!]){ book_mappings(where:{platform_id:{_eq:3}, external_id:{_in:$ids}}) { external_id book { id rating ratings_count users_count } } }",
                    new { ids = chunk });
                if (data == null)
                {
                    break;
                }
                foreach (var m in data.Value.GetProperty("book_mappings").EnumerateArray())
                {
                    var book = m.GetProperty("book");
                    var found = new HcRating(book.GetProperty("id").GetInt32(),
                        book.TryGetProperty("rating", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetDouble() : 0,
                        book.GetProperty("ratings_count").GetInt32(), book.GetProperty("users_count").GetInt32(), DateTime.UtcNow);
                    // A work mapped to several books: the one most rated.
                    foreach (var id in byOl[m.GetProperty("external_id").GetString()!])
                    {
                        if (!hc.TryGetValue(id, out var had) || !Fresh(id) || had.Ratings < found.Ratings)
                        {
                            hc[id] = found;
                        }
                    }
                }
                olDone += chunk.Length;
                Console.Write($"\r  Hardcover: по Open Library {olDone}/{byOl.Count}   ");
            }
            Console.WriteLine();

            // By the title, the best known first.
            static string Plain(string text) =>
                new string(text.ToLowerInvariant().Normalize(NormalizationForm.FormD)
                    .Where(c => char.IsLetterOrDigit(c) || c == ' ').ToArray()).Replace("the ", "").Trim();
            var searches = keep.Where(id => !Fresh(id) && wiki.Works[id].En is { Length: > 0 })
                .OrderByDescending(id => wiki.Works[id].Fame)
                .Take(1500)
                .ToList();
            var searched = 0;
            var matched = 0;
            foreach (var id in searches)
            {
                var w = wiki.Works[id];
                var surnames = w.Authors
                    .Select(a => wiki.Authors.GetValueOrDefault(a)?.En)
                    .Where(name => name is { Length: > 0 })
                    .Select(name => Plain(name!.Split(' ')[^1]))
                    .ToList();
                var data = await Hardcover(
                    "query($q:String!){ search(query:$q, query_type:\"Book\", per_page:5) { results } }",
                    new { q = w.En + (surnames.Count > 0 ? " " + surnames[0] : string.Empty) });
                if (data == null)
                {
                    break;
                }
                // Not found: asked again in two months.
                var best = new HcRating(0, 0, 0, 0, DateTime.UtcNow);
                if (data.Value.GetProperty("search").GetProperty("results") is { ValueKind: JsonValueKind.Object } results &&
                    results.TryGetProperty("hits", out var hits))
                {
                    var title = Plain(w.En!);
                    foreach (var hit in hits.EnumerateArray())
                    {
                        var doc = hit.GetProperty("document");
                        var titles = new[] { doc.GetProperty("title").GetString() ?? string.Empty }
                            .Concat(doc.TryGetProperty("alternative_titles", out var alt) ? alt.EnumerateArray().Select(t => t.GetString() ?? string.Empty) : [])
                            .Select(Plain);
                        var authors = doc.TryGetProperty("author_names", out var names)
                            ? names.EnumerateArray().Select(n => Plain(n.GetString() ?? string.Empty)).ToList()
                            : new List<string>();
                        // The same title, and the author when one is known.
                        if (!titles.Contains(title) ||
                            surnames.Count > 0 && !authors.Any(a => surnames.Any(s => a.EndsWith(s))))
                        {
                            continue;
                        }
                        var ratings = doc.TryGetProperty("ratings_count", out var count) ? count.GetInt32() : 0;
                        if (ratings > best.Ratings)
                        {
                            best = new HcRating(int.Parse(doc.GetProperty("id").GetString()!),
                                doc.TryGetProperty("rating", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetDouble() : 0,
                                ratings, doc.TryGetProperty("users_count", out var users) ? users.GetInt32() : 0, DateTime.UtcNow);
                        }
                    }
                }
                hc[id] = best;
                searched++;
                matched += best.Ratings > 0 ? 1 : 0;
                Console.Write($"\r  Hardcover: поиск {searched}/{searches.Count}, найдено {matched}   ");
                if (searched % 100 == 0)
                {
                    File.WriteAllText(hcPath, JsonSerializer.Serialize(hc));
                }
            }
            Console.WriteLine();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"\n  ! Hardcover: {ex.Message}");
        }
        File.WriteAllText(hcPath, JsonSerializer.Serialize(hc));
    }
    else
    {
        Console.WriteLine("  Hardcover: нет hardcover.key — оценки Open Library");
    }
    // The rating shown: Hardcover's when it has one, else Open Library's;
    // the source goes with it ("h" or "").
    (int Rating, int Ratings, string Source) RatingOf(string id, OlWork? o) =>
        hc.TryGetValue(id, out var h) && h.Ratings > 0
            ? ((int)Math.Round(h.Rating * 10), h.Ratings, "h")
            : (o == null ? 0 : (int)Math.Round(o.Rating * 10), o?.Ratings ?? 0, string.Empty);

    // The earliest of Wikidata's and Open Library's years; none for the
    // ancient works (Open Library would give their first printing) and none
    // for a reprint's: more than 30 years after the last author died.
    int BookYearOf(BookWork w, OlWork? o)
    {
        var year = w.Ancient ? 0 : new[] { w.Year, o?.Year ?? 0 }.Where(y => y > 0 && y <= DateTime.UtcNow.Year).DefaultIfEmpty(0).Min();
        var died = w.Authors.Select(a => wiki.Authors.GetValueOrDefault(a)?.Died ?? 0).DefaultIfEmpty(0).Max();
        return died > 0 && year > died + 30 ? 0 : year;
    }

    var books = new Dictionary<string, object[]>();
    foreach (var id in keep)
    {
        var w = wiki.Works[id];
        var o = w.Ol != null ? ol.GetValueOrDefault(w.Ol) : null;
        books[id] = new object[]
        {
            Pair(w.Ru ?? w.En!, w.En),
            BookYearOf(w, o),
            w.Fame,
            RatingOf(id, o).Rating,
            RatingOf(id, o).Ratings,
            o?.Cover ?? 0,
            w.Ol ?? string.Empty,
            $"{w.WikiRu}|{w.WikiEn}",
            string.Join(' ', w.Authors),
            Picture("ru", w.WikiRu) ?? Picture("en", w.WikiEn) ?? string.Empty,
            RatingOf(id, o).Source,
            string.Empty, 0, 0, string.Empty, string.Empty
        };
    }
    var authorIds = keep.SelectMany(id => wiki.Works[id].Authors).ToHashSet();
    var bookAuthors = wiki.Authors.Where(pair => authorIds.Contains(pair.Key))
        .ToDictionary(pair => pair.Key, pair => Pair(WithoutPatronymic(pair.Value.Ru ?? pair.Value.En ?? pair.Key), pair.Value.En));
    var films = wiki.Films
        .Select(pair => (pair.Key, Books: pair.Value.Where(books.ContainsKey).ToList()))
        .Where(pair => pair.Books.Count > 0)
        .ToDictionary(pair => pair.Key, pair => string.Join(' ', pair.Books));
    // ---- Russian books (LitRes, LiveLib's ratings) ---------------------------
    // As the Russian films: a source of their own and a choice per year.
    // The candidates: the popular and the new books of LitRes's Russian
    // sections (its site's public catalog, one request a second); each
    // candidate's card gives LiveLib's readers' rating and count (LiveLib
    // belongs to LitRes) and the year written. Per year: 80% the most
    // rated on LiveLib, 20% the best rated of the year's most rated; fewer
    // ratings asked of the last years (they are still gathering them), the
    // current year's share as much of it as has passed. A book Wikidata
    // knows keeps its entry and takes LiveLib's rating.
    var releasedOn = new Dictionary<string, string>();
    var ruBooks = await FetchRussianBooksAsync();
    var ruTop = new List<string>();
    var ruGenres = new Dictionary<string, string>();
    var byRuName = keep
        .Where(id => wiki.Works[id].Ru != null)
        .GroupBy(id => RuKey(wiki.Works[id].Ru!, wiki.Works[id].Authors.Select(a => wiki.Authors.GetValueOrDefault(a)?.Ru ?? string.Empty)))
        .ToDictionary(group => group.Key, group => group.OrderByDescending(id => wiki.Works[id].Fame).First());
    // A book with no year written dated by a recent edition: thousands of
    // readers say it is no new book (Pushkin, a reissued novel) — its year
    // is not known then.
    ruBooks = ruBooks.Select(b => b.YearWritten == false && b.LiveLibRatings > 3000 ? b with { Year = 0 } : b).ToList();
    // A work Wikidata knows (by its title and author: «Руслан и Людмила»,
    // Пушкин) takes Wikidata's year, the year it was written — a LitRes
    // edition's is a reprint's.
    var yearsByRuName = wiki.Works.Values
        .Where(w => w.Ru != null && w.Year > 0)
        .GroupBy(w => RuKey(w.Ru!, w.Authors.Select(a => wiki.Authors.GetValueOrDefault(a)?.Ru ?? string.Empty)))
        .ToDictionary(group => group.Key, group => group.Min(w => w.Year));
    ruBooks = ruBooks.Select(b => yearsByRuName.TryGetValue(RuKey(b.Title, b.Authors.Select(a => a.Name)), out var written)
        ? b with { Year = written, YearWritten = true }
        : b).ToList();
    foreach (var yearGroup in ruBooks.Where(b => b.Year >= 1000 && b.Year <= currentYear).GroupBy(b => b.Year).OrderBy(g => g.Key))
    {
        var year = yearGroup.Key;
        var minRatings = year == currentYear ? RuBookMinRatingsCurrent : year == currentYear - 1 ? RuBookMinRatingsLast : RuBookMinRatings;
        var quotaY = YearQuota(RuBookYearQuota, year);
        var pool = yearGroup.Where(b => b.LiveLibRatings >= minRatings && b.LiveLibRating >= RuBookMinRating)
            .OrderByDescending(b => b.LiveLibRatings)
            .Take(RuBookPoolPerYear)
            .ToList();
        var votesPart = pool.Take((int)Math.Round(quotaY * 0.8)).ToList();
        var ratingPart = pool.Skip(votesPart.Count).OrderByDescending(b => b.LiveLibRating).ThenByDescending(b => b.LiveLibRatings)
            .Take(quotaY - votesPart.Count).ToList();
        foreach (var b in votesPart.Concat(ratingPart).OrderByDescending(b => b.LiveLibRatings))
        {
            var rating = (int)Math.Round(b.LiveLibRating * 10);
            if (b.Released is { Length: >= 10 } sold)
            {
                releasedOn.TryAdd(byRuName.TryGetValue(RuKey(b.Title, b.Authors.Select(a => a.Name)), out var matched) ? matched : "L" + b.Id, sold[..10]);
            }
            if (byRuName.TryGetValue(RuKey(b.Title, b.Authors.Select(a => a.Name)), out var q) && books.TryGetValue(q, out var known))
            {
                // Wikidata's book: LiveLib's rating beside its own (the
                // Russian UI shows LiveLib's, the English one never).
                known[12] = rating;
                known[13] = b.LiveLibRatings;
                ruTop.Add(q);
                if (b.Genre is { Length: > 0 } knownGenre)
                {
                    ruGenres.TryAdd(q, knownGenre);
                }
                continue;
            }
            var id = "L" + b.Id;
            foreach (var author in b.Authors)
            {
                bookAuthors.TryAdd("A" + author.Id, author.Name);
            }
            books[id] = new object[]
            {
                b.Title,
                year,
                0,
                rating,
                b.LiveLibRatings,
                0,
                string.Empty,
                "|",
                string.Join(' ', b.Authors.Select(a => "A" + a.Id)),
                string.Empty,
                "l",
                b.Cover,
                rating,
                b.LiveLibRatings,
                string.Empty,
                string.Empty
            };
            ruTop.Add(id);
            if (b.Genre is { Length: > 0 } genre)
            {
                ruGenres.TryAdd(id, genre);
            }
        }
    }
    Console.WriteLine($"  Российские книги: {ruBooks.Count:N0} с LiveLib, в топе {ruTop.Count:N0}");

    // ---- the new books of each year (Hardcover) -------------------------------
    // Wikidata's top is the classics (a book gathers Wikipedia articles over
    // years): the years since 1950 are chosen from Hardcover's readers, as
    // the films' tops — per year 80% the most read, 20% the best rated of
    // the year's most read; fewer readers asked of the last two years (they
    // are still coming), the current year's share as much of it as has
    // passed. The last two years are asked every run, the others weekly.
    var hcTop = new List<string>();
    if (File.Exists(hcKeyPath))
    {
        var yearsPath = Path.Combine(cacheDir, "hardcover-years.json");
        var hcYears = File.Exists(yearsPath)
            ? JsonSerializer.Deserialize<Dictionary<int, HcYear>>(File.ReadAllText(yearsPath)) ?? new()
            : new Dictionary<int, HcYear>();
        using var hcHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };
        hcHttp.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", File.ReadAllText(hcKeyPath).Trim());
        hcHttp.DefaultRequestHeaders.UserAgent.ParseAdd("MovieClassics/1.0 (book tops for the MovieNote app)");
        try
        {
            for (var year = HcFirstYear; year <= currentYear; year++)
            {
                var recent = year >= currentYear - 1;
                if (hcYears.TryGetValue(year, out var cached) && DateTime.UtcNow - cached.At < TimeSpan.FromDays(recent ? 0.5 : 7))
                {
                    continue;
                }
                var minUsers = year == currentYear ? HcMinUsersCurrent : year == currentYear - 1 ? HcMinUsersLast : HcMinUsers;
                await Task.Delay(1100); // 60 a minute
                using var response = await hcHttp.PostAsync("https://api.hardcover.app/v1/graphql", new StringContent(JsonSerializer.Serialize(new
                {
                    query = "query($y:Int!,$u:Int!,$n:Int!){ books(where:{release_year:{_eq:$y}, users_count:{_gte:$u}}, order_by:{users_count:desc}, limit:$n) " +
                            "{ id title rating ratings_count users_count cached_contributors image { url } description release_date } }",
                    variables = new { y = year, u = minUsers, n = HcPoolPerYear }
                }), Encoding.UTF8, "application/json"));
                response.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var list = new List<HcBook>();
                foreach (var b in doc.RootElement.GetProperty("data").GetProperty("books").EnumerateArray())
                {
                    var authors = b.TryGetProperty("cached_contributors", out var contributors) && contributors.ValueKind == JsonValueKind.Array
                        ? contributors.EnumerateArray()
                            // The authors ("Author" or no role), not translators or illustrators.
                            .Where(c => !c.TryGetProperty("contribution", out var role) || role.ValueKind == JsonValueKind.Null || role.GetString() == "Author")
                            .Select(c => c.GetProperty("author"))
                            .Select(a => new RuAuthor(a.GetProperty("id").GetInt32(), a.GetProperty("name").GetString() ?? string.Empty))
                            .Take(3)
                            .ToList()
                        : new List<RuAuthor>();
                    var description = b.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty : string.Empty;
                    list.Add(new HcBook(
                        b.GetProperty("id").GetInt32(),
                        b.GetProperty("title").GetString() ?? string.Empty,
                        b.TryGetProperty("rating", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetDouble() : 0,
                        b.GetProperty("ratings_count").GetInt32(),
                        b.GetProperty("users_count").GetInt32(),
                        authors,
                        b.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.Object && image.TryGetProperty("url", out var url) ? url.GetString() ?? string.Empty : string.Empty,
                        description.Length > 600 ? description[..600].TrimEnd() + "…" : description,
                        b.TryGetProperty("release_date", out var released) && released.ValueKind == JsonValueKind.String ? released.GetString() : null));
                }
                hcYears[year] = new HcYear(list, DateTime.UtcNow);
                Console.Write($"\r  Hardcover: годы, {year}: {list.Count}   ");
            }
            Console.WriteLine();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"\n  ! Hardcover, годы: {ex.Message}");
        }
        File.WriteAllText(yearsPath, JsonSerializer.Serialize(hcYears));

        // A book Wikidata knows keeps its entry (found by the Hardcover id,
        // else by its title in Wikidata); the others take Wikidata's Russian title.
        var byHcId = hc.Where(pair => pair.Value.Book > 0 && books.ContainsKey(pair.Key))
            .GroupBy(pair => pair.Value.Book)
            .ToDictionary(group => group.Key, group => group.First().Key);
        var chosen = new List<(int Year, HcBook Book)>();
        foreach (var (year, cached) in hcYears.Where(pair => pair.Key <= currentYear).OrderBy(pair => pair.Key))
        {
            var quotaY = YearQuota(HcYearQuota, year);
            var pool = cached.Books.Where(b => b.Authors.Count > 0 && b.Title.Length > 0 && (b.Ratings < 20 || b.Rating >= HcMinRating))
                .OrderByDescending(b => b.Users).ToList();
            var usersPart = pool.Take((int)Math.Round(quotaY * 0.8)).ToList();
            var ratingPart = pool.Skip(usersPart.Count).Where(b => b.Ratings >= 20).OrderByDescending(b => b.Rating)
                .Take(quotaY - usersPart.Count).ToList();
            chosen.AddRange(usersPart.Concat(ratingPart).Select(b => (year, b)));
        }
        var inWikidata = await HardcoverInWikidataAsync(chosen.Select(c => c.Book).Where(b => !byHcId.ContainsKey(b.Id)));
        foreach (var (year, b) in chosen)
        {
            inWikidata.TryGetValue(b.Id, out var found);
            var q = byHcId.GetValueOrDefault(b.Id) ?? (found?.Id is { } wq && books.ContainsKey(wq) ? wq : null);
            if (q != null)
            {
                hcTop.Add(q);
                if (b.Released != null)
                {
                    releasedOn.TryAdd(q, b.Released);
                }
                continue;
            }
            var id = "H" + b.Id;
            if (b.Released != null)
            {
                releasedOn.TryAdd(id, b.Released);
            }
            foreach (var author in b.Authors)
            {
                bookAuthors.TryAdd("HA" + author.Id, author.Name + "|" + author.Name);
            }
            books[id] = new object[]
            {
                (found?.Ru ?? b.Title) + "|" + b.Title, year, 0, (int)Math.Round(b.Rating * 10), b.Ratings, 0, string.Empty, "|",
                string.Join(' ', b.Authors.Select(a => "HA" + a.Id)), string.Empty, "h",
                string.Empty, 0, 0, b.Image, b.Description
            };
            hcTop.Add(id);
        }
        Console.WriteLine($"  Hardcover: в топе по годам {hcTop.Count:N0} книг ({HcFirstYear}–{currentYear})");
    }

    // "top": the famous books, best known first.
    // Famous, but not a book to offer: «Mein Kampf».
    var notInTop = new HashSet<string> { "Q48244" };
    // Only books readers rated enough on Hardcover: fame alone (Wikipedia's
    // articles) let in dictionaries and documents, and a handful of ratings
    // makes a rating noise. Fewer asked of the last two years (still rated).
    int TopMinRatings(int year) => year >= currentYear ? 15 : year == currentYear - 1 ? 30 : 50;
    bool RatedEnough(string id) => books[id][10] is "h" && (int)books[id][4] >= TopMinRatings((int)books[id][1]);
    var top = string.Join(' ', topIds.Where(id => books.ContainsKey(id) && !notInTop.Contains(id)).OrderByDescending(id => wiki.Works[id].Fame)
        .Concat(hcTop).Distinct().Where(RatedEnough));

    // The top's books with no Russian article: their translation's Russian
    // title and LitRes's annotation (fields 16, 17), so the Russian UI can
    // offer them too.
    string English(string pair) => pair.Contains('|') ? pair[(pair.IndexOf('|') + 1)..] : pair;
    var noRussian = top.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Where(id => !id.StartsWith('L') && ((string)books[id][7]).Split('|')[0].Length == 0)
        .Select(id => (Id: id, Title: English((string)books[id][0]), Author: ((string)books[id][8]).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(a => English(bookAuthors.GetValueOrDefault(a, string.Empty))).FirstOrDefault() ?? string.Empty, Year: (int)books[id][1]))
        .Where(w => w.Title.Length > 0)
        .ToList();
    var ruTexts = await RussianTextsAsync(noRussian);
    var translated = 0;
    foreach (var (id, title, _, _) in noRussian)
    {
        if (!ruTexts.TryGetValue(id, out var ru) || ru.Title == null)
        {
            continue;
        }
        books[id][0] = ru.Title + "|" + title;
        // A Hardcover author's Russian name (Wikidata's authors have theirs).
        var firstAuthor = ((string)books[id][8]).Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (ru.Author != null && firstAuthor is { } aid && aid.StartsWith("HA") && bookAuthors.TryGetValue(aid, out var names))
        {
            bookAuthors[aid] = ru.Author + "|" + English(names);
        }
        if (ru.Description != null)
        {
            books[id] = books[id].Concat(new object[] { ru.Description, ru.LitresId ?? 0 }).ToArray();
            translated++;
        }
    }
    Console.WriteLine($"  Русские описания: {translated:N0} из {noRussian.Count:N0} книг топа без русской статьи");
    // ---- news: what joined the books' tops, newest first ---------------------
    // As the films' news: the day each book first showed up in the top (or
    // the Russian top) is kept in cache/books-added.json. The run that first
    // keeps them — or first runs a new selection (BooksSelection) — takes
    // what is there as the base; only fresh releases are news then, dated by
    // their release. "news" lists the last half year; the Russian top's
    // entries ("r") go to the Russian UI alone.
    const string BooksSelection = "books:v2"; // v1: Wikidata's classics + Hardcover's years + LitRes's Russian books; v2: Hardcover's books matched in Wikidata
    var booksAddedPath = Path.Combine(cacheDir, "books-added.json");
    var booksAdded = File.Exists(booksAddedPath)
        ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(booksAddedPath)) ?? new()
        : new Dictionary<string, string>();
    var booksBootstrap = !booksAdded.ContainsKey(BooksSelection);
    var newsFrom = today.AddDays(-NewsDays);
    var bookKeys = top.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(id => (Key: "t:" + id, Id: id, Russian: false))
        .Concat(ruTop.Select(id => (Key: "r:" + id, Id: id, Russian: true)))
        .DistinctBy(k => k.Key)
        .ToList();
    foreach (var (key, id, _) in bookKeys)
    {
        if (booksBootstrap)
        {
            var fresh = releasedOn.TryGetValue(id, out var date) &&
                        DateTime.TryParse(date, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var released) &&
                        released <= today && released >= newsFrom;
            booksAdded.TryAdd(key, fresh ? DateTime.Parse(date!, System.Globalization.CultureInfo.InvariantCulture).ToString("yyyy-MM-dd") : "base");
        }
        else
        {
            booksAdded.TryAdd(key, todayText);
        }
    }
    booksAdded[BooksSelection] = "base";
    File.WriteAllText(booksAddedPath, JsonSerializer.Serialize(booksAdded));
    var newsFromText = newsFrom.ToString("yyyy-MM-dd");
    var booksNews = bookKeys
        .Where(k => booksAdded.TryGetValue(k.Key, out var at) && at != "base" && string.CompareOrdinal(at, newsFromText) >= 0)
        // New books alone: a reissue or an old book newly rated enough is no news.
        .Where(k => (int)books[k.Id][1] >= currentYear - 1)
        // One book in both tops: once, the main top's entry first.
        .GroupBy(k => k.Id)
        .Select(group => group.First())
        .Select(k => new { id = k.Id, at = booksAdded[k.Key], ru = k.Russian })
        .OrderByDescending(n => n.at, StringComparer.Ordinal)
        .ToList();
    // "at" first: the app reads it alone to take the newer of its own copy
    // and the one downloaded. It changes with the content alone, so an
    // unchanged file keeps its fingerprint and is not fetched again.
    // The genres of the tops' books (the app's top settings weigh them):
    // Hardcover's readers' genre tags, else LitRes's sections; as letters
    // (BookGenres), the strongest first — a few bytes a book.
    var hcOf = new Dictionary<string, int>();
    foreach (var id in bookKeys.Select(k => k.Id).Distinct())
    {
        if (id.StartsWith('H') && int.TryParse(id[1..], out var hcId))
        {
            hcOf[id] = hcId;
        }
        else if (hc.TryGetValue(id, out var rated) && rated.Book > 0)
        {
            hcOf[id] = rated.Book;
        }
    }
    var hcGenres = File.Exists(hcKeyPath) ? await HardcoverGenresAsync(hcOf.Values.Distinct().ToList(), File.ReadAllText(hcKeyPath).Trim()) : new();
    var bookGenres = new SortedDictionary<string, string>(StringComparer.Ordinal);
    foreach (var id in bookKeys.Select(k => k.Id).Distinct())
    {
        var letters = hcOf.TryGetValue(id, out var hcId) && hcGenres.TryGetValue(hcId, out var tagged) && tagged.Length > 0
            ? tagged
            : ruGenres.GetValueOrDefault(id);
        if (letters is { Length: > 0 })
        {
            bookGenres[id] = letters;
        }
    }
    Console.WriteLine($"  Жанры: {bookGenres.Count:N0} из {bookKeys.Select(k => k.Id).Distinct().Count():N0} книг топов");
    var booksPath = Path.Combine(docsDir, "data", "books.json");
    var booksBody = JsonSerializer.Serialize(new { authors = bookAuthors, books, films, top, ru = string.Join(' ', ruTop), news = booksNews, genres = bookGenres }, jsonOpts);
    var booksAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
    if (File.Exists(booksPath) && File.ReadAllText(booksPath) is var publishedBooks &&
        System.Text.RegularExpressions.Regex.Match(publishedBooks, @"^\{""at"":""([^""]+)"",") is { Success: true } stamp &&
        publishedBooks[stamp.Length..] == booksBody[1..])
    {
        booksAt = stamp.Groups[1].Value;
    }
    File.WriteAllText(booksPath, $"{{\"at\":\"{booksAt}\",{booksBody[1..]}");
    Console.WriteLine($"  books.json: новинок {booksNews.Count:N0}{(booksBootstrap ? " (первый прогон: база)" : string.Empty)}");
    Console.WriteLine($"  books.json: {films.Count:N0} экранизаций, {books.Count:N0} книг (в топе {topIds.Count(books.ContainsKey):N0}), {bookAuthors.Count:N0} авторов, " +
                      $"с оценкой {books.Values.Count(b => (int)b[3] > 0):N0} (Hardcover {books.Values.Count(b => (string)b[10] == "h"):N0}), с картинкой Википедии {books.Values.Count(b => ((string)b[9]).Length > 0):N0}");
}

// LitRes's Russian sections: their popular and new books, then each
// candidate's card (LiveLib's rating, the year written), cached: a month,
// a week for the last two years' books. At most RuBookCardsPerRun cards
// a run, the most rated on LitRes first.
async Task<List<RuBook>> FetchRussianBooksAsync()
{
    var dir = Path.Combine(cacheDir, "litres");
    Directory.CreateDirectory(dir);
    var cardsPath = Path.Combine(dir, "cards.json");
    var cards = File.Exists(cardsPath)
        ? JsonSerializer.Deserialize<Dictionary<int, RuBook>>(File.ReadAllText(cardsPath)) ?? new()
        : new Dictionary<int, RuBook>();
    if (smoke)
    {
        return cards.Values.ToList();
    }
    using var lr = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(30) };
    lr.DefaultRequestHeaders.UserAgent.ParseAdd("MovieClassics/1.0 (book tops for the MovieNote app)");
    async Task<JsonElement?> Get(string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await Task.Delay(1000); // one a second, as LitRes asks
            try
            {
                using var response = await lr.GetAsync("https://api.litres.ru/foundation/api/" + path);
                if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
                {
                    await Task.Delay(TimeSpan.FromSeconds(20 * (attempt + 1)));
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                return doc.RootElement.GetProperty("payload").Clone();
            }
            catch (Exception) when (attempt < 2)
            {
                await Task.Delay(TimeSpan.FromSeconds(10));
            }
        }
        return null;
    }
    static int Year(JsonElement art, string field) =>
        art.TryGetProperty(field, out var date) && date.GetString() is { Length: >= 4 } text && int.TryParse(text[..4], out var y) ? y : 0;

    // The candidates: id → LitRes's own rating count (the order cards are asked in).
    var candidates = new Dictionary<int, int>();
    var sectionOf = new Dictionary<int, int>();
    try
    {
        foreach (var (genre, popularPages, newPages) in RuBookGenres)
        {
            foreach (var (order, pages) in new[] { ("popular", popularPages), ("new", newPages) })
            {
                for (var page = 0; page < pages; page++)
                {
                    var payload = await Get($"genres/{genre}/arts?o={order}&art_types=text_book&limit=100&offset={page * 100}");
                    if (payload == null || !payload.Value.TryGetProperty("data", out var data) || data.GetArrayLength() == 0)
                    {
                        break;
                    }
                    foreach (var art in data.EnumerateArray())
                    {
                        var count = art.GetProperty("rating").GetProperty("rated_total_count").GetInt32();
                        var written = Year(art, "date_written_at");
                        // Not a first look at books nobody rated, unless new.
                        if (count >= 20 || written >= currentYear - 1 && count >= 3)
                        {
                            candidates[art.GetProperty("id").GetInt32()] = count;
                            sectionOf.TryAdd(art.GetProperty("id").GetInt32(), genre);
                        }
                    }
                }
                Console.Write($"\r  ЛитРес: {candidates.Count:N0} книг-кандидатов   ");
            }
        }
        Console.WriteLine();

        bool Fresh(int id) => cards.TryGetValue(id, out var known) &&
                              (known.YearWritten != null || known.Year < currentYear - 2) && known.Genre != null &&
                              DateTime.UtcNow - known.At < TimeSpan.FromDays(known.Year >= currentYear - 1 ? 7 : 30);
        var wanted = candidates.Where(pair => !Fresh(pair.Key)).OrderByDescending(pair => pair.Value)
            .Take(RuBookCardsPerRun).Select(pair => pair.Key).ToList();
        var asked = 0;
        foreach (var id in wanted)
        {
            var payload = await Get($"arts/{id}");
            if (payload?.TryGetProperty("data", out var art) != true)
            {
                continue;
            }
            var authors = art.GetProperty("persons").EnumerateArray()
                .Where(p => p.GetProperty("role").GetString() == "author")
                .Select(p => new RuAuthor(p.GetProperty("id").GetInt32(), p.GetProperty("full_name").GetString() ?? string.Empty))
                .ToList();
            var written = Year(art, "date_written_at");
            cards[id] = new RuBook(
                id,
                art.GetProperty("title").GetString() ?? string.Empty,
                // No year written: a new book's publication, else none (a classic's is a reprint's).
                written > 0 ? written : Year(art, "publication_date") is var published && published >= currentYear - 2 ? published : 0,
                authors,
                art.TryGetProperty("livelib_rated_avg", out var avg) && avg.ValueKind == JsonValueKind.Number ? avg.GetDouble() : 0,
                art.TryGetProperty("livelib_rated_count", out var count) && count.ValueKind == JsonValueKind.Number ? count.GetInt32() : 0,
                art.GetProperty("cover_url").GetString() ?? string.Empty,
                art.TryGetProperty("is_selfpub", out var self) && self.ValueKind == JsonValueKind.True,
                DateTime.UtcNow,
                art.TryGetProperty("first_time_sale_at", out var sale) && sale.ValueKind == JsonValueKind.String ? sale.GetString() : null,
                written > 0,
                Genre: BookGenres.FromLitres(art.TryGetProperty("genres", out var genres) && genres.ValueKind == JsonValueKind.Array
                    ? genres.EnumerateArray().Select(g => g.GetProperty("name").GetString() ?? string.Empty)
                    : []));
            asked++;
            Console.Write($"\r  ЛитРес: карточки {asked}/{wanted.Count}   ");
            if (asked % 200 == 0)
            {
                File.WriteAllText(cardsPath, JsonSerializer.Serialize(cards));
            }
        }
        Console.WriteLine();
    }
    catch (Exception ex)
    {
        Console.WriteLine($"\n  ! ЛитРес: {ex.Message}");
    }
    File.WriteAllText(cardsPath, JsonSerializer.Serialize(cards));

    // A book of the last two years may be a reissue: LitRes dates some
    // reissues as written that year («Калечина-Малечина», 2017, as 2026).
    // Its editions (the same title and author) are looked up once; the
    // earliest year among them stands.
    var editionsAsked = 0;
    try
    {
        foreach (var (id, book) in cards.Where(pair => pair.Value.Year >= currentYear - 2 && pair.Value.Earliest == null &&
                                                         !pair.Value.SelfPublished && pair.Value.Authors.Count > 0 && pair.Value.LiveLibRatings > 0).ToList())
        {
            var surname = book.Authors[0].Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
            var key = RuKey(book.Title, book.Authors.Select(a => a.Name));
            var earliest = book.Year;
            if (await Get("search?types=text_book&limit=20&q=" + Uri.EscapeDataString($"{book.Title} {surname}")) is { } found &&
                found.TryGetProperty("data", out var hits))
            {
                foreach (var hit in hits.EnumerateArray())
                {
                    var art = hit.GetProperty("instance");
                    var authors = art.GetProperty("persons").EnumerateArray()
                        .Where(p => p.GetProperty("role").GetString() == "author")
                        .Select(p => p.GetProperty("full_name").GetString() ?? string.Empty);
                    if (RuKey(art.GetProperty("title").GetString() ?? string.Empty, authors) == key && Year(art, "date_written_at") is > 0 and var year)
                    {
                        earliest = Math.Min(earliest, year);
                    }
                }
            }
            cards[id] = book with { Earliest = earliest };
            editionsAsked++;
            Console.Write($"\r  ЛитРес: издания {editionsAsked}   ");
        }
        if (editionsAsked > 0)
        {
            Console.WriteLine();
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"\n  ! ЛитРес, издания: {ex.Message}");
    }
    File.WriteAllText(cardsPath, JsonSerializer.Serialize(cards));

    // One work, one entry: its editions merged by title and author, the
    // most rated kept (dated by the earliest edition); self-published books left out.
    return cards.Values
        .Select(b => b.Genre is { Length: > 0 } ? b : b with { Genre = BookGenres.FromSection(sectionOf.GetValueOrDefault(b.Id)) })
        // LitRes names a publisher's series among the authors («Альпина.Проза»):
        // a dot right before a letter, unlike initials («Дж. Р. Р.»).
        .Select(b => b with { Authors = b.Authors.Where(a => !System.Text.RegularExpressions.Regex.IsMatch(a.Name, @"\.\p{L}")).ToList() })
        .Where(b => !b.SelfPublished && b.Authors.Count > 0 && b.LiveLibRatings > 0)
        .GroupBy(b => RuKey(b.Title, b.Authors.Select(a => a.Name)))
        .Select(group =>
        {
            var kept = group.OrderByDescending(b => b.LiveLibRatings).First();
            var years = group.Select(b => b.Earliest is > 0 and var e ? Math.Min(e, b.Year > 0 ? b.Year : e) : b.Year).Where(y => y > 0).ToList();
            return years.Count > 0 ? kept with { Year = years.Min() } : kept;
        })
        .ToList();
}

// The same book's key in LitRes and Wikidata: the title and the first
// author's surname, lower case, «ё» as «е», no punctuation.
static string RuKey(string title, IEnumerable<string> authors)
{
    static string Plain(string text) =>
        new string(text.ToLowerInvariant().Replace('ё', 'е').Where(c => char.IsLetterOrDigit(c) || c == ' ').ToArray()).Trim();
    var surname = authors.Select(a => Plain(a).Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()).FirstOrDefault(s => s != null) ?? string.Empty;
    return Plain(title) + "|" + surname;
}

// Hardcover's books in Wikidata: found by the English title, the author's
// surname checked; their Wikidata id (a book already kept takes their place)
// and Russian title. Cached for two months (a miss too).
async Task<Dictionary<int, HcWiki>> HardcoverInWikidataAsync(IEnumerable<HcBook> found)
{
    var path = Path.Combine(cacheDir, "hardcover-wikidata.json");
    var known = File.Exists(path)
        ? JsonSerializer.Deserialize<Dictionary<int, HcWiki>>(File.ReadAllText(path)) ?? new()
        : new Dictionary<int, HcWiki>();
    using var wd = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    wd.DefaultRequestHeaders.UserAgent.ParseAdd("MovieClassics/1.0 (https://ru.movienote.app; contact@movienote.app)");
    static string Plain(string text) =>
        new string(text.ToLowerInvariant().Normalize(NormalizationForm.FormD).Where(c => char.IsLetterOrDigit(c) || c == ' ').ToArray()).Trim();
    async Task<JsonElement> Api(string query)
    {
        for (var attempt = 0; ; attempt++)
        {
            await Task.Delay(250);
            using var response = await wd.GetAsync("https://www.wikidata.org/w/api.php?format=json&" + query);
            if ((int)response.StatusCode == 429 && attempt < 4)
            {
                await Task.Delay(TimeSpan.FromSeconds(15 * (attempt + 1)));
                continue;
            }
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.Clone();
        }
    }
    var wanted = found.DistinctBy(b => b.Id)
        .Where(b => b.Authors.Count > 0 && (!known.TryGetValue(b.Id, out var k) || DateTime.UtcNow - k.At > TimeSpan.FromDays(60)))
        .ToList();
    var done = 0;
    try
    {
        foreach (var book in wanted)
        {
            // The title before a subtitle ("Everything Is Tuberculosis: The History…").
            var title = book.Title.Split(':')[0].Trim();
            var search = await Api("action=wbsearchentities&type=item&language=en&limit=7&search=" + Uri.EscapeDataString(title));
            var candidates = search.GetProperty("search").EnumerateArray().Select(c => c.GetProperty("id").GetString()!).ToList();
            HcWiki result = new(null, null, DateTime.UtcNow);
            if (candidates.Count > 0)
            {
                var entities = (await Api("action=wbgetentities&props=labels|claims&languages=ru|en&ids=" + string.Join('|', candidates)))
                    .GetProperty("entities");
                var authorIds = candidates
                    .SelectMany(id => entities.GetProperty(id).TryGetProperty("claims", out var claims) && claims.TryGetProperty("P50", out var p50)
                        ? p50.EnumerateArray().Select(c => c.GetProperty("mainsnak").TryGetProperty("datavalue", out var v) ? v.GetProperty("value").GetProperty("id").GetString() : null)
                        : [])
                    .OfType<string>()
                    .Distinct()
                    .Take(50)
                    .ToList();
                var authorNames = new Dictionary<string, string>();
                if (authorIds.Count > 0)
                {
                    foreach (var a in (await Api("action=wbgetentities&props=labels&languages=en&ids=" + string.Join('|', authorIds)))
                                 .GetProperty("entities").EnumerateObject())
                    {
                        if (a.Value.TryGetProperty("labels", out var labels) && labels.TryGetProperty("en", out var en))
                        {
                            authorNames[a.Name] = Plain(en.GetProperty("value").GetString() ?? string.Empty);
                        }
                    }
                }
                var surnames = book.Authors.Select(a => Plain(a.Name).Split(' ').LastOrDefault() ?? string.Empty).Where(s => s.Length > 0).ToList();
                foreach (var id in candidates)
                {
                    var entity = entities.GetProperty(id);
                    var authorsOf = entity.TryGetProperty("claims", out var claims) && claims.TryGetProperty("P50", out var p50)
                        ? p50.EnumerateArray().Select(c => c.GetProperty("mainsnak").TryGetProperty("datavalue", out var v) ? v.GetProperty("value").GetProperty("id").GetString() : null)
                            .OfType<string>().Select(a => authorNames.GetValueOrDefault(a, string.Empty)).ToList()
                        : new List<string>();
                    if (!authorsOf.Any(name => surnames.Any(s => name.EndsWith(s))))
                    {
                        continue;
                    }
                    var ru = entity.TryGetProperty("labels", out var labels) && labels.TryGetProperty("ru", out var label)
                        ? label.GetProperty("value").GetString()
                        : null;
                    // A Russian title, not the English one copied.
                    result = new HcWiki(id, ru != null && ru.Any(c => c is >= 'А' and <= 'я' or 'Ё' or 'ё') ? ru : null, DateTime.UtcNow);
                    break;
                }
            }
            known[book.Id] = result;
            done++;
            Console.Write($"\r  Hardcover → Wikidata: {done}/{wanted.Count}   ");
            if (done % 100 == 0)
            {
                File.WriteAllText(path, JsonSerializer.Serialize(known));
            }
        }
        Console.WriteLine();
    }
    catch (Exception ex)
    {
        Console.WriteLine($"\n  ! Hardcover → Wikidata: {ex.Message}");
    }
    File.WriteAllText(path, JsonSerializer.Serialize(known));
    return known;
}

// Russian titles and descriptions of the translated books Wikipedia has no
// Russian article on (the new ones, as a rule): Fantlab knows a translation
// by its original title (its Russian title and the author's Russian name),
// LitRes has it under that title (its annotation and its id). A book never
// translated has none: the Russian UI does not offer it. Cached two months,
// a miss one.
// Hardcover's genre tags of its books (cached_tags "Genre", readers'
// votes): the tags with at least 40% of the strongest one's votes, as
// BookGenres' letters. 200 books a request; cached two months.
async Task<Dictionary<int, string>> HardcoverGenresAsync(List<int> wanted, string key)
{
    var path = Path.Combine(cacheDir, "hardcover-genres.json");
    var known = File.Exists(path)
        ? JsonSerializer.Deserialize<Dictionary<int, HcGenres>>(File.ReadAllText(path)) ?? new()
        : new Dictionary<int, HcGenres>();
    var asked = wanted.Where(id => !known.TryGetValue(id, out var k) || DateTime.UtcNow - k.At > TimeSpan.FromDays(60)).ToList();
    if (asked.Count > 0)
    {
        using var web = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        web.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        web.DefaultRequestHeaders.UserAgent.ParseAdd("MovieClassics/1.0 (book tops for the MovieNote app)");
        var done = 0;
        try
        {
            foreach (var chunk in asked.Chunk(200))
            {
                await Task.Delay(1100); // 60 a minute
                using var response = await web.PostAsync("https://api.hardcover.app/v1/graphql", new StringContent(JsonSerializer.Serialize(new
                {
                    query = "query($ids:[Int!]){ books(where:{id:{_in:$ids}}) { id cached_tags } }",
                    variables = new { ids = chunk }
                }), Encoding.UTF8, "application/json"));
                if ((int)response.StatusCode == 429)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30));
                    continue;
                }
                response.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                foreach (var book in doc.RootElement.GetProperty("data").GetProperty("books").EnumerateArray())
                {
                    var tags = new List<(string Tag, int Count)>();
                    if (book.TryGetProperty("cached_tags", out var cached) && cached.ValueKind == JsonValueKind.Object &&
                        cached.TryGetProperty("Genre", out var genre) && genre.ValueKind == JsonValueKind.Array)
                    {
                        tags = genre.EnumerateArray()
                            .Select(t => (t.GetProperty("tag").GetString() ?? string.Empty, t.TryGetProperty("count", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0))
                            .OrderByDescending(t => t.Item2)
                            .ToList();
                    }
                    var strongest = tags.Count > 0 ? tags[0].Count : 0;
                    known[book.GetProperty("id").GetInt32()] = new HcGenres(
                        BookGenres.FromTags(tags.Where(t => t.Count >= strongest * 0.4).Select(t => t.Tag)), DateTime.UtcNow);
                }
                done += chunk.Length;
                Console.Write($"\r  Hardcover: жанры {done}/{asked.Count}   ");
            }
            Console.WriteLine();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"\n  ! Hardcover, жанры: {ex.Message}");
        }
        File.WriteAllText(path, JsonSerializer.Serialize(known));
    }
    return known.ToDictionary(pair => pair.Key, pair => pair.Value.Letters);
}

async Task<Dictionary<string, RuText>> RussianTextsAsync(IEnumerable<(string Id, string Title, string Author, int Year)> wanted)
{
    var path = Path.Combine(cacheDir, "ru-texts.json");
    var known = File.Exists(path)
        ? JsonSerializer.Deserialize<Dictionary<string, RuText>>(File.ReadAllText(path)) ?? new()
        : new Dictionary<string, RuText>();
    using var web = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(30) };
    web.DefaultRequestHeaders.UserAgent.ParseAdd("MovieClassics/1.0 (book tops for the MovieNote app)");
    static string Plain(string text) =>
        new string(text.ToLowerInvariant().Replace('ё', 'е').Normalize(NormalizationForm.FormD)
            .Where(c => char.IsLetterOrDigit(c) || c == ' ').ToArray()).Replace("the ", "").Trim();
    async Task<JsonElement?> Get(string url)
    {
        await Task.Delay(1000); // one a second, both sites
        try
        {
            using var doc = JsonDocument.Parse(await web.GetStringAsync(url));
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }
    var asked = wanted.Where(w => !known.TryGetValue(w.Id, out var k) ||
                                  DateTime.UtcNow - k.At > TimeSpan.FromDays(k.Title == null ? 30 : 60)).ToList();
    var done = 0;
    var found = 0;
    foreach (var (id, title, author, year) in asked)
    {
        RuText result = new(null, null, null, null, DateTime.UtcNow);
        var original = Plain(title.Split(':')[0]);
        var surname = Plain(author).Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
        // Fantlab: the work of that original title by that author, translated.
        if (await Get("https://api.fantlab.ru/search-works?page=1&q=" + Uri.EscapeDataString(title.Split(':')[0])) is { } fantlab &&
            fantlab.TryGetProperty("matches", out var matches) && matches.ValueKind == JsonValueKind.Array)
        {
            foreach (var work in matches.EnumerateArray())
            {
                var rus = work.TryGetProperty("rusname", out var r) ? r.GetString() ?? string.Empty : string.Empty;
                var name = work.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                var authors = work.TryGetProperty("all_autor_name", out var a) ? Plain(a.GetString() ?? string.Empty) : string.Empty;
                var workYear = work.TryGetProperty("year", out var y) && y.ValueKind == JsonValueKind.Number ? y.GetInt32() : 0;
                if (rus.Length == 0 || Plain(name) != original || surname.Length > 0 && !authors.Contains(surname) ||
                    year > 0 && workYear > 0 && Math.Abs(workYear - year) > 2)
                {
                    continue;
                }
                var rusAuthor = work.TryGetProperty("autor_rusname", out var ra) ? ra.GetString() : null;
                result = result with { Title = rus, Author = rusAuthor };
                break;
            }
        }
        // LitRes: the translation by its Russian title and the author's Russian surname.
        if (result.Title != null)
        {
            var rusSurname = (result.Author ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
            if (await Get("https://api.litres.ru/foundation/api/search?types=text_book&limit=10&q=" +
                          Uri.EscapeDataString($"{result.Title} {rusSurname}".Trim())) is { } search &&
                search.TryGetProperty("payload", out var payload) && payload.TryGetProperty("data", out var hits))
            {
                var best = hits.EnumerateArray()
                    .Select(hit => hit.GetProperty("instance"))
                    .Where(art => Plain(art.GetProperty("title").GetString() ?? string.Empty).StartsWith(Plain(result.Title)) &&
                                  (rusSurname.Length == 0 || art.GetProperty("persons").EnumerateArray()
                                      .Any(p => p.GetProperty("role").GetString() == "author" &&
                                                Plain(p.GetProperty("full_name").GetString() ?? string.Empty).EndsWith(Plain(rusSurname)))))
                    .OrderByDescending(art => art.GetProperty("rating").GetProperty("rated_total_count").GetInt32())
                    .Select(art => (int?)art.GetProperty("id").GetInt32())
                    .FirstOrDefault();
                if (best is { } litresId && await Get($"https://api.litres.ru/foundation/api/arts/{litresId}") is { } card &&
                    card.TryGetProperty("payload", out var cardPayload) && cardPayload.TryGetProperty("data", out var art) &&
                    art.TryGetProperty("html_annotation", out var annotation) && annotation.GetString() is { Length: > 0 } html)
                {
                    // Its paragraphs as text, without the warnings the law asks for (in capitals).
                    var text = string.Join("\n", System.Text.RegularExpressions.Regex.Split(html, @"</p>|<br\s*/?>")
                        .Select(p => System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(p, "<[^>]+>", string.Empty)).Trim())
                        .Where(p => p.Length > 0 && p.Count(char.IsLower) > p.Count(char.IsUpper)));
                    result = result with { Description = text.Length > 600 ? text[..600].TrimEnd() + "…" : text, LitresId = litresId };
                }
            }
        }
        known[id] = result;
        done++;
        found += result.Description != null ? 1 : 0;
        Console.Write($"\r  Русские описания: {done}/{asked.Count}, найдено {found}   ");
        if (done % 50 == 0)
        {
            File.WriteAllText(path, JsonSerializer.Serialize(known));
        }
    }
    if (asked.Count > 0)
    {
        Console.WriteLine();
    }
    File.WriteAllText(path, JsonSerializer.Serialize(known));
    return known;
}

async Task<BooksWiki> FetchBooksWikiAsync()
{
    async Task<List<Dictionary<string, string>>> Sparql(string query)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "https://query.wikidata.org/sparql")
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["query"] = query })
                };
                request.Headers.Accept.ParseAdd("application/sparql-results+json");
                request.Headers.UserAgent.ParseAdd("MovieClassics/1.0 (https://aldrd.github.io/movieclassics/; books for a personal app)");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                await Task.Delay(300); // a calm pace
                using var response = await http.SendAsync(request, cts.Token);
                response.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
                return doc.RootElement.GetProperty("results").GetProperty("bindings").EnumerateArray()
                    .Select(row => row.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetProperty("value").GetString() ?? ""))
                    .ToList();
            }
            catch when (attempt < 5)
            {
                // Wikidata's query service often answers 502/429 for a while.
                await Task.Delay(TimeSpan.FromSeconds(15 * (attempt + 1)));
            }
        }
    }
    static string Q(string uri) => uri[(uri.LastIndexOf('/') + 1)..];

    var films = new Dictionary<string, List<string>>();
    var authors = new HashSet<string>();
    foreach (var row in await Sparql("SELECT ?imdb ?book ?author WHERE { ?film wdt:P345 ?imdb; wdt:P144 ?book. ?book wdt:P50 ?author. }"))
    {
        if (!row["imdb"].StartsWith("tt") || !row["author"].Contains("/entity/Q"))
        {
            continue;
        }
        var book = Q(row["book"]);
        var list = films.GetOrAdd(row["imdb"], () => new List<string>());
        if (!list.Contains(book))
        {
            list.Add(book);
        }
        authors.Add(Q(row["author"]));
    }
    Console.WriteLine($"  Wikidata: {films.Count:N0} экранизаций, {authors.Count:N0} авторов");

    // Books only: no comics, manga, editions, chapters, series of books.
    var bookTypes = new HashSet<string> { "Q7725634", "Q47461344", "Q571", "Q8261", "Q149537", "Q49084", "Q25379", "Q5185279", "Q1279564" };
    var notBooks = new HashSet<string> { "Q21198342", "Q3331189", "Q2831984", "Q1980247", "Q14406742", "Q11424", "Q1004", "Q7889", "Q1667921", "Q277759", "Q13593966",
        // Scripture and documents: the best known "books" by articles, not reading.
        "Q29154430", "Q179461", "Q215495", "Q34274", "Q820655", "Q7755", "Q727002", "Q7048853", "Q64689000", "Q63203971",
        "Q62662439", "Q47148", "Q46337", "Q3497659", "Q1194894", "Q1194040", "Q116741026", "Q1002697", "Q1295240" };
    var works = new Dictionary<string, BookWork>();
    var types = new Dictionary<string, HashSet<string>>();
    var names = new Dictionary<string, BookName>();
    var asked = 0;
    foreach (var chunk in authors.Chunk(200))
    {
        var values = string.Join(' ', chunk.Select(a => "wd:" + a));
        var rows = await Sparql("SELECT ?author ?work ?n ?type ?ru ?en ?date ?made ?ol ?wru ?wen WHERE { VALUES ?author { " + values + " } " +
            "?work wdt:P50 ?author; wikibase:sitelinks ?n. FILTER(?n >= 2) " +
            "OPTIONAL { ?work wdt:P31 ?type } " +
            "OPTIONAL { ?work rdfs:label ?ru FILTER(lang(?ru)=\"ru\") } OPTIONAL { ?work rdfs:label ?en FILTER(lang(?en)=\"en\") } " +
            "OPTIONAL { ?work wdt:P577 ?date } OPTIONAL { ?work wdt:P571 ?made } OPTIONAL { ?work wdt:P648 ?ol } " +
            "OPTIONAL { ?ar schema:about ?work; schema:isPartOf <https://ru.wikipedia.org/>; schema:name ?wru } " +
            "OPTIONAL { ?ae schema:about ?work; schema:isPartOf <https://en.wikipedia.org/>; schema:name ?wen } }");
        foreach (var row in rows)
        {
            var id = Q(row["work"]);
            if (!works.TryGetValue(id, out var w))
            {
                works[id] = w = new BookWork { Fame = int.Parse(row["n"]) };
            }
            var author = Q(row["author"]);
            if (!w.Authors.Contains(author))
            {
                w.Authors.Add(author);
            }
            if (row.TryGetValue("type", out var type))
            {
                types.GetOrAdd(id, () => new HashSet<string>()).Add(Q(type));
            }
            w.Ru ??= row.GetValueOrDefault("ru");
            w.En ??= row.GetValueOrDefault("en");
            w.Ol ??= row.GetValueOrDefault("ol");
            w.WikiRu ??= row.GetValueOrDefault("wru");
            w.WikiEn ??= row.GetValueOrDefault("wen");
            w.AddDate(row.GetValueOrDefault("date"));
            w.AddDate(row.GetValueOrDefault("made"));
        }
        // The authors' names.
        foreach (var row in await Sparql("SELECT ?a ?ru ?en ?died WHERE { VALUES ?a { " + values + " } OPTIONAL { ?a wdt:P570 ?died } " +
                                         "OPTIONAL { ?a rdfs:label ?ru FILTER(lang(?ru)=\"ru\") } OPTIONAL { ?a rdfs:label ?en FILTER(lang(?en)=\"en\") } }"))
        {
            names[Q(row["a"])] = new BookName(row.GetValueOrDefault("ru"), row.GetValueOrDefault("en"),
                row.GetValueOrDefault("died") is { Length: >= 4 } died && !died.StartsWith('-') && int.TryParse(died[..4], out var diedYear) ? diedYear : 0);
        }
        asked += chunk.Length;
        Console.Write($"\r  Wikidata: авторы {asked}/{authors.Count}   ");
    }
    Console.WriteLine();

    // The top: famous works of any author, details asked like the above.
    var top = new List<string>();
    foreach (var type in new[] { "Q7725634", "Q47461344" })
    {
        foreach (var row in await Sparql($"SELECT ?work WHERE {{ ?work wdt:P31 wd:{type}; wikibase:sitelinks ?n. FILTER(?n >= 12) }}"))
        {
            var id = Q(row["work"]);
            if (!top.Contains(id))
            {
                top.Add(id);
            }
        }
    }
    Console.WriteLine($"  Wikidata: топ — {top.Count:N0} книг");
    var newAuthors = new HashSet<string>();
    foreach (var chunk in top.Where(id => !works.ContainsKey(id)).Chunk(200))
    {
        var values = string.Join(' ', chunk.Select(id => "wd:" + id));
        var rows = await Sparql("SELECT ?work ?author ?n ?type ?ru ?en ?date ?made ?ol ?wru ?wen WHERE { VALUES ?work { " + values + " } " +
            "?work wikibase:sitelinks ?n. OPTIONAL { ?work wdt:P50 ?author } OPTIONAL { ?work wdt:P31 ?type } " +
            "OPTIONAL { ?work rdfs:label ?ru FILTER(lang(?ru)=\"ru\") } OPTIONAL { ?work rdfs:label ?en FILTER(lang(?en)=\"en\") } " +
            "OPTIONAL { ?work wdt:P577 ?date } OPTIONAL { ?work wdt:P571 ?made } OPTIONAL { ?work wdt:P648 ?ol } " +
            "OPTIONAL { ?ar schema:about ?work; schema:isPartOf <https://ru.wikipedia.org/>; schema:name ?wru } " +
            "OPTIONAL { ?ae schema:about ?work; schema:isPartOf <https://en.wikipedia.org/>; schema:name ?wen } }");
        foreach (var row in rows)
        {
            var id = Q(row["work"]);
            if (!works.TryGetValue(id, out var w))
            {
                works[id] = w = new BookWork { Fame = int.Parse(row["n"]) };
            }
            // "Unknown value" comes as a blank node: no author.
            if (row.TryGetValue("author", out var authorUri) && authorUri.Contains("/entity/Q") && Q(authorUri) is var author && !w.Authors.Contains(author))
            {
                w.Authors.Add(author);
                if (!names.ContainsKey(author))
                {
                    newAuthors.Add(author);
                }
            }
            if (row.TryGetValue("type", out var type))
            {
                types.GetOrAdd(id, () => new HashSet<string>()).Add(Q(type));
            }
            w.Ru ??= row.GetValueOrDefault("ru");
            w.En ??= row.GetValueOrDefault("en");
            w.Ol ??= row.GetValueOrDefault("ol");
            w.WikiRu ??= row.GetValueOrDefault("wru");
            w.WikiEn ??= row.GetValueOrDefault("wen");
            w.AddDate(row.GetValueOrDefault("date"));
            w.AddDate(row.GetValueOrDefault("made"));
        }
    }
    foreach (var chunk in newAuthors.Chunk(200))
    {
        var values = string.Join(' ', chunk.Select(a => "wd:" + a));
        foreach (var row in await Sparql("SELECT ?a ?ru ?en ?died WHERE { VALUES ?a { " + values + " } OPTIONAL { ?a wdt:P570 ?died } " +
                                         "OPTIONAL { ?a rdfs:label ?ru FILTER(lang(?ru)=\"ru\") } OPTIONAL { ?a rdfs:label ?en FILTER(lang(?en)=\"en\") } }"))
        {
            names[Q(row["a"])] = new BookName(row.GetValueOrDefault("ru"), row.GetValueOrDefault("en"),
                row.GetValueOrDefault("died") is { Length: >= 4 } died && !died.StartsWith('-') && int.TryParse(died[..4], out var diedYear) ? diedYear : 0);
        }
    }
    foreach (var (id, set) in types)
    {
        if (!set.Overlaps(bookTypes) || set.Overlaps(notBooks))
        {
            works.Remove(id);
        }
    }
    foreach (var id in works.Keys.Where(id => !types.ContainsKey(id)).ToList())
    {
        works.Remove(id);
    }
    foreach (var list in films.Values)
    {
        list.RemoveAll(book => !works.ContainsKey(book));
    }
    top.RemoveAll(id => !works.ContainsKey(id));
    return new BooksWiki(DateTime.UtcNow, films.Where(pair => pair.Value.Count > 0).ToDictionary(), works, names, top, Years: true, Deaths: true);
}

// Shrunken files put back; then each file's fingerprint, so the app fetches
// only the files that changed (not ~17 MB every day).
PublishGuard.Check(Path.Combine(docsDir, "data"), lastGoodDir, lastGood);
var fileVersions = Directory.GetFiles(Path.Combine(docsDir, "data"), "*.json")
    .Where(file => Path.GetFileName(file) != "meta.json")
    .ToDictionary(Path.GetFileName, PublishGuard.Fingerprint);
var meta = new
{
    generatedAt = DateTime.UtcNow.ToString("o"),
    files = fileVersions,
    movies = selected["movie"].Count,
    series = selected["series"].Count,
    kidsMovies = kidsSelected.Count,
    movieFirstYear = movieFirst,
    seriesFirstYear = seriesFirst,
    currentYearQuotaMovies = YearQuota(MovieYearQuota, currentYear),
    currentYearQuotaSeries = YearQuota(SeriesYearQuota, currentYear),
    ruMovies = ruCounts.GetValueOrDefault("movie"),
    ruSeries = ruCounts.GetValueOrDefault("series")
};
File.WriteAllText(Path.Combine(docsDir, "data", "meta.json"), JsonSerializer.Serialize(meta, jsonOpts));

Console.WriteLine("Готово: docs/data/*.json");

// ---- helpers ---------------------------------------------------------------

async Task DownloadIfNeededAsync(string name, string target, TimeSpan maxAge)
{
    if (File.Exists(target) && File.GetLastWriteTimeUtc(target) > DateTime.UtcNow - maxAge)
    {
        Console.WriteLine($"{name}: кэш свежий");
        return;
    }

    Console.Write($"Качаю {name}… ");
    using var resp = await http.GetAsync($"https://datasets.imdbws.com/{name}", HttpCompletionOption.ResponseHeadersRead);
    resp.EnsureSuccessStatusCode();
    // Into a temp file first: a broken download must not replace the cache.
    var tmp = target + ".tmp";
    await using (var fs = File.Create(tmp))
    {
        await resp.Content.CopyToAsync(fs);
    }
    File.Move(tmp, target, overwrite: true);
    Console.WriteLine($"{new FileInfo(target).Length / 1024 / 1024} МБ");
}

static void SaveCache(string path, Dictionary<string, TmdbEntry> cache)
{
    var tmp = path + ".tmp";
    var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    File.WriteAllText(tmp, JsonSerializer.Serialize(cache, opts));
    File.Move(tmp, path, overwrite: true);

    // Cache entries have gone missing between runs before (the shell
    // incident), so verify the write actually holds everything.
    var reloaded = JsonSerializer.Deserialize<Dictionary<string, TmdbEntry>>(File.ReadAllText(path), opts);
    if (reloaded == null || reloaded.Count != cache.Count)
    {
        Console.WriteLine($"  !! SAVECACHE MISMATCH: wrote {cache.Count:N0}, file holds {reloaded?.Count ?? 0:N0}");
    }
}

static IEnumerable<(string Tconst, double Rating, int Count)> ReadRatings(string path)
{
    using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
    using var reader = new StreamReader(gz, Encoding.UTF8);
    _ = reader.ReadLine(); // header
    while (reader.ReadLine() is { } line)
    {
        var f = line.Split('\t');
        if (f.Length < 3) continue;
        if (!int.TryParse(f[2], out var count) || count <= 0) continue;
        yield return (f[0], double.Parse(f[1], System.Globalization.CultureInfo.InvariantCulture), count);
    }
}

static IEnumerable<TitleRow> ReadBasics(string path, Dictionary<string, (double Rating, int Count)> votes,
    int movieFirst, int seriesFirst, int currentYear)
{
    using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
    using var reader = new StreamReader(gz, Encoding.UTF8);
    _ = reader.ReadLine(); // header
    while (reader.ReadLine() is { } line)
    {
        var f = line.Split('\t');
        if (f.Length < 5) continue;

        string kind;
        int firstYear;
        if (f[1] == "movie") { kind = "movie"; firstYear = movieFirst; }
        // Miniseries (Chernobyl, VisionQuest) are series too.
        else if (f[1] is "tvSeries" or "tvMiniSeries") { kind = "series"; firstYear = seriesFirst; }
        else continue;

        if (f[5] == @"\N") continue; // startYear
        if (!int.TryParse(f[5], out var year) || year < firstYear || year > currentYear) continue;

        if (!votes.TryGetValue(f[0], out var v)) continue;

        var genres = f.Length > 8 && f[8] != @"\N" ? f[8].Split(',') : Array.Empty<string>();
        yield return new TitleRow(f[0], kind, year, f[2], f[3] == @"\N" ? f[2] : f[3], v.Rating, v.Count, genres);
    }
}

async Task<TmdbEntry> FetchTmdbAsync(HttpClient client, TitleRow row)
{
    var kindPath = row.Kind == "movie" ? "movie" : "tv";
    var found = await client.GetFromJsonAsync<FindResponse>(
        $"https://api.themoviedb.org/3/find/{row.ImdbId}?external_source=imdb_id&api_key={TmdbKey}&language=en-US");
    var hit = (row.Kind == "movie" ? found?.MovieResult : found?.TvResult)?.FirstOrDefault();
    if (hit == null || hit.Id == 0)
    {
        return new TmdbEntry { NotFound = true }; // negative marker: don't retry every month
    }

    var entry = new TmdbEntry
    {
        TmdbId = hit.Id,
        PosterPath = hit.PosterPath,
        TitleEn = row.Kind == "movie" ? hit.Title : hit.Name,
        OverviewEn = string.IsNullOrWhiteSpace(hit.Overview) ? null : hit.Overview
    };

    var ru = await client.GetFromJsonAsync<DetailsResponse>(
        $"https://api.themoviedb.org/3/{kindPath}/{hit.Id}?api_key={TmdbKey}&language=ru-RU");
    if (ru != null)
    {
        entry.TitleRu = row.Kind == "movie" ? ru.Title : ru.Name;
        entry.OverviewRu = string.IsNullOrWhiteSpace(ru.Overview) ? null : ru.Overview;
    }

    entry.ReleaseDate = FirstNonEmpty(
        row.Kind == "movie" ? ru?.ReleaseDate : ru?.FirstAirDate,
        row.Kind == "movie" ? hit.ReleaseDate : hit.FirstAirDate);
    entry.NoReleaseDate = entry.ReleaseDate == null;

    return entry;
}

// One light details call for entries enriched before release dates were kept.
static async Task FetchReleaseDateAsync(HttpClient client, TitleRow row, TmdbEntry entry)
{
    var kindPath = row.Kind == "movie" ? "movie" : "tv";
    var ru = await client.GetFromJsonAsync<DetailsResponse>(
        $"https://api.themoviedb.org/3/{kindPath}/{entry.TmdbId}?api_key={TmdbKey}&language=ru-RU");
    entry.ReleaseDate = row.Kind == "movie" ? ru?.ReleaseDate : ru?.FirstAirDate;
    entry.NoReleaseDate = string.IsNullOrWhiteSpace(entry.ReleaseDate);
}

// A series' end: the year of its last episode once TMDB calls it ended.
static int? SeriesEndYear(TmdbEntry? e) =>
    e?.TvStatus is "Ended" or "Canceled" && e.LastAirDate is { Length: >= 4 } date && int.TryParse(date[..4], out var year) ? year : null;

static bool SeriesOnAir(TmdbEntry? e) => e?.TvStatus is "Returning Series" or "In Production" or "Planned" or "Pilot";

// The latest season on air: its number and premiere, episodes aired / total.
static async Task FetchSeasonsAsync(HttpClient client, TmdbEntry entry)
{
    using var doc = JsonDocument.Parse(await client.GetStringAsync(
        $"https://api.themoviedb.org/3/tv/{entry.TmdbId}?api_key={TmdbKey}"));
    var root = doc.RootElement;
    static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static int? Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    entry.TvStatus = Text(root, "status");
    entry.LastAirDate = Text(root, "last_air_date");
    entry.Season = null;
    entry.SeasonDate = null;
    entry.EpisodesAired = null;
    entry.EpisodesTotal = null;
    if (root.TryGetProperty("last_episode_to_air", out var last) && last.ValueKind == JsonValueKind.Object &&
        Number(last, "season_number") is > 0 and var season)
    {
        entry.Season = season;
        entry.EpisodesAired = Number(last, "episode_number");
        if (root.TryGetProperty("seasons", out var seasons) && seasons.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in seasons.EnumerateArray())
            {
                if (Number(s, "season_number") == season)
                {
                    entry.SeasonDate = Text(s, "air_date");
                    entry.EpisodesTotal = Number(s, "episode_count");
                }
            }
        }
    }
    entry.SeasonsCheckedAt = DateTime.UtcNow;
}

// Creator candidates: "role:id:popularity:name", the most popular few per
// role. Movies: directors ('d') and writers ('w'); series also creators
// ('c'). Names in English (TMDB's default).
static async Task<List<string>> FetchCrewAsync(HttpClient client, string kind, int tmdbId, int perRole)
{
    var found = new List<(char Role, int Id, double Popularity, string Name)>();
    void Add(char role, JsonElement person)
    {
        var id = person.GetProperty("id").GetInt32();
        if (found.Any(p => p.Role == role && p.Id == id)) return;
        found.Add((role, id,
            person.TryGetProperty("popularity", out var pop) && pop.ValueKind == JsonValueKind.Number ? pop.GetDouble() : 0,
            person.GetProperty("name").GetString() ?? string.Empty));
    }
    if (kind == "series")
    {
        using var tv = JsonDocument.Parse(await client.GetStringAsync(
            $"https://api.themoviedb.org/3/tv/{tmdbId}?api_key={TmdbKey}&append_to_response=aggregate_credits"));
        foreach (var creator in tv.RootElement.GetProperty("created_by").EnumerateArray()) Add('c', creator);
        foreach (var crew in tv.RootElement.GetProperty("aggregate_credits").GetProperty("crew").EnumerateArray())
        {
            var jobs = crew.GetProperty("jobs").EnumerateArray().Select(j => j.GetProperty("job").GetString()).ToList();
            if (jobs.Contains("Director")) Add('d', crew);
            if (jobs.Any(j => j is "Writer" or "Screenplay" or "Teleplay")) Add('w', crew);
        }
    }
    else
    {
        using var doc = JsonDocument.Parse(await client.GetStringAsync(
            $"https://api.themoviedb.org/3/movie/{tmdbId}/credits?api_key={TmdbKey}"));
        foreach (var crew in doc.RootElement.GetProperty("crew").EnumerateArray())
        {
            var job = crew.GetProperty("job").GetString();
            if (job == "Director") Add('d', crew);
            else if (job is "Screenplay" or "Writer") Add('w', crew);
        }
    }
    return found.GroupBy(p => p.Role)
        .SelectMany(g => g.OrderByDescending(p => p.Popularity).Take(perRole))
        .Select(p => $"{p.Role}:{p.Id}:{p.Popularity.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}:{p.Name}")
        .ToList();
}

// A person's Russian name and best known works: per department the three
// with the most votes (a title's own entry is skipped when picking).
static async Task<PersonEntry> FetchPersonAsync(HttpClient client, int id)
{
    using var doc = JsonDocument.Parse(await client.GetStringAsync(
        $"https://api.themoviedb.org/3/person/{id}?api_key={TmdbKey}&language=ru&append_to_response=combined_credits"));
    var root = doc.RootElement;
    var works = new List<PersonWork>();
    foreach (var credit in root.GetProperty("combined_credits").GetProperty("crew").EnumerateArray())
    {
        var department = credit.TryGetProperty("department", out var d) ? d.GetString() : null;
        if (department is not ("Directing" or "Writing" or "Creator")) continue;
        var votes = credit.TryGetProperty("vote_count", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        var title = (credit.TryGetProperty("title", out var t) ? t.GetString() : null)
                    ?? (credit.TryGetProperty("name", out var n) ? n.GetString() : null);
        var original = (credit.TryGetProperty("original_title", out var ot) ? ot.GetString() : null)
                       ?? (credit.TryGetProperty("original_name", out var on) ? on.GetString() : null);
        if (votes <= 0 || string.IsNullOrWhiteSpace(title)) continue;
        works.Add(new PersonWork
        {
            Department = department,
            Media = credit.GetProperty("media_type").GetString() ?? "movie",
            TmdbId = credit.GetProperty("id").GetInt32(),
            Votes = votes,
            TitleRu = title,
            TitleOriginal = original == title ? null : original
        });
    }
    return new PersonEntry
    {
        NameRu = root.TryGetProperty("name", out var name) ? name.GetString() : null,
        CheckedAt = DateTime.UtcNow,
        // Three per department: one may be the title itself.
        Works = works.DistinctBy(w => (w.Department, w.Media, w.TmdbId))
            .GroupBy(w => w.Department)
            .SelectMany(g => g.OrderByDescending(w => w.Votes).Take(3))
            .ToList()
    };
}

// "d:id:name" / "w:id:name" / "c:id:name". Movies: every director and
// writer. Series: the creator, the director and the writer, each only when
// alone in the role.
static async Task<List<string>> FetchPeopleAsync(HttpClient client, string kind, int tmdbId)
{
    var people = new List<string>();
    if (kind == "movie")
    {
        using var doc = JsonDocument.Parse(await client.GetStringAsync(
            $"https://api.themoviedb.org/3/movie/{tmdbId}/credits?api_key={TmdbKey}"));
        foreach (var crew in doc.RootElement.GetProperty("crew").EnumerateArray())
        {
            var job = crew.GetProperty("job").GetString();
            var role = job == "Director" ? "d" : job is "Screenplay" or "Writer" ? "w" : null;
            if (role != null)
            {
                people.Add($"{role}:{crew.GetProperty("id").GetInt32()}:{crew.GetProperty("name").GetString()}");
            }
        }
        return people.Distinct().ToList();
    }

    using var tv = JsonDocument.Parse(await client.GetStringAsync(
        $"https://api.themoviedb.org/3/tv/{tmdbId}?api_key={TmdbKey}&append_to_response=aggregate_credits"));
    var root = tv.RootElement;
    var creators = root.GetProperty("created_by").EnumerateArray().ToList();
    if (creators.Count == 1)
    {
        people.Add($"c:{creators[0].GetProperty("id").GetInt32()}:{creators[0].GetProperty("name").GetString()}");
    }
    var directors = new List<JsonElement>();
    var writers = new List<JsonElement>();
    foreach (var crew in root.GetProperty("aggregate_credits").GetProperty("crew").EnumerateArray())
    {
        var jobs = crew.GetProperty("jobs").EnumerateArray().Select(j => j.GetProperty("job").GetString()).ToList();
        if (jobs.Contains("Director")) directors.Add(crew);
        if (jobs.Any(j => j is "Writer" or "Screenplay" or "Teleplay")) writers.Add(crew);
    }
    if (directors.Count == 1)
    {
        people.Add($"d:{directors[0].GetProperty("id").GetInt32()}:{directors[0].GetProperty("name").GetString()}");
    }
    if (writers.Count == 1)
    {
        people.Add($"w:{writers[0].GetProperty("id").GetInt32()}:{writers[0].GetProperty("name").GetString()}");
    }
    return people;
}

// The added-history from the published data in git: the first commit with a
// title (or season) dates it. A commit after a code change (or the first
// one, or the first with seasons) is an algorithm change: what it brought
// is not news ("base"), except fresh releases, dated by their release.
static Dictionary<string, string> RebuildAddedHistory(string root)
{
    string Git(string arguments)
    {
        var info = new System.Diagnostics.ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            StandardOutputEncoding = System.Text.Encoding.UTF8
        };
        using var process = System.Diagnostics.Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output : string.Empty;
    }

    var history = new Dictionary<string, string>();
    var codeChanged = false;
    var firstData = true;
    var seasonsSeen = false;
    var commits = Git("log --reverse --format=@%H|%ad --date=short --name-only").Split('@', StringSplitOptions.RemoveEmptyEntries);
    foreach (var block in commits)
    {
        var lines = block.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var head = lines[0].Split('|');
        var (hash, date) = (head[0], DateTime.Parse(head[1], System.Globalization.CultureInfo.InvariantCulture));
        var files = lines.Skip(1).ToList();
        if (files.Contains("Program.cs")) codeChanged = true;
        if (!files.Any(f => f is "docs/data/movies-slim.json" or "docs/data/series-slim.json")) continue;

        var algorithmic = codeChanged || firstData;
        codeChanged = false;
        firstData = false;
        var withSeasons = false;
        foreach (var (file, prefix) in new[] { ("movies-slim.json", "m"), ("series-slim.json", "s") })
        {
            var json = Git($"show {hash}:docs/data/{file}");
            if (json.Length == 0) continue;
            using var doc = JsonDocument.Parse(json);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var id = item.GetProperty("imdbId").GetString()!;
                string? Text(string name) => item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                string Dated(string? sinceText) =>
                    DateTime.TryParse(sinceText, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var since) &&
                    since <= date && since > date.AddDays(-NewsDays)
                        ? since.ToString("yyyy-MM-dd")
                        : "base";
                history.TryAdd($"{prefix}:{id}", algorithmic ? Dated(Text("releaseDate")) : date.ToString("yyyy-MM-dd"));
                if (prefix == "s" && Text("seasonDate") != null && item.TryGetProperty("season", out var season) && season.ValueKind == JsonValueKind.Number && season.GetInt32() > 1)
                {
                    withSeasons = true;
                    history.TryAdd($"s:{id}:S{season.GetInt32()}",
                        algorithmic || !seasonsSeen ? Dated(Text("seasonDate")) : date.ToString("yyyy-MM-dd"));
                }
            }
        }
        seasonsSeen |= withSeasons;
    }
    Console.WriteLine($"  история добавлений восстановлена из git: {history.Count} записей");
    return history;
}

// The first theatrical and the first digital release of a movie, in any country.
static async Task<CinemaEntry> FetchCinemaAsync(HttpClient client, int tmdbId)
{
    using var doc = JsonDocument.Parse(await client.GetStringAsync(
        $"https://api.themoviedb.org/3/movie/{tmdbId}?api_key={TmdbKey}&append_to_response=release_dates,external_ids"));
    var root = doc.RootElement;
    var entry = new CinemaEntry
    {
        ImdbId = root.GetProperty("external_ids").TryGetProperty("imdb_id", out var imdb) && imdb.ValueKind == JsonValueKind.String
            ? imdb.GetString()
            : null,
        Title = root.TryGetProperty("title", out var title) ? title.GetString() : null,
        CheckedAt = DateTime.UtcNow
    };
    foreach (var country in root.GetProperty("release_dates").GetProperty("results").EnumerateArray())
    {
        foreach (var release in country.GetProperty("release_dates").EnumerateArray())
        {
            if (!DateTime.TryParse(release.GetProperty("release_date").GetString(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal, out var date))
            {
                continue;
            }
            date = date.Date;
            switch (release.GetProperty("type").GetInt32())
            {
                case 2 or 3:
                    if (entry.TheatricalDate is not { } t || date < t) entry.TheatricalDate = date;
                    break;
                case 4:
                    if (entry.DigitalDate is not { } d || date < d) entry.DigitalDate = date;
                    break;
            }
        }
    }
    return entry;
}

// Age ratings from TMDB for the countries whose systems say "for children".
static async Task<List<string>> FetchCertificationsAsync(HttpClient client, TitleRow row, int tmdbId)
{
    var result = new List<string>();
    var wanted = new HashSet<string> { "US", "RU", "DE", "GB" };
    if (row.Kind == "movie")
    {
        using var doc = JsonDocument.Parse(await client.GetStringAsync(
            $"https://api.themoviedb.org/3/movie/{tmdbId}/release_dates?api_key={TmdbKey}"));
        foreach (var country in doc.RootElement.GetProperty("results").EnumerateArray())
        {
            var code = country.GetProperty("iso_3166_1").GetString() ?? "";
            if (!wanted.Contains(code)) continue;
            foreach (var release in country.GetProperty("release_dates").EnumerateArray())
            {
                var cert = release.GetProperty("certification").GetString();
                if (!string.IsNullOrWhiteSpace(cert)) result.Add($"{code}:{cert.Trim()}");
            }
        }
    }
    else
    {
        using var doc = JsonDocument.Parse(await client.GetStringAsync(
            $"https://api.themoviedb.org/3/tv/{tmdbId}/content_ratings?api_key={TmdbKey}"));
        foreach (var country in doc.RootElement.GetProperty("results").EnumerateArray())
        {
            var code = country.GetProperty("iso_3166_1").GetString() ?? "";
            var rating = country.GetProperty("rating").GetString();
            if (wanted.Contains(code) && !string.IsNullOrWhiteSpace(rating)) result.Add($"{code}:{rating.Trim()}");
        }
    }
    return result.Distinct().ToList();
}

// Children's titles: an age rating that says so; PG only together with a
// family/animation genre (old PG films include Jaws); without any rating a
// family genre with nothing dark in it. Animation alone is not enough —
// plenty of anime is for adults.
static bool IsForKids(TitleRow row, List<string>? certs)
{
    var dark = row.Genres.Any(g => g is "Horror" or "Crime" or "War" or "Thriller");
    var family = row.Genres.Contains("Family");
    var familyish = family || row.Genres.Contains("Animation");
    // A mild rating alone means "safe", not "for children": old dramas and
    // westerns are rated G on re-release, car shows TV-G. Without a family
    // or animation genre it needs a light genre and nothing grown-up.
    var light = row.Genres.Any(g => g is "Adventure" or "Fantasy" or "Comedy" or "Musical");
    var grownUp = row.Genres.Any(g => g is "Drama" or "Biography" or "History" or "Western" or "Documentary"
        or "Romance" or "Talk-Show" or "Reality-TV" or "News" or "Game-Show" or "Sport");
    if (certs is { Count: > 0 })
    {
        if (certs.Any(c => c is "US:G" or "US:TV-Y" or "US:TV-Y7" or "US:TV-G" or "RU:0+" or "RU:6+" or "DE:0" or "GB:U"))
        {
            return !dark && (familyish || (light && !grownUp));
        }
        if (certs.Any(c => c is "US:PG" or "DE:6" or "GB:PG"))
        {
            return familyish && !dark;
        }
        // Rated, but only for teens or adults.
        if (certs.Any(c => c.StartsWith("US:") || c.StartsWith("RU:") || c.StartsWith("DE:") || c.StartsWith("GB:")))
        {
            return false;
        }
    }
    return family && !dark;
}

// Genres alone could still make a kids title (before the age rating is known).
static bool MaybeForKids(TitleRow row)
{
    var g = row.Genres;
    if (g.Any(x => x is "Horror" or "Crime" or "War" or "Thriller")) return false;
    var light = g.Any(x => x is "Adventure" or "Fantasy" or "Comedy" or "Musical");
    var grownUp = g.Any(x => x is "Drama" or "Biography" or "History" or "Western" or "Documentary"
        or "Romance" or "Talk-Show" or "Reality-TV" or "News" or "Game-Show" or "Sport");
    return g.Contains("Family") || g.Contains("Animation") || (light && !grownUp);
}

static string? FirstNonEmpty(string? first, string? second) =>
    !string.IsNullOrWhiteSpace(first) ? first : (string.IsNullOrWhiteSpace(second) ? null : second);

/// <summary>A Russian title from the Kinopoisk API, as cached.</summary>
internal sealed record KpTitle(int Id, int Year, string TitleRu, string? TitleEn, string TitleOriginal,
    double Rating, int Votes, string? ImdbId, string? ReleaseDate, string? Description, string? Poster, string[]? Genres = null,
    int? EndYear = null, bool? OnAir = null)
{
    // Kinopoisk's genres as IMDb names them (the app's tops' settings weigh them).
    private static readonly Dictionary<string, string> ImdbGenre = new()
    {
        ["драма"] = "Drama", ["комедия"] = "Comedy", ["боевик"] = "Action", ["приключения"] = "Adventure",
        ["криминал"] = "Crime", ["мелодрама"] = "Romance", ["триллер"] = "Thriller", ["детектив"] = "Mystery",
        ["ужасы"] = "Horror", ["фантастика"] = "Sci-Fi", ["фэнтези"] = "Fantasy", ["биография"] = "Biography",
        ["военный"] = "War", ["семейный"] = "Family", ["детский"] = "Family", ["мультфильм"] = "Animation",
        ["аниме"] = "Animation", ["история"] = "History", ["мюзикл"] = "Musical", ["музыка"] = "Music",
        ["вестерн"] = "Western", ["документальный"] = "Documentary", ["спорт"] = "Sport", ["фильм-нуар"] = "Film-Noir"
    };

    public static KpTitle? From(JsonElement m)
    {
        static string? Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;
        static double Num(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
                ? v.GetDouble() : 0;
        static JsonElement Obj(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) ? v : default;

        var name = Str(m, "name");
        var year = (int)Num(m, "year");
        if (string.IsNullOrWhiteSpace(name) || year == 0)
        {
            return null;
        }

        var premiere = Obj(m, "premiere");
        // Series of the streaming services often have only the digital premiere.
        var date = Str(premiere, "russia") ?? Str(premiere, "world") ?? Str(premiere, "digital");
        var imdb = Str(Obj(m, "externalId"), "imdb");
        var description = Str(m, "description");
        if (string.IsNullOrWhiteSpace(description))
        {
            description = Str(m, "shortDescription");
        }

        // A series' years: the end, or none while it is on air.
        int? endYear = null;
        bool? onAir = null;
        if (m.TryGetProperty("releaseYears", out var years) && years.ValueKind == JsonValueKind.Array && years.GetArrayLength() > 0)
        {
            var run = years[0];
            var end = (int)Num(run, "end");
            endYear = end > 0 ? end : null;
            onAir = end == 0 && Num(run, "start") > 0;
        }

        return new KpTitle(
            (int)Num(m, "id"), year, name,
            Str(m, "enName"),
            Str(m, "alternativeName") is { Length: > 0 } alt ? alt : Str(m, "enName") ?? name,
            Num(Obj(m, "rating"), "kp"), (int)Num(Obj(m, "votes"), "kp"),
            imdb is { Length: > 2 } && imdb.StartsWith("tt") ? imdb : null,
            date is { Length: >= 10 } ? date[..10] : null,
            description?.Trim(),
            Str(Obj(m, "poster"), "previewUrl"),
            m.TryGetProperty("genres", out var genres) && genres.ValueKind == JsonValueKind.Array
                ? genres.EnumerateArray().Select(g => ImdbGenre.GetValueOrDefault(Str(g, "name") ?? string.Empty)).OfType<string>().Distinct().ToArray()
                : null,
            endYear, onAir);
    }
}

internal sealed record WikiGenres(string Genres, DateTime At);

// Wikidata's genre labels ("fantasy television series", "science fiction
// film") in IMDb's names — those the app's cards name (MainGenre).
internal static class WikiGenre
{
    public static List<string> ToImdb(IEnumerable<string> labels)
    {
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var label in labels)
        {
            if (label.Contains("science fiction") || label.Contains("sci-fi") || label.Contains("cyberpunk") || label.Contains("space opera"))
                result.Add("Sci-Fi");
            if (label.Contains("fantasy"))
                result.Add("Fantasy");
            if (label.Contains("mystery") || label.Contains("detective") || label.Contains("whodunit"))
                result.Add("Mystery");
            if (label.Contains("action"))
                result.Add("Action");
            if (label.Contains("comedy") || label.Contains("sitcom"))
                result.Add("Comedy");
            if (label.Contains("documentary"))
                result.Add("Documentary");
        }
        return result.ToList();
    }
}

internal sealed record TitleRow(string ImdbId, string Kind, int Year, string Title, string OriginalTitle, double Rating, int Votes, string[] Genres);

internal sealed class TmdbEntry
{
    public int? TmdbId { get; set; }
    public string? PosterPath { get; set; }
    public string? TitleEn { get; set; }
    public string? TitleRu { get; set; }
    public string? OverviewEn { get; set; }
    public string? OverviewRu { get; set; }
    // "YYYY-MM-DD"; NoReleaseDate marks titles whose TMDB entry has none,
    // so the date pass doesn't retry them every run.
    public string? ReleaseDate { get; set; }
    public bool NoReleaseDate { get; set; }
    public bool NotFound { get; set; }
    // Age ratings as "US:PG", "RU:6+", "DE:0"…; null = not fetched yet.
    public List<string>? Certifications { get; set; }
    // Directors, writers, creators: "d:id:name" (FetchPeopleAsync); null = not fetched.
    public List<string>? People { get; set; }
    // Creator candidates: "role:id:popularity:name" (FetchCrewAsync); null = not fetched.
    public List<string>? Crew { get; set; }
    // Series: the latest season on air (FetchSeasonsAsync).
    public DateTime? SeasonsCheckedAt { get; set; }
    public string? TvStatus { get; set; }
    public string? LastAirDate { get; set; }
    public int? Season { get; set; }
    public string? SeasonDate { get; set; }
    public int? EpisodesAired { get; set; }
    public int? EpisodesTotal { get; set; }
}

internal sealed class PersonEntry
{
    public string? NameRu { get; set; }
    public DateTime CheckedAt { get; set; }
    public List<PersonWork> Works { get; set; } = new();

    // The department whose works name a person in that role.
    public static string Department(char role) => role switch
    {
        'd' => "Directing",
        'w' => "Writing",
        _ => "Creator"
    };
}

internal sealed class PersonWork
{
    public string Department { get; set; } = string.Empty;
    public string Media { get; set; } = string.Empty;
    public int TmdbId { get; set; }
    public int Votes { get; set; }
    public string TitleRu { get; set; } = string.Empty;
    public string? TitleOriginal { get; set; }
}

internal sealed class CinemaEntry
{
    public string? ImdbId { get; set; }
    public string? Title { get; set; }
    public DateTime? TheatricalDate { get; set; }
    public DateTime? DigitalDate { get; set; }
    public DateTime CheckedAt { get; set; }
}

internal sealed class FindResponse
{
    [JsonPropertyName("movie_results")] public List<DetailsResponse>? MovieResult { get; set; }
    [JsonPropertyName("tv_results")] public List<DetailsResponse>? TvResult { get; set; }
}

internal sealed class DetailsResponse
{
    public int Id { get; set; }
    public string? Title { get; set; }
    public string? Name { get; set; }
    public string? Overview { get; set; }
    [JsonPropertyName("release_date")] public string? ReleaseDate { get; set; }
    [JsonPropertyName("first_air_date")] public string? FirstAirDate { get; set; }
    [JsonPropertyName("poster_path")] public string? PosterPath { get; set; }
}

internal static class DictExtensions
{
    public static TValue GetOrAdd<TKey, TValue>(this Dictionary<TKey, TValue> dict, TKey key, Func<TValue> create)
        where TKey : notnull
    {
        if (dict.TryGetValue(key, out var value)) return value;
        value = create();
        dict[key] = value;
        return value;
    }
}

sealed class BookWork
{
    public List<string> Authors { get; set; } = new();
    public string? Ru { get; set; }
    public string? En { get; set; }
    public int Year { get; set; }
    public int Fame { get; set; }
    public string? Ol { get; set; }
    public string? WikiRu { get; set; }
    public string? WikiEn { get; set; }
    // A date before our era: no year shown (and none from Open Library).
    public bool Ancient { get; set; }

    // The earliest date ("1874-01-01T00:00:00Z"); a typo past this year is left out.
    public void AddDate(string? date)
    {
        if (date == null)
        {
            return;
        }
        if (date.StartsWith('-'))
        {
            Ancient = true;
            return;
        }
        if (date.Length >= 4 && int.TryParse(date[..4], out var year) && year > 0 && year <= DateTime.UtcNow.Year && (Year == 0 || year < Year))
        {
            Year = year;
        }
    }
}

sealed record BookName(string? Ru, string? En, int Died = 0);

sealed record BooksWiki(DateTime At, Dictionary<string, List<string>> Films, Dictionary<string, BookWork> Works, Dictionary<string, BookName> Authors,
    List<string>? Top = null, bool Years = false, bool Deaths = false);

sealed record OlWork(double Rating, int Ratings, long Cover, int Want, DateTime At, int? Year = null);

sealed record WikiPicture(string File, DateTime At);

sealed record HcRating(int Book, double Rating, int Ratings, int Users, DateTime At);
sealed record RuAuthor(int Id, string Name);

sealed record RuBook(int Id, string Title, int Year, List<RuAuthor> Authors, double LiveLibRating, int LiveLibRatings, string Cover, bool SelfPublished, DateTime At, string? Released = null,
    bool? YearWritten = null, int? Earliest = null, string? Genre = null);

sealed record HcBook(int Id, string Title, double Rating, int Ratings, int Users, List<RuAuthor> Authors, string Image, string Description, string? Released = null);

sealed record HcYear(List<HcBook> Books, DateTime At);

sealed record HcWiki(string? Id, string? Ru, DateTime At);

// The published data's guard: what each file held before the run, and a
// check that the new files are not empty or much shorter.
static class PublishGuard
{
    // Files that change a lot by nature (the half year's news, the cinemas).
    private static readonly Dictionary<string, double> Allowed = new()
    {
        ["news.json"] = 0.4,
        ["cinema.json"] = 0.4,
        ["online.json"] = 0.4
    };

    private const double DefaultAllowed = 0.75;

    public static Dictionary<string, int> Snapshot(string dataDir, string keepDir)
    {
        Directory.CreateDirectory(keepDir);
        var counts = new Dictionary<string, int>();
        foreach (var file in Directory.GetFiles(dataDir, "*.json"))
        {
            var name = Path.GetFileName(file);
            if (name == "meta.json" || Count(file) is not { } count)
            {
                continue;
            }
            File.Copy(file, Path.Combine(keepDir, name), overwrite: true);
            counts[name] = count;
        }
        return counts;
    }

    public static void Check(string dataDir, string keepDir, Dictionary<string, int> before)
    {
        foreach (var (name, old) in before)
        {
            var file = Path.Combine(dataDir, name);
            var now = File.Exists(file) ? Count(file) : null;
            var floor = (int)Math.Floor(old * Allowed.GetValueOrDefault(name, DefaultAllowed));
            if (now is { } count && (count >= floor || old < 20))
            {
                continue;
            }
            File.Copy(Path.Combine(keepDir, name), file, overwrite: true);
            Console.WriteLine($"  ! {name}: {(now?.ToString() ?? "не читается")} записей вместо {old} — оставлен прежний файл");
        }
    }

    // The entries of a data file: a list's items, else its parts' (the books' books).
    private static int? Count(string file)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                return root.GetArrayLength();
            }
            if (root.TryGetProperty("books", out var books) && books.ValueKind == JsonValueKind.Object)
            {
                return books.EnumerateObject().Count();
            }
            return root.EnumerateObject().Sum(part => part.Value.ValueKind switch
            {
                JsonValueKind.Array => part.Value.GetArrayLength(),
                JsonValueKind.Object => part.Value.EnumerateObject().Count(),
                _ => 1
            });
        }
        catch
        {
            return null;
        }
    }

    public static string Fingerprint(string file) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))[..16].ToLowerInvariant();
}

sealed record HcGenres(string Letters, DateTime At);

// The books' genres as the app's top settings show them (rays of a wind
// rose), one letter each: f fantasy, s science fiction, a adventure,
// m mystery & thriller, h horror, r romance, y children & young adult,
// c classics, p literary fiction, t historical, v poetry & drama,
// n non-fiction. At most three, the strongest first.
static class BookGenres
{
    private static readonly (char Letter, string[] Words)[] Tags =
    {
        ('s', new[] { "science fiction", "dystopia", "space", "cyberpunk", "sci-fi" }),
        ('f', new[] { "fantasy" }),
        ('a', new[] { "adventure", "action" }),
        ('m', new[] { "mystery", "thriller", "crime", "suspense", "detective", "murder", "espionage", "police", "noir" }),
        ('h', new[] { "horror", "gothic", "paranormal" }),
        ('r', new[] { "romance" }),
        ('y', new[] { "young adult", "juvenile", "children", "middle grade", "kids" }),
        ('c', new[] { "classic" }),
        ('t', new[] { "historical", "war" }),
        ('v', new[] { "poetry", "drama", "plays" }),
        ('n', new[] { "history", "biography", "autobiography", "memoir", "philosophy", "psychology", "politic", "business", "economics",
                      "self-help", "religion", "social science", "non-fiction", "nonfiction", "travel", "essays", "criticism", "science" }),
        ('p', new[] { "literary", "literature", "contemporary", "short stories", "humor", "satire", "coming of age", "magical realism", "fiction in english",
                      "american fiction", "english fiction" })
    };

    private static readonly (char Letter, string[] Words)[] LitresNames =
    {
        ('f', new[] { "фэнтези" }),
        ('s', new[] { "фантастик", "антиутопи" }),
        ('m', new[] { "детектив", "триллер", "криминал" }),
        ('h', new[] { "ужас", "хоррор", "мистик" }),
        ('r', new[] { "любовн", "романтич" }),
        ('y', new[] { "детск", "подростк", "для детей", "young adult" }),
        ('a', new[] { "приключен", "боевик" }),
        ('c', new[] { "классик", "школьной литератур" }),
        ('t', new[] { "историческ" }),
        ('v', new[] { "поэзи", "стих", "драматург", "пьес" }),
        ('n', new[] { "биограф", "мемуар", "публицист", "научн", "психолог", "бизнес", "философ", "документальн", "нон-фикшн", "история" }),
        ('p', new[] { "проза", "современная русская литература", "современная зарубежная литература" })
    };

    // Each tag its letters (science fiction & fantasy: both), the
    // strongest tag's first; a general «Fiction» says nothing.
    public static string FromTags(IEnumerable<string> tags) => Letters(tags, Tags);

    public static string FromLitres(IEnumerable<string> names) => Letters(names, LitresNames);

    // LitRes's sections the Russian books are taken from.
    public static string FromSection(int section) => section switch
    {
        5210 => "p",
        5297 or 5302 => "c",
        5229 => "f",
        10815 or 201703 => "v",
        _ => string.Empty
    };

    private static string Letters(IEnumerable<string> names, (char Letter, string[] Words)[] table)
    {
        var letters = new List<char>();
        foreach (var name in names.Select(n => n.Trim().ToLowerInvariant()))
        {
            foreach (var (letter, words) in table)
            {
                // «Science» is non-fiction, «science fiction» is not.
                if (words.Any(name.Contains) && !(letter == 'n' && name.Contains("fiction")) && !letters.Contains(letter))
                {
                    letters.Add(letter);
                }
            }
        }
        return new string(letters.Take(3).ToArray());
    }
}

sealed record RuText(string? Title, string? Author, string? Description, int? LitresId, DateTime At);
