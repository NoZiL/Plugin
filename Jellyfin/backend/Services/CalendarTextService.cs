using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Moonfin.Server.Services;

/// <summary>
/// Puts the titles and overviews of a Sonarr or Radarr calendar in the viewer's language, or the
/// library's when they chose none: the arrs answer in English. What is on the server shows the
/// server's text, and the rest is asked from the library's metadata providers. The arr's text
/// stays where neither has any.
/// </summary>
public sealed class CalendarTextService
{
    // Under the app's own timeout. Lookups past this go on and fill the cache for the next answer.
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(6);

    private readonly ILibraryManager _libraryManager;
    private readonly MetadataTranslationService _translations;
    private readonly ILogger<CalendarTextService> _logger;

    public CalendarTextService(ILibraryManager libraryManager, MetadataTranslationService translations, ILogger<CalendarTextService> logger)
    {
        _libraryManager = libraryManager;
        _translations = translations;
        _logger = logger;
    }

    /// <summary>
    /// <paramref name="body"/>, an annotated calendar, with its text in <paramref name="language"/>.
    /// Anything that isn't a language code counts as none chosen.
    /// </summary>
    public Task<byte[]> LocalizeAsync(byte[] body, bool isSonarr, string? language)
    {
        var wanted = MetadataLanguage.Parse(language);
        return CalendarText.LocalizeAsync(
            body,
            isSonarr,
            title => SafeAsync(() => TitleAsync(title, isSonarr, wanted)),
            episode => SafeAsync(() => EpisodeAsync(episode, wanted)),
            MaxWait);
    }

    private async Task<MetadataTranslation?> SafeAsync(Func<Task<MetadataTranslation?>> lookup)
    {
        try
        {
            return await lookup().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Calendar text lookup failed");
            return null;
        }
    }

    private Task<MetadataTranslation?> TitleAsync(CalendarTitle title, bool isSeries, (string Language, string? Country)? wanted)
    {
        if (Item(title.ItemId) is { } item)
        {
            return ServerTextAsync(item, wanted);
        }

        if (Library(title) is not { } library || Target(library, wanted) is not { } target || HasArrText(isSeries, target.Language))
        {
            return Task.FromResult<MetadataTranslation?>(null);
        }

        var ids = title.ProviderIds();
        var key = $"{library.Id:N}:{title.Key}";
        return isSeries
            ? _translations.GetMissingTextAsync(
                key, new Series { Name = title.Name }, library, new SeriesInfo { Name = title.Name, Year = title.Year, ProviderIds = ids }, target.Language, target.Country, _ => true)
            : _translations.GetMissingTextAsync(
                key, new Movie { Name = title.Name }, library, new MovieInfo { Name = title.Name, Year = title.Year, ProviderIds = ids }, target.Language, target.Country, _ => true);
    }

    private async Task<MetadataTranslation?> EpisodeAsync(CalendarEpisode episode, (string Language, string? Country)? wanted)
    {
        MetadataTranslation? onServer = null;
        // A file holding several episodes has one title for all of them.
        if (Item(episode.ItemId) is Episode { IndexNumberEnd: null } item)
        {
            onServer = await ServerTextAsync(item, wanted).ConfigureAwait(false);
            if (onServer?.Name is { } name && !CalendarText.AcceptsTitle(name, episode.Name, episode.Number))
            {
                // Added before its title was known, and not refreshed since.
                onServer = onServer with { Name = null };
            }

            if (onServer is { Name: not null, Overview: not null })
            {
                return onServer;
            }
        }

        var series = Item(episode.Series.ItemId) as Series;
        if ((series ?? Library(episode.Series)) is not { } library
            || Target(library, wanted) is not { } target
            || HasArrText(true, target.Language))
        {
            return onServer;
        }

        var info = new EpisodeInfo
        {
            Name = episode.Name,
            ParentIndexNumber = episode.Season,
            IndexNumber = episode.Number,
            SeriesProviderIds = series == null ? episode.Series.ProviderIds() : new Dictionary<string, string>(series.ProviderIds, StringComparer.OrdinalIgnoreCase),
            SeriesDisplayOrder = series?.DisplayOrder ?? string.Empty
        };
        var found = await _translations.GetMissingTextAsync(
            $"{library.Id:N}:{episode.Key}",
            new Episode { Name = episode.Name },
            library,
            info,
            target.Language,
            target.Country,
            title => CalendarText.AcceptsTitle(title, episode.Name, episode.Number)).ConfigureAwait(false);
        return new MetadataTranslation(onServer?.Name ?? found?.Name, onServer?.Overview ?? found?.Overview);
    }

    /// <summary>
    /// What the rest of the app shows for <paramref name="item"/>: its translation, else the
    /// server's text. Sonarr and Radarr's own text is used for an English the server lacks.
    /// </summary>
    private async Task<MetadataTranslation?> ServerTextAsync(BaseItem item, (string Language, string? Country)? wanted)
    {
        var server = new MetadataTranslation(Clean(item.Name), Clean(item.Overview));
        if (wanted is not { } target
            || MetadataLanguage.IsLibraryLanguage(target.Language, item.GetPreferredMetadataLanguage(), item.GetPreferredMetadataCountryCode()))
        {
            return server;
        }

        var translated = await _translations.GetTextAsync(item, target.Language, target.Country, CancellationToken.None).ConfigureAwait(false);
        return MetadataLanguage.Primary(target.Language) == "en"
            ? translated
            : new MetadataTranslation(translated?.Name ?? server.Name, translated?.Overview ?? server.Overview);
    }

    // Sonarr only has English. Radarr can be set to another language, so it isn't trusted to.
    private static bool HasArrText(bool isSonarr, string language) => isSonarr && MetadataLanguage.Primary(language) == "en";

    private static (string Language, string? Country)? Target(BaseItem library, (string Language, string? Country)? wanted)
    {
        if (wanted != null)
        {
            return wanted;
        }

        return MetadataLanguage.Parse(library.GetPreferredMetadataLanguage()) is { } own
            ? (own.Language, own.Country ?? library.GetPreferredMetadataCountryCode())
            : null;
    }

    private BaseItem? Item(string? id) =>
        Guid.TryParse(id, out var guid) && guid != Guid.Empty ? _libraryManager.GetItemById(guid) : null;

    private BaseItem? Library(CalendarTitle title) => Item(title.LibraryId);

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>A series or movie on an annotated calendar.</summary>
internal sealed record CalendarTitle(string? ItemId, string? LibraryId, string? Name, int? Year, string? Tvdb, string? Tmdb, string? Imdb)
{
    public string Key => $"{Tvdb}|{Tmdb}|{Imdb}";

    public Dictionary<string, string> ProviderIds()
    {
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Tvdb != null) ids[MetadataProvider.Tvdb.ToString()] = Tvdb;
        if (Tmdb != null) ids[MetadataProvider.Tmdb.ToString()] = Tmdb;
        if (Imdb != null) ids[MetadataProvider.Imdb.ToString()] = Imdb;
        return ids;
    }
}

/// <summary>An episode on an annotated calendar.</summary>
internal sealed record CalendarEpisode(CalendarTitle Series, string? ItemId, string? Name, int Season, int Number)
{
    public string Key => $"{Series.Key}:{Season}x{Number}";
}

/// <summary>Reads the titles off an annotated calendar and writes their text back.</summary>
internal static partial class CalendarText
{
    public static async Task<byte[]> LocalizeAsync(
        byte[] body,
        bool isSonarr,
        Func<CalendarTitle, Task<MetadataTranslation?>> titleText,
        Func<CalendarEpisode, Task<MetadataTranslation?>> episodeText,
        TimeSpan maxWait)
    {
        JsonArray? array;
        try
        {
            array = JsonNode.Parse(body) as JsonArray;
        }
        catch (JsonException)
        {
            return body;
        }

        if (array == null || array.Count == 0)
        {
            return body;
        }

        // A series is looked up once, however many of its episodes are listed.
        var titles = new Dictionary<CalendarTitle, Task<MetadataTranslation?>>();
        var pending = new List<(JsonObject Target, bool WithOverview, Task<MetadataTranslation?> Text)>();
        foreach (var element in array.OfType<JsonObject>())
        {
            var source = isSonarr ? element["series"] as JsonObject : element;
            if (source == null)
            {
                continue;
            }

            var title = TitleOf(element, source, isSonarr);
            if (!titles.TryGetValue(title, out var text))
            {
                titles[title] = text = titleText(title);
            }

            pending.Add((source, !isSonarr, text));
            if (isSonarr && Number(element["seasonNumber"]) is { } season && Number(element["episodeNumber"]) is { } number)
            {
                var episode = new CalendarEpisode(title, Text(element["moonfinEpisodeId"]), Text(element["title"]), season, number);
                pending.Add((element, true, episodeText(episode)));
            }
        }

        var all = Task.WhenAll(pending.Select(p => p.Text));
        await Task.WhenAny(all, Task.Delay(maxWait)).ConfigureAwait(false);

        foreach (var (target, withOverview, text) in pending)
        {
            if (!text.IsCompletedSuccessfully || text.Result is not { } found)
            {
                continue;
            }

            if (found.Name != null)
            {
                target["title"] = found.Name;
            }

            if (withOverview && found.Overview != null)
            {
                target["overview"] = found.Overview;
            }
        }

        return Encoding.UTF8.GetBytes(array.ToJsonString());
    }

    /// <summary>
    /// False for a title that only numbers the episode ("Épisode 7", "第7話"), unless the arr's
    /// title does no better: then it is at least in the right language ("Chapter 7").
    /// </summary>
    public static bool AcceptsTitle(string title, string? arrTitle, int number) =>
        !IsNumberOnly(title, number) || (arrTitle != null && IsNumberOnly(arrTitle, number));

    private static bool IsNumberOnly(string title, int number) =>
        NumberOnlyTitle().Match(title.Trim()) is { Success: true } match
        && int.TryParse(match.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var found)
        && found == number;

    // One word at most on either side of the number.
    [GeneratedRegex(@"^[\p{L}\p{M}]*[\s.#-]*(?<number>[0-9]{1,5})[\s.]*[\p{L}\p{M}]*$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberOnlyTitle();

    private static CalendarTitle TitleOf(JsonObject element, JsonObject source, bool isSonarr) => new(
        Text(element["moonfinItemId"]),
        (element["moonfinLibraryIds"] as JsonArray)?.Select(Text).FirstOrDefault(id => id != null),
        Text(source["title"]),
        Number(source["year"]) is > 0 and var year ? year : null,
        isSonarr ? Id(source["tvdbId"]) : null,
        Id(source["tmdbId"]),
        Id(source["imdbId"]));

    // Sonarr and Radarr send 0 for an id they don't have.
    private static string? Id(JsonNode? node) => Text(node) is { } id && id != "0" ? id : null;

    private static string? Text(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<string>(out var text))
        {
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }

        return value.TryGetValue<long>(out var number) ? number.ToString(CultureInfo.InvariantCulture) : null;
    }

    private static int? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
}
