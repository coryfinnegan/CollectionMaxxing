using CollectionMaxxing.Application.Scanning.Artwork;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Infrastructure.Scanning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CollectionMaxxing.Infrastructure.Tests.Scanning;

/// <summary>
/// The check the built API image runs on itself (#957), and the startup message when the native library cannot load.
/// </summary>
public class CoverSelfCheckTests
{
    private sealed class BrokenVerifier(Exception failure) : ICoverVerifier
    {
        public Task<CoverComparison> CompareAsync(ReadOnlyMemory<byte> capture, ReadOnlyMemory<byte> cover, CoverQuad? quad, CancellationToken ct) =>
            Task.FromException<CoverComparison>(failure);
    }

    private sealed class SameScoreVerifier(int inliers) : ICoverVerifier
    {
        public Task<CoverComparison> CompareAsync(ReadOnlyMemory<byte> capture, ReadOnlyMemory<byte> cover, CoverQuad? quad, CancellationToken ct) =>
            Task.FromResult(new CoverComparison(inliers, 500, 500, 1));
    }

    private sealed class Log : ILogger<CoverComparisonStartupCheck>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    [Fact]
    public async Task The_self_check_passes_where_the_native_library_loads()
    {
        using var output = new StringWriter();

        var passed = await CoverSelfCheck.RunAsync(output);

        passed.ShouldBeTrue(output.ToString());
        output.ToString().ShouldContain("cover comparison self-check passed");
    }

    private sealed class RecordingVerifier(ICoverVerifier inner) : ICoverVerifier
    {
        public List<byte[]> Covers { get; } = [];

        public Task<CoverComparison> CompareAsync(ReadOnlyMemory<byte> capture, ReadOnlyMemory<byte> cover, CoverQuad? quad, CancellationToken ct)
        {
            Covers.Add(cover.ToArray());
            return inner.CompareAsync(capture, cover, quad, ct);
        }
    }

    [Fact]
    public async Task The_self_check_reads_a_cover_in_every_format_the_app_accepts()
    {
        using var output = new StringWriter();
        var verifier = new RecordingVerifier(new SiftCoverVerifier(new DefaultScoring()));

        (await CoverSelfCheck.RunAsync(output, verifier)).ShouldBeTrue(output.ToString());

        verifier.Covers.ShouldContain(cover => cover[0] == 0xFF && cover[1] == 0xD8); // JPEG
        verifier.Covers.ShouldContain(cover => cover[0] == 0x89 && cover[1] == (byte)'P'); // PNG
        verifier.Covers.ShouldContain(cover => cover[0] == (byte)'R' && cover[8] == (byte)'W'); // WebP
    }

    private sealed class DefaultScoring : IOptionsMonitor<ScoringOptions>
    {
        public ScoringOptions CurrentValue { get; } = new();

        public ScoringOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<ScoringOptions, string?> listener) => null;
    }

    [Fact]
    public async Task The_self_check_fails_and_names_the_cause_when_the_library_cannot_load()
    {
        using var output = new StringWriter();

        var passed = await CoverSelfCheck.RunAsync(output, new BrokenVerifier(new DllNotFoundException("libfreetype.so.6")));

        passed.ShouldBeFalse();
        output.ToString().ShouldContain("cover comparison self-check failed");
        output.ToString().ShouldContain("libfreetype.so.6");
    }

    [Theory]
    [InlineData(0)] // the same picture must match
    [InlineData(5000)] // a different picture must not
    public async Task The_self_check_fails_when_the_scores_are_wrong(int inliers)
    {
        using var output = new StringWriter();

        var passed = await CoverSelfCheck.RunAsync(output, new SameScoreVerifier(inliers));

        passed.ShouldBeFalse();
    }

    [Fact]
    public async Task The_switch_exits_0_when_the_check_passes()
    {
        using var output = new StringWriter();

        (await CoverSelfCheck.TryRunAsync([CoverSelfCheck.Switch], output)).ShouldBe(0);
    }

    [Fact]
    public async Task The_switch_exits_1_when_the_check_fails()
    {
        using var output = new StringWriter();

        var exit = await CoverSelfCheck.TryRunAsync(
            [CoverSelfCheck.Switch], output, new BrokenVerifier(new DllNotFoundException("libfreetype.so.6")));

        exit.ShouldBe(1);
    }

    [Theory]
    [InlineData("--urls")]
    [InlineData("--self-check")]
    public async Task Other_arguments_are_left_to_the_app(string argument)
    {
        using var output = new StringWriter();

        (await CoverSelfCheck.TryRunAsync([argument], output)).ShouldBeNull();
        output.ToString().ShouldBeEmpty();
    }

    [Fact]
    public void The_scanner_registers_the_startup_check()
    {
        using var services = new ServiceCollection().AddLogging().AddScanningStorage().BuildServiceProvider();

        services.GetServices<IHostedService>().ShouldContain(service => service is CoverComparisonStartupCheck);
    }

    [Fact]
    public async Task Startup_logs_one_error_when_the_library_cannot_load_and_carries_on()
    {
        var log = new Log();
        var check = new CoverComparisonStartupCheck(() => throw new DllNotFoundException("libfreetype.so.6"), log);

        await check.StartAsync(default);

        var entry = log.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Error);
        entry.Message.ShouldContain("Covers cannot be compared");
        entry.Exception.ShouldBeOfType<DllNotFoundException>();
    }

    [Fact]
    public async Task Startup_says_nothing_when_the_library_loads()
    {
        var log = new Log();
        var check = new CoverComparisonStartupCheck(CoverComparisonStartupCheck.LoadNativeLibrary, log);

        await check.StartAsync(default);

        log.Entries.ShouldBeEmpty();
    }
}
