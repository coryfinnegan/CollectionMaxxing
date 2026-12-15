using System.Text.Json;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Infrastructure.ShelfReading;
using CollectionMaxxing.Infrastructure.Tests.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Xunit;

namespace CollectionMaxxing.Infrastructure.Tests.ShelfReading;

/// <summary>The reader's boxes turn, end to end against WireMock: what it asks, how an answer becomes boxes, and that no failure of it touches the titles.</summary>
public sealed class LlamaServerShelfReaderBoxesTests : IDisposable
{
    private const string Path = "/v1/chat/completions";

    private const string BoxesPrompt = "For each item in your list, in the same order, give the bbox_2d [x1, y1, x2, y2] around its whole spine or cover in the photo, with its title copied exactly.";

    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 0xFF, 0xD9];

    private readonly WireMockServer _server = LoopbackWireMock.Start();

    public void Dispose() => _server.Dispose();

    private LlamaServerShelfReader Reader(Action<ShelfReaderOptions>? tweak = null)
    {
        var options = new ShelfReaderOptions { Endpoint = _server.Url!, Model = "test-model", TimeoutSeconds = 30, SecondLook = false, BoxesTurn = true };
        tweak?.Invoke(options);
        return new LlamaServerShelfReader(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, Options.Create(options), NullLogger<LlamaServerShelfReader>.Instance);
    }

    private static string Completion(string content, string finish = "stop") =>
        JsonSerializer.Serialize(new { choices = new[] { new { message = new { role = "assistant", content }, finish_reason = finish } } });

    private static string Items(params string[] titles) =>
        JsonSerializer.Serialize(new { items = titles.Select(t => new { title = t, creator = "", kind = "book" }) });

    private static string Boxes(params (int[] Box, string Title)[] boxes) =>
        JsonSerializer.Serialize(new { boxes = boxes.Select(b => new { bbox_2d = b.Box, title = b.Title }) });

    private void ReplyTitles(string content) =>
        _server.Given(Request.Create().WithPath(Path).UsingPost()).AtPriority(10)
            .RespondWith(Response.Create().WithHeader("Content-Type", "application/json").WithBody(Completion(content)));

    private void ReplyBoxes(string body, int status = 200, TimeSpan? delay = null)
    {
        var response = Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json").WithBody(body);
        _server.Given(Request.Create().WithPath(Path).UsingPost().WithBody(new WireMock.Matchers.WildcardMatcher("*give the bbox_2d*")))
            .AtPriority(1)
            .RespondWith(delay is { } d ? response.WithDelay(d) : response);
    }

    private List<WireMock.Logging.ILogEntry> Requests() => [.. _server.LogEntries];

    private int BoxesRequests => _server.LogEntries.Count(e => e.RequestMessage!.Body!.Contains("give the bbox_2d"));

    private static async Task<(ShelfReadResult Read, IReadOnlyList<ShelfBox?> Boxes)> ReadAndLocateAsync(LlamaServerShelfReader reader)
    {
        var read = await reader.ReadAsync(Jpeg, default);
        read.Locate.ShouldNotBeNull();
        return (read, await read.Locate!(default));
    }

    [Fact]
    public async Task The_titles_are_answered_without_asking_for_boxes_until_the_caller_does()
    {
        ReplyTitles(Items("Dune", "Emma"));

        var read = await Reader().ReadAsync(Jpeg, default);

        read.Status.ShouldBe(ShelfReadStatus.Ok);
        read.Items.Select(i => i.Title).ShouldBe(["Dune", "Emma"]);
        read.Items.ShouldAllBe(i => i.Box == null);
        read.Locate.ShouldNotBeNull();
        BoxesRequests.ShouldBe(0);
        _server.LogEntries.Count.ShouldBe(1);
    }

    [Fact]
    public async Task The_boxes_turn_sends_the_first_exchange_unchanged_then_the_boxes_question_with_the_box_schema()
    {
        var first = Items("Dune", "Emma");
        ReplyTitles(first);
        ReplyBoxes(Completion(Boxes(([10, 20, 110, 220], "Dune"), ([120, 20, 220, 220], "Emma"))));

        await ReadAndLocateAsync(Reader());

        var titles = JsonDocument.Parse(Requests()[0].RequestMessage!.Body!).RootElement;
        var boxes = JsonDocument.Parse(Requests()[^1].RequestMessage!.Body!).RootElement;
        var messages = boxes.GetProperty("messages");
        messages.GetArrayLength().ShouldBe(3);
        messages[0].GetRawText().ShouldBe(titles.GetProperty("messages")[0].GetRawText()); // the image and today's prompt, unchanged
        messages[1].GetProperty("role").GetString().ShouldBe("assistant");
        messages[1].GetProperty("content").GetString().ShouldBe(first); // the first answer word for word
        messages[2].GetProperty("role").GetString().ShouldBe("user");
        messages[2].GetProperty("content").GetString().ShouldBe(BoxesPrompt);
        boxes.GetProperty("max_tokens").GetInt32().ShouldBe(2500);
        boxes.GetProperty("temperature").GetInt32().ShouldBe(0);
        var schema = boxes.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema").GetProperty("properties").GetProperty("boxes").GetProperty("items");
        schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).ShouldBe(["bbox_2d", "title"]); // the box before the title
        schema.GetProperty("properties").GetProperty("bbox_2d").GetProperty("minItems").GetInt32().ShouldBe(4);
    }

    [Fact]
    public async Task The_boxes_turn_keeps_the_second_looks_exchange_so_it_asks_about_the_whole_list()
    {
        _server.Given(Request.Create().WithPath(Path).UsingPost().WithBody(new WireMock.Matchers.WildcardMatcher("*Look at the photo again*"))).AtPriority(2)
            .RespondWith(Response.Create().WithHeader("Content-Type", "application/json").WithBody(Completion(Items("Hamlet"))));
        ReplyTitles(Items("Dune"));
        ReplyBoxes(Completion(Boxes(([0, 0, 100, 500], "Dune"), ([100, 0, 200, 500], "Hamlet"))));

        var (read, boxes) = await ReadAndLocateAsync(Reader(o => o.SecondLook = true));

        read.Items.Select(i => i.Title).ShouldBe(["Dune", "Hamlet"]);
        boxes.Select(b => b is not null).ShouldBe([true, true]);
        var messages = JsonDocument.Parse(Requests()[^1].RequestMessage!.Body!).RootElement.GetProperty("messages");
        messages.GetArrayLength().ShouldBe(5);
        messages[4].GetProperty("content").GetString().ShouldBe(BoxesPrompt);
    }

    [Fact]
    public async Task A_boxes_answer_is_clamped_to_the_photo_and_divided_by_a_thousand()
    {
        ReplyTitles(Items("Dune", "Emma"));
        ReplyBoxes(Completion(Boxes(([100, 200, 300, 900], "Dune"), ([-50, 0, 1200, 1000], "Emma"))));

        var (_, boxes) = await ReadAndLocateAsync(Reader());

        boxes[0].ShouldBe(new ShelfBox(0.1, 0.2, 0.2, 0.7));
        boxes[1].ShouldBe(new ShelfBox(0, 0, 1, 1));
    }

    [Fact]
    public async Task A_title_said_twice_takes_its_boxes_by_position_in_order()
    {
        ReplyTitles(Items("Dune", "Emma", "Dune"));
        ReplyBoxes(Completion(Boxes(([0, 0, 100, 500], "Dune"), ([100, 0, 200, 500], "Emma"), ([200, 0, 300, 500], "dune"))));

        var (_, boxes) = await ReadAndLocateAsync(Reader());

        boxes[0]!.X.ShouldBe(0);
        boxes[1]!.X.ShouldBe(0.1);
        boxes[2]!.X.ShouldBe(0.2);
    }

    [Fact]
    public async Task An_item_the_answer_left_out_has_no_box_and_the_others_still_match()
    {
        ReplyTitles(Items("Dune", "Emma", "Hamlet"));
        ReplyBoxes(Completion(Boxes(([0, 0, 100, 500], "Dune"), ([200, 0, 300, 500], "Hamlet"))));

        var (_, boxes) = await ReadAndLocateAsync(Reader());

        boxes[0].ShouldNotBeNull();
        boxes[1].ShouldBeNull();
        boxes[2]!.X.ShouldBe(0.2);
    }

    [Fact]
    public async Task A_box_with_no_size_after_clamping_is_no_box_for_that_item_only()
    {
        ReplyTitles(Items("Dune", "Emma", "Hamlet"));
        ReplyBoxes(Completion(Boxes(([0, 0, 100, 500], "Dune"), ([1500, 0, 1800, 500], "Emma"), ([200, 0, 300, 500], "Hamlet"))));

        var (_, boxes) = await ReadAndLocateAsync(Reader());

        boxes[0].ShouldNotBeNull();
        boxes[1].ShouldBeNull();
        boxes[2].ShouldNotBeNull();
    }

    [Theory]
    [InlineData("server_error")]
    [InlineData("timed_out")]
    [InlineData("cut_short")]
    [InlineData("not_json")]
    [InlineData("wrong_shape")]
    [InlineData("every_box_the_same")]
    [InlineData("fewer_than_half")]
    [InlineData("no_choices")]
    public async Task A_boxes_turn_that_goes_wrong_gives_no_boxes_and_the_titles_stand(string failure)
    {
        ReplyTitles(Items("Dune", "Emma", "Hamlet", "Alien"));
        var same = new[] { 10, 10, 60, 600 };
        switch (failure)
        {
            case "server_error":
                ReplyBoxes("{}", status: 500);
                break;
            case "timed_out":
                ReplyBoxes(Completion(Boxes(([0, 0, 100, 500], "Dune"))), delay: TimeSpan.FromSeconds(4));
                break;
            case "cut_short":
                ReplyBoxes(Completion(Boxes(([0, 0, 100, 500], "Dune"), ([100, 0, 200, 500], "Emma"), ([200, 0, 300, 500], "Hamlet"), ([300, 0, 400, 500], "Alien")), "length"));
                break;
            case "not_json":
                ReplyBoxes(Completion("here are the boxes"));
                break;
            case "wrong_shape":
                ReplyBoxes(Completion("""{"items":[]}"""));
                break;
            case "every_box_the_same":
                ReplyBoxes(Completion(Boxes((same, "Dune"), (same, "Emma"), (same, "Hamlet"), (same, "Alien"))));
                break;
            case "fewer_than_half":
                ReplyBoxes(Completion(Boxes(([0, 0, 100, 500], "Dune"))));
                break;
            default:
                ReplyBoxes("""{"choices":[]}""");
                break;
        }

        var reader = Reader(o => o.BoxesTimeoutSeconds = 1);
        var read = await reader.ReadAsync(Jpeg, default);
        var boxes = await read.Locate!(default);

        read.Status.ShouldBe(ShelfReadStatus.Ok);
        read.Items.Select(i => i.Title).ShouldBe(["Dune", "Emma", "Hamlet", "Alien"]);
        boxes.ShouldAllBe(b => b == null);
        read.WithBoxes(boxes).Items.ShouldAllBe(i => i.Box == null);
        BoxesRequests.ShouldBeLessThanOrEqualTo(1); // no retry (a delayed answer is logged only once it is sent, so a timed-out one may not be counted yet)
    }

    [Fact]
    public async Task The_callers_own_cancellation_still_stops_the_boxes_turn()
    {
        ReplyTitles(Items("Dune", "Emma"));
        ReplyBoxes(Completion(Boxes(([0, 0, 100, 500], "Dune"), ([100, 0, 200, 500], "Emma"))), delay: TimeSpan.FromSeconds(4));
        var read = await Reader().ReadAsync(Jpeg, default);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Should.ThrowAsync<OperationCanceledException>(() => read.Locate!(stop.Token));
    }

    [Fact]
    public async Task The_boxes_turn_off_leaves_the_read_with_nothing_to_locate()
    {
        ReplyTitles(Items("Dune"));

        var read = await Reader(o => o.BoxesTurn = false).ReadAsync(Jpeg, default);

        read.Status.ShouldBe(ShelfReadStatus.Ok);
        read.Locate.ShouldBeNull();
    }

    [Fact]
    public async Task A_read_that_was_cut_short_has_no_boxes_turn()
    {
        _server.Given(Request.Create().WithPath(Path).UsingPost()).AtPriority(10)
            .RespondWith(Response.Create().WithHeader("Content-Type", "application/json").WithBody(Completion("""{"items":[{"title":"Dune","creator":"","kind":"book"}""", "length")));

        var read = await Reader().ReadAsync(Jpeg, default);

        read.Status.ShouldBe(ShelfReadStatus.CutShort);
        read.Locate.ShouldBeNull();
    }

    [Fact]
    public void The_boxes_turn_defaults_off_with_room_for_a_full_shelf_when_it_is_on()
    {
        var options = new ShelfReaderOptions();

        options.BoxesTurn.ShouldBeFalse("off until the app draws an approximate box softly");
        options.BoxesMaxTokens.ShouldBe(2500);
        options.BoxesTimeoutSeconds.ShouldBe(60);
    }
    [Fact]
    public async Task Titles_are_compared_on_letters_and_digits_only_so_the_models_punctuation_and_case_cost_nothing()
    {
        // Titles as the first turn listed them; entries as the spike's real answer wrote them (the model's own case, bars and question marks).
        ReplyTitles(Items("Ina Garten: Make It Ahead", "Barefoot Contessa: How Easy Is That", "Barefoot Contessa Family Style", "Modern Comfort Food"));
        ReplyBoxes(Completion(Boxes(
            ([158, 159, 212, 792], "ina garten | make it ahead"),
            ([196, 160, 248, 797], "barefoot contessa how easy is that?"),
            ([268, 160, 321, 813], "BAREFOOT CONTESSA FAMILY STYLE"),
            ([344, 160, 397, 820], "modern comfort food"))));

        var (_, boxes) = await ReadAndLocateAsync(Reader());

        boxes.ShouldAllBe(b => b != null);
        boxes[2]!.X.ShouldBe(0.268);
    }

    [Fact]
    public async Task A_changed_first_copy_of_a_repeated_title_costs_that_item_only()
    {
        ReplyTitles(Items("Dune", "Emma", "Dune", "Alien"));
        ReplyBoxes(Completion(Boxes(([0, 0, 100, 500], "Dune Messiah"), ([100, 0, 200, 500], "Emma"), ([200, 0, 300, 500], "Dune"), ([300, 0, 400, 500], "Alien"))));

        var (_, boxes) = await ReadAndLocateAsync(Reader());

        boxes[0].ShouldBeNull();
        boxes[1]!.X.ShouldBe(0.1);
        boxes[2]!.X.ShouldBe(0.2);
        boxes[3]!.X.ShouldBe(0.3);
    }

    [Fact]
    public async Task An_extra_entry_and_a_left_out_item_each_cost_at_most_one_item()
    {
        ReplyTitles(Items("Dune", "Emma", "Hamlet", "Alien"));
        ReplyBoxes(Completion(Boxes(([0, 0, 100, 500], "Dune"), ([50, 0, 60, 500], "Something Extra"), ([100, 0, 200, 500], "Emma"), ([300, 0, 400, 500], "Alien"))));

        var (_, boxes) = await ReadAndLocateAsync(Reader());

        boxes.Select(b => b is not null).ShouldBe([true, true, false, true]);
        boxes[1]!.X.ShouldBe(0.1);
    }
}
