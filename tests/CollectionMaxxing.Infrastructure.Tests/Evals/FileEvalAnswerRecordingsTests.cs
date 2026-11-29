using System.IO.Compression;
using System.Text;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Infrastructure.Evals;
using CollectionMaxxing.TestSupport.Evals;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace CollectionMaxxing.Infrastructure.Tests.Evals;

/// <summary>A run's recorded provider answers as <c>latest-answers.json.gz</c> beside the run's files: whole, the same bytes for the same answers, and only what a provider said publicly.</summary>
public sealed class FileEvalAnswerRecordingsTests : IDisposable
{
    private static readonly DateTimeOffset ReadAt = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly SyntheticGolden _golden = new();

    public void Dispose() => _golden.Dispose();

    private FileEvalAnswerRecordings Store() =>
        new(Options.Create(new EvalsOptions { Enabled = true, ResultsPath = _golden.Results }), NullLogger<FileEvalAnswerRecordings>.Instance);

    private static EvalAnswerRecording Recording(params (string Provider, string Key, string? Payload)[] answers)
    {
        var recording = new EvalAnswerRecording("run1", ReadAt, EvalRecordingOrigin.PhoneRun);
        foreach (var (provider, key, payload) in answers)
        {
            recording.Record(provider, key, payload, live: true);
        }

        return recording;
    }

    private string LatestPath => Path.Combine(_golden.Results, "latest-answers.json.gz");

    [Fact]
    public async Task What_was_kept_comes_back_whole_including_an_answer_that_said_not_known()
    {
        var store = Store();
        await store.SaveAsync(Recording(("openlibrary", "search:b", "{\"docs\":[]}"), ("googlebooks", "search:a", null)), TestContext.Current.CancellationToken);

        var loaded = store.Load("run1");

        loaded.ShouldNotBeNull();
        loaded.ReadAt.ShouldBe(ReadAt);
        loaded.Origin.ShouldBe(EvalRecordingOrigin.Replay);
        loaded.Answers().ShouldBe([new EvalRecordedAnswer("googlebooks", "search:a", null), new EvalRecordedAnswer("openlibrary", "search:b", "{\"docs\":[]}")]);
        store.Load("another-run").ShouldBeNull("it belongs to one run");
    }

    [Fact]
    public async Task The_same_answers_are_the_same_bytes_in_any_order_and_a_scoring_that_added_nothing_does_not_rewrite_the_file()
    {
        var store = Store();
        await store.SaveAsync(Recording(("a", "1", "{}"), ("b", "2", "{\"x\":1}")), TestContext.Current.CancellationToken);
        var bytes = await File.ReadAllBytesAsync(LatestPath, TestContext.Current.CancellationToken);
        File.Delete(LatestPath);
        await store.SaveAsync(Recording(("b", "2", "{\"x\":1}"), ("a", "1", "{}")), TestContext.Current.CancellationToken);

        (await File.ReadAllBytesAsync(LatestPath, TestContext.Current.CancellationToken)).ShouldBe(bytes);

        var replay = store.Load("run1")!;
        File.SetLastWriteTimeUtc(LatestPath, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await store.SaveAsync(replay, TestContext.Current.CancellationToken);
        File.GetLastWriteTimeUtc(LatestPath).Year.ShouldBe(2020, "nothing new, so the file was left alone");
        File.Exists(Path.Combine(_golden.Results, "latest-replay.json")).ShouldBeTrue("the counts of the last scoring are written every time");
    }

    [Fact]
    public async Task The_file_holds_only_the_run_id_the_cutoff_and_the_cache_keys_with_the_public_answers()
    {
        await Store().SaveAsync(Recording(("openlibrary", "search:abc", "{\"docs\":[1]}")), TestContext.Current.CancellationToken);

        await using var zip = new GZipStream(File.OpenRead(LatestPath), CompressionMode.Decompress);
        using var reader = new StreamReader(zip, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);

        text.ShouldStartWith("{\"version\":1,\"runId\":\"run1\",\"readAt\":\"2026-11-29T12:00:00+00:00\",\"answers\":[{\"provider\":\"openlibrary\",\"key\":\"search:abc\",\"payload\":");
    }

    [Fact]
    public async Task A_file_that_is_not_a_recording_is_ignored_not_thrown()
    {
        Directory.CreateDirectory(_golden.Results);
        await File.WriteAllTextAsync(LatestPath, "not gzip", TestContext.Current.CancellationToken);

        Store().Load("run1").ShouldBeNull();
    }
}
