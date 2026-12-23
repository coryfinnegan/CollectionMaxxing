using CollectionMaxxing.Application.ShelfReading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace CollectionMaxxing.Infrastructure.Tests.ShelfReading;

/// <summary>The stuck state of the PC's reader: when it starts, how long it refuses, the one trial that ends it, and what is logged.</summary>
public sealed class ShelfReaderStateTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly Lines _log = new();

    private ShelfReaderState State(ShelfReaderStuckOptions? options = null) => new(Options.Create(options ?? new ShelfReaderStuckOptions()), _time, _log);

    private static void TimeOut(ShelfReaderState state)
    {
        using var attempt = state.TryBegin().ShouldNotBeNull();
        attempt.TimedOut();
    }

    private static void Answer(ShelfReaderState state, double? speed)
    {
        using var attempt = state.TryBegin().ShouldNotBeNull();
        attempt.Answered(speed);
    }

    private void Seconds(int seconds) => _time.Advance(TimeSpan.FromSeconds(seconds));

    [Fact]
    public void A_timed_out_read_makes_the_reader_stuck_and_it_refuses_with_the_time_that_is_left()
    {
        var state = State();

        TimeOut(state);

        state.IsStuck.ShouldBeTrue();
        state.RetryAfter.ShouldBe(TimeSpan.FromSeconds(30));
        state.TryBegin().ShouldBeNull();
        Seconds(12);
        state.RetryAfter.ShouldBe(TimeSpan.FromSeconds(18));
    }

    [Theory]
    [InlineData(2.5, true)]
    [InlineData(19.0, true)]
    [InlineData(60.0, false)]
    [InlineData(null, false)]
    public void An_answer_far_below_normal_speed_makes_the_reader_stuck(double? speed, bool stuck)
    {
        var state = State();

        Answer(state, speed);

        state.IsStuck.ShouldBe(stuck);
    }

    [Fact]
    public void After_the_wait_one_trial_at_a_time_is_let_in_and_a_normal_answer_ends_the_state()
    {
        var state = State();
        TimeOut(state);
        Seconds(30);

        state.RetryAfter.ShouldBeNull();
        using var trial = state.TryBegin().ShouldNotBeNull();
        state.TryBegin().ShouldBeNull("only one trial at a time");
        state.RetryAfter.ShouldNotBeNull();
        trial.Answered(70);

        state.IsStuck.ShouldBeFalse();
        state.TryBegin().ShouldNotBeNull();
    }

    [Fact]
    public void Each_failed_trial_doubles_the_wait_up_to_the_limit()
    {
        var state = State(new ShelfReaderStuckOptions { StuckSeconds = 30, StuckMaxSeconds = 100 });
        TimeOut(state);

        foreach (var expected in new[] { 60, 100, 100 })
        {
            Seconds(100);
            TimeOut(state);
            state.RetryAfter.ShouldBe(TimeSpan.FromSeconds(expected));
        }
    }

    [Fact]
    public void A_trial_that_ends_without_saying_anything_leaves_the_state_for_the_next_one()
    {
        var state = State();
        TimeOut(state);
        Seconds(30);

        state.TryBegin().ShouldNotBeNull().Dispose(); // the server was unreachable, or the caller gave up

        state.IsStuck.ShouldBeTrue();
        state.TryBegin().ShouldNotBeNull();
    }

    [Fact]
    public void Reads_that_were_already_running_when_it_became_stuck_do_not_lengthen_the_wait()
    {
        var state = State();
        var first = state.TryBegin().ShouldNotBeNull();
        var second = state.TryBegin().ShouldNotBeNull();

        first.TimedOut();
        second.TimedOut();

        state.RetryAfter.ShouldBe(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void One_line_is_logged_when_the_state_starts_and_one_when_it_ends_with_the_speed()
    {
        var state = State();
        Answer(state, 2.5);
        Seconds(30);
        TimeOut(state);
        Seconds(60);
        Answer(state, 70);

        var shown = _log.Messages.Where(m => m.Level >= LogLevel.Information).Select(m => m.Text).ToList();
        shown.Count.ShouldBe(2);
        shown[0].ShouldContain("2.5 tokens a second");
        shown[1].ShouldContain("70.0 tokens a second");
    }

    private sealed class Lines : ILogger<ShelfReaderState>
    {
        public List<(LogLevel Level, string Text)> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add((logLevel, formatter(state, exception)));
    }
}
