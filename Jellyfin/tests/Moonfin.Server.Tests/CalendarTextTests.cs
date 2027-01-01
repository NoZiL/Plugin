using System.Text;
using System.Text.Json.Nodes;
using Moonfin.Server.Services;
using Xunit;

namespace Moonfin.Server.Tests;

public sealed class CalendarTextTests
{
    private const string Episodes = """
        [
          {"title":"The Sorting Hat","overview":"After a visit","seasonNumber":1,"episodeNumber":2,"moonfinItemId":"s1","moonfinEpisodeId":"e2","moonfinLibraryIds":["tv"],
           "series":{"title":"Harry Potter","overview":"Series text","year":2026,"tvdbId":100,"tmdbId":0}},
          {"title":"TBA","seasonNumber":1,"episodeNumber":3,"moonfinItemId":"s1","moonfinEpisodeId":null,"moonfinLibraryIds":["tv"],
           "series":{"title":"Harry Potter","overview":"Series text","year":2026,"tvdbId":100,"tmdbId":0}}
        ]
        """;

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static async Task<JsonArray> Localize(
        string body,
        bool isSonarr,
        Func<CalendarTitle, Task<MetadataTranslation?>> title,
        Func<CalendarEpisode, Task<MetadataTranslation?>>? episode = null,
        TimeSpan? wait = null)
    {
        var answer = await CalendarText.LocalizeAsync(Encoding.UTF8.GetBytes(body), isSonarr, title, episode ?? (_ => None()), wait ?? Wait);
        return (JsonArray)JsonNode.Parse(answer)!;
    }

    private static Task<MetadataTranslation?> None() => Task.FromResult<MetadataTranslation?>(null);

    private static Task<MetadataTranslation?> Found(string? name, string? overview) =>
        Task.FromResult<MetadataTranslation?>(new MetadataTranslation(name, overview));

    private static string? Str(JsonNode? node) => node?.GetValue<string>();

    [Fact]
    public async Task EpisodesGetTheirTextAndTheSeriesIsAskedOnce()
    {
        var asked = new List<CalendarTitle>();
        var answer = await Localize(
            Episodes,
            true,
            title =>
            {
                asked.Add(title);
                return Found("Harry Potter (fr)", "Résumé de la série");
            },
            episode => episode.Number == 2 ? Found("Le Choixpeau magique", "Après une visite") : None());

        var series = Assert.Single(asked);
        Assert.Equal(("s1", "tv", "100", (string?)null), (series.ItemId, series.LibraryId, series.Tvdb, series.Tmdb));
        Assert.Equal("Le Choixpeau magique", Str(answer[0]!["title"]));
        Assert.Equal("Après une visite", Str(answer[0]!["overview"]));
        Assert.Equal("TBA", Str(answer[1]!["title"]));
        Assert.All(answer, e => Assert.Equal("Harry Potter (fr)", Str(e!["series"]!["title"])));
        Assert.All(answer, e => Assert.Equal("Résumé de la série", Str(e!["series"]!["overview"])));
    }

    [Fact]
    public async Task AMissingFieldKeepsTheArrsText()
    {
        var answer = await Localize(Episodes, true, _ => None(), e => e.Number == 2 ? Found("Le Choixpeau magique", null) : None());

        Assert.Equal("After a visit", Str(answer[0]!["overview"]));
        Assert.Equal("Harry Potter", Str(answer[0]!["series"]!["title"]));
    }

    [Fact]
    public async Task AMovieGetsItsTitleAndOverview()
    {
        const string Movie = """[{"title":"Don't Look Now","overview":"English","year":1966,"tmdbId":8290,"moonfinLibraryIds":["movies"]}]""";

        var answer = await Localize(Movie, false, _ => Found("La Grande Vadrouille", "Français"));

        Assert.Equal("La Grande Vadrouille", Str(answer[0]!["title"]));
        Assert.Equal("Français", Str(answer[0]!["overview"]));
    }

    [Fact]
    public async Task ASlowLookupLeavesItsTitleAndKeepsTheOthers()
    {
        var never = new TaskCompletionSource<MetadataTranslation?>();

        var answer = await Localize(
            Episodes, true, _ => never.Task, e => e.Number == 2 ? Found("Le Choixpeau magique", null) : never.Task, TimeSpan.FromMilliseconds(50));

        Assert.Equal("Le Choixpeau magique", Str(answer[0]!["title"]));
        Assert.Equal("Harry Potter", Str(answer[0]!["series"]!["title"]));
        Assert.Equal("TBA", Str(answer[1]!["title"]));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"message\":\"Unauthorized\"}")]
    [InlineData("not json")]
    public async Task AnythingButACalendarIsPassedOn(string text)
    {
        var body = Encoding.UTF8.GetBytes(text);

        Assert.Same(body, await CalendarText.LocalizeAsync(body, true, _ => None(), _ => None(), Wait));
    }

    [Theory]
    [InlineData("Le Choixpeau magique", "The Sorting Hat", 2, true)]
    [InlineData("Épisode 7", "The Country House", 7, false)]
    [InlineData("Épisode 7", "TBA", 7, false)]
    [InlineData("Episode 7", null, 7, false)]
    [InlineData("第7話", "TBA", 7, false)]
    [InlineData("7. Bölüm", "TBA", 7, false)]
    [InlineData("Chapitre 7", "Chapter 7", 7, true)]
    [InlineData("Vol 93", "Flight 93", 2, true)]
    public void ATitleThatOnlyNumbersTheEpisodeIsNoTitle(string title, string? arrTitle, int number, bool accepted) =>
        Assert.Equal(accepted, CalendarText.AcceptsTitle(title, arrTitle, number));
}
