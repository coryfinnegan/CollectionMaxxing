using System.Net;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Domain.Libraries;
using CollectionMaxxing.TestSupport;

namespace CollectionMaxxing.Api.Tests.Scanning;

/// <summary>
/// Which number of copies Add creates (#964). A code sent again never changes its row, so that a resend cannot add copies; the
/// phone says the number the person saw in the commit, and that number wins over the row's.
/// </summary>
public class ScanCopiesTests(ApiFixture api) : ScanTest(api)
{
    [Fact]
    public async Task A_known_code_sent_again_under_a_new_key_does_not_change_its_copies()
    {
        var library = await CreateLibraryAsync();
        var code = ScanData.Upc(9640);
        await CatalogAsync("Game A", code);
        using var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionWithoutAutoCommitAsync(editor, library.Id);
        await ScanAsync(editor, sessionId, code);

        var again = await SubmitAsync(editor, sessionId, "one-more", Code(code));

        again.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ReadJsonAsync(again)).GetProperty("candidates")[0].GetProperty("copies").GetInt32().ShouldBe(1);
        (await CommitAsync(editor, sessionId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await CountItemsAsync(library.Id)).ShouldBe(1);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(1, 2)]
    public async Task The_copies_the_commit_names_are_added_whatever_the_row_holds_and_only_once(int onRow, int seen)
    {
        var library = await CreateLibraryAsync();
        var code = ScanData.Upc(9641);
        await CatalogAsync("Game A", code);
        using var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionWithoutAutoCommitAsync(editor, library.Id);
        var candidate = (await ScanAsync(editor, sessionId, code))[0];
        (await DecideAsync(editor, sessionId, Id(candidate), new { copies = onRow })).StatusCode.ShouldBe(HttpStatusCode.OK);

        for (var attempt = 0; attempt < 2; attempt++) // the answer was lost: the same request again
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"{SessionUrl(sessionId)}/commit")
            {
                Content = Json(new { overrides = new[] { new { candidateId = Id(candidate), copies = seen } } }),
            };
            request.Headers.Add("Idempotency-Key", "add-1");
            var response = await editor.SendAsync(request);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            (await ReadJsonAsync(response)).GetProperty("created").GetInt32().ShouldBe(seen);
        }

        (await CountItemsAsync(library.Id)).ShouldBe(seen);
    }
}
