using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Libraries;
using CollectionMaxxing.Infrastructure.Persistence;
using CollectionMaxxing.TestSupport.Evals;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace CollectionMaxxing.Api.Tests.Evals;

/// <summary>
/// Record and replay (#881). The app's real book adapters, pointed at a WireMock server: when a phone run is scored the provider answers its groundings used are
/// kept beside its files, and a re-score serves those, so it measures the code and not what the providers, their 30-day cache or the owner's library did since.
/// </summary>
public class EvalReplayTests : RegroundTest
{
    private const string OpenLibrarySearch = "/search.json";
    private const string GoogleBooksSearch = "/books/v1/volumes";

    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow.AddSeconds(-1);
    private readonly WireMockServer _books = LoopbackWireMock.Start();
    private readonly WireMockServer _others = LoopbackWireMock.Start();
    private readonly string _title = $"Harbor Lanterns {Guid.NewGuid():N}"[..28];

    public EvalReplayTests(ApiFixture api)
        : base(api)
    {
        UseRealProviders = true;
        foreach (var provider in new[] { "UpcItemDb", "Tmdb", "Igdb" })
        {
            Settings[$"Providers:{provider}:BaseUrl"] = _others.Url + "/"; // asked for no book, and watched: a request to any of them is counted
        }

        foreach (var provider in new[] { "OpenLibrary", "GoogleBooks" })
        {
            Settings[$"Providers:{provider}:BaseUrl"] = _books.Url + "/";
            Settings[$"Providers:{provider}:RequestsPerSecond"] = "1000000000";
        }

        Settings["Providers:GoogleBooks:ApiKey"] = "google-test-key";
        Settings["Providers:OpenLibrary:ContactEmail"] = "owner@example.test";
        Golden.AddSingle("b1", new SyntheticGolden.SingleItem(_title, "hardcover", "n_a", EvalKinds.BookSpine));
    }

    private string RequestFile => Path.Combine(Golden.Results, "reground.request");

    private string RecordingFile => Path.Combine(Golden.Results, "latest-answers.json.gz");

    private object BookRead() => ReadItem(_title, "book", "hardcover", completeness: "n_a", resolvedBy: "model");

    private void OpenLibraryAnswers(string title)
    {
        var body = JsonSerializer.Serialize(new { docs = new[] { new { key = "/works/OL77W", title, author_name = new[] { "A. Writer" }, first_publish_year = 2004 } } });
        _books.Given(Request.Create().WithPath(OpenLibrarySearch).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(body));
    }

    private void GoogleBooksAnswersNothing() =>
        _books.Given(Request.Create().WithPath(GoogleBooksSearch).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody("""{"kind":"books#volumes","totalItems":0}"""));

    /// <summary>Every request any provider's server saw: the books' and the barcode, film and game providers'.</summary>
    private int Asked() => _books.LogEntries.Count + _others.LogEntries.Count;

    private async Task<string> FirstScoreAsync()
    {
        OpenLibraryAnswers(_title);
        GoogleBooksAnswersNothing();
        using var phone = AdminClient();
        return await PhoneRunAsync(phone, ["b1"], read: BookRead);
    }

    private async Task<JsonElement> RescoreAsync(string lastRunId)
    {
        await File.WriteAllTextAsync(RequestFile, string.Empty);
        Wake(Factory);
        return await NextLatestAfterAsync(lastRunId);
    }

    private async Task<string> PhotosOfLatestRunAsync() => (await LatestRunFileAsync()).GetProperty("photos").GetRawText();

    /// <summary>What the providers did since: they now answer another book, and what they said before is gone from the 30-day cache (it expired).</summary>
    private async Task ProvidersChangeAsync()
    {
        _books.Reset();
        _others.Reset();
        OpenLibraryAnswers("Something Else Entirely");
        GoogleBooksAnswersNothing();
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var expired = (await db.ProviderCache.Where(c => c.Provider == "openlibrary" || c.Provider == "googlebooks").ToListAsync(TestContext.Current.CancellationToken))
            .Where(c => c.PayloadJson.Contains(_title, StringComparison.Ordinal) || c.FetchedAt >= _started)
            .ToList();
        db.ProviderCache.RemoveRange(expired);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>The owner scanned the same title since: a release in the catalogue made after the run was read.</summary>
    private async Task ALaterScanAddsAReleaseAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var later = DateTimeOffset.UtcNow.AddHours(2);
        var work = new Work
        {
            Id = Guid.CreateVersion7(),
            Kind = WorkKind.Book,
            Title = _title,
            SortTitle = _title,
            NormalizedTitle = TitleNormalizer.Normalize(_title),
            CreatedAt = later,
        };
        db.Works.Add(work);
        db.Releases.Add(new Release { Id = Guid.CreateVersion7(), WorkId = work.Id, Format = ReleaseFormat.Hardcover, Source = ReleaseSource.Provider, CreatedAt = later });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static string Unrun(string report) => string.Join('\n', report.Split('\n').Where(l => !l.StartsWith("Run ", StringComparison.Ordinal) && !l.StartsWith("Re-scored the phone readings of run", StringComparison.Ordinal)));

    [Fact]
    public async Task A_re_score_gives_the_rows_of_the_first_score_though_the_providers_changed_and_a_newer_release_is_in_the_catalogue()
    {
        var firstRun = await FirstScoreAsync();
        var firstRows = await PhotosOfLatestRunAsync();
        firstRows.ShouldContain(_title, Case.Sensitive, "the first score found the book");
        File.Exists(RecordingFile).ShouldBeTrue("the first scoring kept the answers its groundings used");

        await ProvidersChangeAsync();
        await ALaterScanAddsAReleaseAsync();
        var rescored = await RescoreAsync(firstRun);

        (await PhotosOfLatestRunAsync()).ShouldBe(firstRows);
        rescored.GetProperty("regroundedFrom").GetProperty("runId").GetString().ShouldBe(firstRun);
        (await File.ReadAllTextAsync(Path.Combine(Golden.Results, "report.md"))).ShouldContain("0 searches asked live");
    }

    [Fact]
    public async Task A_second_re_score_asks_the_providers_nothing_and_writes_the_same_files_apart_from_run_ids()
    {
        var firstRun = await FirstScoreAsync();
        await ProvidersChangeAsync();
        var first = await RescoreAsync(firstRun);
        var rowsAfterFirst = await PhotosOfLatestRunAsync();
        var reportAfterFirst = Unrun(await File.ReadAllTextAsync(Path.Combine(Golden.Results, "report.md")));
        var recordingBefore = Sha(RecordingFile);
        var asked = Asked();
        asked.ShouldBe(0, "the first re-score replayed too");

        var second = await RescoreAsync(first.GetProperty("runId").GetString()!);

        Asked().ShouldBe(asked, "the second re-score asked the providers nothing");
        (await PhotosOfLatestRunAsync()).ShouldBe(rowsAfterFirst);
        Unrun(await File.ReadAllTextAsync(Path.Combine(Golden.Results, "report.md"))).ShouldBe(reportAfterFirst);
        Sha(RecordingFile).ShouldBe(recordingBefore, "nothing was added, so the recording is not rewritten");
        foreach (var field in new[] { "metrics", "gate", "regression", "scoredPhotos" })
        {
            second.GetProperty(field).GetRawText().ShouldBe(first.GetProperty(field).GetRawText(), field);
        }
    }

    [Fact]
    public async Task A_run_with_no_recording_is_recorded_on_its_first_re_score_and_the_next_one_asks_nothing()
    {
        var firstRun = await FirstScoreAsync();
        foreach (var file in Directory.GetFiles(Golden.Results, "*answers.json.gz"))
        {
            File.Delete(file); // a run from before recordings
        }

        var first = await RescoreAsync(firstRun);

        File.Exists(RecordingFile).ShouldBeTrue("the re-score recorded as it went");
        (await File.ReadAllTextAsync(Path.Combine(Golden.Results, "report.md"))).ShouldContain("had no recording");
        await ProvidersChangeAsync(); // forgets what the mock was asked so far

        await RescoreAsync(first.GetProperty("runId").GetString()!);

        Asked().ShouldBe(0, "now it replays");
        (await File.ReadAllTextAsync(Path.Combine(Golden.Results, "report.md"))).ShouldContain("0 searches asked live");
    }

    [Fact]
    public async Task The_recording_travels_with_the_run_as_a_dated_copy_and_holds_no_key_header_or_photo()
    {
        var firstRun = await FirstScoreAsync();

        var dated = Directory.GetFiles(Golden.Results, "????-??-??-*-answers.json.gz").ToList();
        dated.Count.ShouldBe(1);
        Path.GetFileName(dated[0]).ShouldStartWith(Path.GetFileNameWithoutExtension(ResultFiles()[0]));
        await using var zip = new GZipStream(File.OpenRead(RecordingFile), CompressionMode.Decompress);
        using var reader = new StreamReader(zip, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
        text.ShouldContain(_title, Case.Sensitive, "the public provider answer is there");
        foreach (var secret in new[] { "google-test-key", "owner@example.test", "User-Agent", "Authorization", "Bearer", "image/jpeg", "JFIF" })
        {
            text.ShouldNotContain(secret, Case.Insensitive);
        }

        using var document = JsonDocument.Parse(text);
        document.RootElement.GetProperty("runId").GetString().ShouldBe(firstRun);
        document.RootElement.EnumerateObject().Select(p => p.Name).ShouldBe(["version", "runId", "readAt", "answers"]);
        document.RootElement.GetProperty("answers").EnumerateArray()
            .SelectMany(a => a.EnumerateObject().Select(p => p.Name)).Distinct().Order().ShouldBe(["key", "payload", "provider"]);
    }

    [Fact]
    public async Task A_second_phone_run_replaces_the_first_runs_recording()
    {
        var firstRun = await FirstScoreAsync();
        var firstRecording = Sha(RecordingFile);
        _books.Reset();
        OpenLibraryAnswers("Second Run Book");
        GoogleBooksAnswersNothing();
        string secondRun;
        using (var phone = AdminClient())
        {
            secondRun = await PhoneRunAsync(phone, ["b1"], read: () => ReadItem("Second Run Book", "book", "hardcover", completeness: "n_a", resolvedBy: "model"));
        }

        secondRun.ShouldNotBe(firstRun);
        Sha(RecordingFile).ShouldNotBe(firstRecording);
        await using var zip = new GZipStream(File.OpenRead(RecordingFile), CompressionMode.Decompress);
        using var reader = new StreamReader(zip, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(text);
        document.RootElement.GetProperty("runId").GetString().ShouldBe(secondRun);
        text.ShouldContain("Second Run Book");
        text.ShouldNotContain(_title, Case.Sensitive);
    }

    [Fact]
    public async Task A_live_scan_neither_reads_nor_writes_the_recording()
    {
        await FirstScoreAsync();
        var recording = Sha(RecordingFile);
        var replay = await File.ReadAllTextAsync(Path.Combine(Golden.Results, "latest-replay.json"));
        _books.Reset();
        OpenLibraryAnswers("A Live Answer");
        GoogleBooksAnswersNothing();
        var library = await CreateLibraryAsync();
        using var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionAsync(editor, library.Id);

        var candidates = await IdentifyOkAsync(editor, sessionId, Read(title: $"Moonlit Orchard {Guid.NewGuid():N}"[..28], kind: "book"));

        candidates.ShouldHaveSingleItem();
        Asked().ShouldBeGreaterThan(0, "a live scan asks the providers as it always did, whatever the run's recording holds");
        Sha(RecordingFile).ShouldBe(recording);
        (await File.ReadAllTextAsync(Path.Combine(Golden.Results, "latest-replay.json"))).ShouldBe(replay);
        EvalAnswerRecording.Current.ShouldBeNull();
    }

    public override async ValueTask DisposeAsync()
    {
        _books.Stop();
        _books.Dispose();
        _others.Stop();
        _others.Dispose();
        GC.SuppressFinalize(this);
        await base.DisposeAsync();
    }
}
