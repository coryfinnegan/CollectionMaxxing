using System.Collections.Concurrent;
using System.Text.Json;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Identifiers;
using CollectionMaxxing.Domain.Libraries;
using CollectionMaxxing.Domain.Scanning;
using CollectionMaxxing.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// A phone row of a shelf snap that the catalogue did not answer inside identify's budget is answered later by the resolve job. It must end the same
// as one answered in time (#871): the places and repeats of its photo, and, once the server has read the snap, the server-first settle: left out or
// kept, standing in for the server's row of the same release (and lending it its box) or sitting beside it. Made-up titles; real Postgres; a fake
// reader and a scripted catalogue whose slow reads outlast identify's budget.
public class LateShelfRowTests : LateShelfRowTestBase
{
    private const string Harbor = "Quill Harbor Tides"; // the server's read, a film
    private const string Lantern = "Ashen Lantern Row";
    private const string LanternTypo = "ASHEN LANTRN ROW";
    private const string HarborRead = "QUILL HARBOR TIDS";
    private const string LanternRead = "ASHEN LANTERN ROW";

    private static readonly ProviderRelease HarborFilm = Film(Harbor, "f-harbor");
    private static readonly ProviderRelease LanternBook = Book(Lantern, "b-lantern");
    private static readonly ProviderRelease LanternFilm = Film(Lantern, "f-lantern");

    public LateShelfRowTests(ApiFixture api)
        : base(api)
    {
    }

    /// <summary>A shelf of two tapes' worth of reads that outlast identify's budget, the server's read of one answered at once, and the gate still closed.</summary>
    private async Task<(HttpClient Editor, Guid SessionId, Guid SnapId)> ReadLateAsync(params Dictionary<string, object?>[] phoneReads)
    {
        var (editor, sessionId) = await ArrangeAsync();
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", [.. phoneReads]);
        (await RowsAsync(sessionId)).ShouldAllBe(r => r.Resolution == CandidateResolution.Pending, "identify ran out of time for every phone read: " + string.Join(",", (await RowsAsync(sessionId)).Select(r => r.VisibleText + "=" + r.Resolution)));
        Reader.Answer = _ => Found((Harbor, ShelfItemKind.Film));
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
        return (editor, sessionId, snap);
    }

    [Fact]
    public async Task A_vision_row_pending_at_the_read_that_later_answers_with_the_server_rows_release_is_a_repeat_and_the_server_row_takes_its_box()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(HarborRead, HarborFilm, held: true);
        var (editor, sessionId, _) = await ReadLateAsync(Boxed(Read(title: HarborRead), 0.1));
        using var _1 = editor;
        var before = await RowsAsync(sessionId);
        var serverBefore = before.Single(r => r.Source == CandidateSource.PictureServerModel);
        serverBefore.Resolution.ShouldNotBe(CandidateResolution.Pending);
        serverBefore.BoxX.ShouldBeNull("the server's reader returns no boxes");

        Catalog.Release();
        await RunJobsAsync();

        var after = await RowsAsync(sessionId);
        SkippedBy(ReadAs(after, HarborRead)).ShouldBe("repeat", "the phone row names the release of the server's row");
        var server = after.Single(r => r.Source == CandidateSource.PictureServerModel);
        SkippedBy(server).ShouldBeNull("with neither acted on the server's row is the row");
        server.BoxX.ShouldBe(0.1);
        server.BoxW.ShouldBe(0.05);
    }

    [Fact]
    public async Task A_vision_row_pending_at_the_read_that_later_answers_with_a_book_on_a_snap_the_server_read_as_films_becomes_a_server_skip()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(LanternRead, LanternBook, held: true);
        var (editor, sessionId, _) = await ReadLateAsync(Boxed(Read(title: LanternRead), 0.3));
        using var _1 = editor;

        Catalog.Release();
        await RunJobsAsync();

        var row = ReadAs(await RowsAsync(sessionId), LanternRead);
        row.Resolution.ShouldNotBe(CandidateResolution.Pending);
        SkippedBy(row).ShouldBe("server_read");
    }

    [Fact]
    public async Task A_vision_read_and_the_phone_models_read_at_one_box_that_the_job_answers_end_as_one_row()
    {
        Catalog.Answer(LanternRead, LanternFilm, held: true);
        Catalog.Answer(Lantern, LanternFilm, held: true);
        var (editor, sessionId) = await ArrangeAsync();
        using var _1 = editor;
        await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Boxed(Read(title: LanternRead), 0.3), ModelRead(Lantern, 0.3));

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        rows.Count(r => SkippedBy(r) is null).ShouldBe(1, "one tape, one row");
        SkippedBy(ReadAs(rows, LanternRead)).ShouldBeNull("the Vision read is the stronger of the two");
        SkippedBy(ReadAs(rows, Lantern)).ShouldBe("repeat");
    }

    [Fact]
    public async Task A_late_row_the_person_rejected_is_left_alone_even_where_the_server_would_leave_it_out()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(LanternRead, LanternBook, held: true);
        var (editor, sessionId, _) = await ReadLateAsync(Boxed(Read(title: LanternRead), 0.3));
        using var _1 = editor;
        var row = ReadAs(await RowsAsync(sessionId), LanternRead);
        var decided = await DecideAsync(editor, sessionId, row.Id, new { decision = "rejected" });
        decided.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());

        Catalog.Release();
        await RunJobsAsync();

        var after = ReadAs(await RowsAsync(sessionId), LanternRead);
        after.Decision.ShouldBe(CandidateDecision.Rejected);
        SkippedBy(after).ShouldBeNull("the person's own rejection, not the server's skip");
        StepsOf(after).ShouldNotContain(step => step.Outcome == "skipped");
    }

    [Fact]
    public async Task A_late_row_the_person_edited_is_left_alone_even_where_the_server_would_leave_it_out()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(LanternRead, LanternBook, held: true);
        var (editor, sessionId, _) = await ReadLateAsync(Boxed(Read(title: LanternRead), 0.3));
        using var _1 = editor;
        var row = ReadAs(await RowsAsync(sessionId), LanternRead);
        (await DecideAsync(editor, sessionId, row.Id, new { edition = "Large Print" })).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        Catalog.Release();
        await RunJobsAsync();

        var after = ReadAs(await RowsAsync(sessionId), LanternRead);
        after.UserEdited.ShouldBeTrue();
        SkippedBy(after).ShouldBeNull();
        ReasonOf(after).ShouldBe("acted_on", "the rule would leave it out; the person's edit keeps it");
    }

    [Fact]
    public async Task A_late_row_the_person_edited_that_names_the_server_rows_release_stays_and_the_server_row_is_the_repeat()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(HarborRead, HarborFilm, held: true);
        var (editor, sessionId, _) = await ReadLateAsync(Boxed(Read(title: HarborRead), 0.1));
        using var _1 = editor;
        var row = ReadAs(await RowsAsync(sessionId), HarborRead);
        (await DecideAsync(editor, sessionId, row.Id, new { edition = "Collector's Edition" })).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, HarborRead)).ShouldBeNull("the row the person acted on is kept");
        ReasonOf(ReadAs(rows, HarborRead)).ShouldBe("stands_in");
        SkippedBy(rows.Single(r => r.Source == CandidateSource.PictureServerModel)).ShouldBe("repeat");
    }

    [Fact]
    public async Task A_server_row_the_person_accepted_stays_and_the_late_row_that_names_its_release_is_the_repeat()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(HarborRead, HarborFilm, held: true);
        var (editor, sessionId, _) = await ReadLateAsync(Boxed(Read(title: HarborRead), 0.1));
        using var _1 = editor;
        var server = (await RowsAsync(sessionId)).Single(r => r.Source == CandidateSource.PictureServerModel);
        var decided = await DecideAsync(editor, sessionId, server.Id, new { decision = "accepted" });
        decided.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, HarborRead)).ShouldBe("repeat");
        var after = rows.Single(r => r.Source == CandidateSource.PictureServerModel);
        after.Decision.ShouldBe(CandidateDecision.Accepted);
        after.BoxX.ShouldBe(0.1, "it takes the box of the row that is the repeat");
    }

    [Fact]
    public async Task A_late_row_that_names_something_the_server_did_not_read_stands_with_a_trace_step_saying_so()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(LanternRead, LanternFilm, held: true);
        var (editor, sessionId, _) = await ReadLateAsync(Boxed(Read(title: LanternRead), 0.3));
        using var _1 = editor;

        Catalog.Release();
        await RunJobsAsync();

        var row = ReadAs(await RowsAsync(sessionId), LanternRead);
        SkippedBy(row).ShouldBeNull();
        ReasonOf(row).ShouldBe("names_new");
    }

    [Fact]
    public async Task A_snap_the_server_has_not_read_yet_leaves_a_late_row_as_it_always_was()
    {
        Catalog.Answer(LanternRead, LanternBook, held: true);
        var (editor, sessionId) = await ArrangeAsync();
        using var _1 = editor;
        await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Boxed(Read(title: LanternRead), 0.3));

        Catalog.Release();
        await RunJobsAsync();

        var row = ReadAs(await RowsAsync(sessionId), LanternRead);
        row.Resolution.ShouldNotBe(CandidateResolution.Pending);
        SkippedBy(row).ShouldBeNull();
        ReasonOf(row).ShouldBeNull("nothing settled it");
    }

    [Fact]
    public async Task Two_reads_of_one_tape_end_the_same_whichever_the_job_answers_first()
    {
        // The whole title and the same title with a letter lost, both at one box: whichever is answered first, the lost-letter read is the repeat.
        var ends = new List<(bool WholeStands, string? TypoSkippedBy)>();
        foreach (var (whole, typo, answers) in new[]
        {
            ("Ashen Lantern Row", "ASHEN LANTRN ROW", true),
            ("Velvet Orchard Road", "VELVET ORCHARD RAD", false),
        })
        {
            Catalog.Hold();
            var film = Film(whole, "f-" + whole);
            Catalog.Answer(Harbor, HarborFilm);
            Catalog.Answer(whole, film, held: true);
            Catalog.Answer(typo, film, held: true);
            string[] order = answers ? [whole, typo] : [typo, whole];
            var (editor, sessionId, _) = await ReadLateAsync([.. order.Select(title => Boxed(Read(title: title), 0.3))]);
            using var _1 = editor;

            Catalog.Release();
            await RunJobsAsync();

            var rows = (await RowsAsync(sessionId)).Where(r => r.Source != CandidateSource.PictureServerModel).ToList();
            rows.Count(r => SkippedBy(r) is null).ShouldBe(1, "one tape, one row");
            ends.Add((SkippedBy(ReadAs(rows, whole)) is null, SkippedBy(ReadAs(rows, typo))));
        }

        ends[0].ShouldBe((true, "repeat"));
        ends[1].ShouldBe(ends[0], "the same end when the other read is answered first");
    }

    [Fact]
    public async Task Two_jobs_of_one_snap_finishing_together_leave_one_row_for_one_release()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(LanternRead, LanternFilm, held: true);
        Catalog.Answer(LanternTypo, LanternFilm, held: true);
        var (editor, sessionId, _) = await ReadLateAsync(Boxed(Read(title: LanternRead), 0.3), Boxed(Read(title: LanternTypo), 0.3));
        using var _1 = editor;
        Catalog.Release();

        await Task.WhenAll(RunJobsAsync(), RunJobsAsync());

        var rows = (await RowsAsync(sessionId)).Where(r => r.Source != CandidateSource.PictureServerModel).ToList();
        rows.Count(r => SkippedBy(r) is null).ShouldBe(1, "one tape, one row: never two standing, never both skipped");
        rows.ShouldAllBe(r => r.Resolution != CandidateResolution.Pending);
    }
}
