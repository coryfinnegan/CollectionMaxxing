using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Application.GameSerials;
using CollectionMaxxing.Application.Scanning;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static CollectionMaxxing.Application.Tests.Scanning.Identify.TrimmedRetryHarness;

namespace CollectionMaxxing.Application.Tests.Evals;

/// <summary>A grounded item says when a printed product code named its title: the cover rule lets such a read keep the card.</summary>
public class EvalGrounderFromCodeTests
{
    private sealed class OneGame : IGameSerialLookup
    {
        public IReadOnlyList<GameSerialMatch> Find(string? code, string? platform = null) =>
            code == "SNS-ADNE-USA" ? [new GameSerialMatch("SNS-ADNE-USA", "Lantern Quest", "SNES")] : [];
    }

    private static EvalReadItemInput Read(string title, string? productCode) =>
        new(new IdentifyItemInput(null, null, title, title, null, null, null, null, null, null, null, null, productCode), null);

    [Fact]
    public async Task Grounding_marks_the_read_a_printed_code_identified_and_no_other()
    {
        var scanning = new ScanningOptions { JobResolveBudget = TimeSpan.FromSeconds(30) };
        var resolver = new TextSearchResolver(null!, new Catalogue(), [], scanning, NullLogger<TextSearchResolver>.Instance);
        var grounder = new EvalGrounder(
            new IdentifyGrounding(resolver, new FixedScoring()), null!, scanning, Options.Create(new EvalsOptions()), new OneGame(), TimeProvider.System);

        var items = await grounder.GroundAsync(
            ScanEngine.VisionPipeline, [Read("LANTRN QUST", "SNS-ADNE-USA"), Read("Copper Meadow Song", null)], new EvalGroundingMemo(), null, CancellationToken.None);

        items.Select(i => i.FromCode).ShouldBe([true, false]);
    }
}
