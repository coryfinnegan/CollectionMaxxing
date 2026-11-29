using CollectionMaxxing.Application.Catalog;
using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Infrastructure.Catalog;
using CollectionMaxxing.Infrastructure.Persistence;
using CollectionMaxxing.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace CollectionMaxxing.Infrastructure.Tests.Catalog;

/// <summary>
/// An eval re-score sees the catalogue as it stood when the run was read (#881): a release made after that is not a candidate. Only on the flow that opened the
/// recording: a live scan, on any other flow, sees every release.
/// </summary>
public class EvalCutoffCatalogSearchTests(PostgresFixture db) : DatabaseTest(db)
{
    private static readonly DateTimeOffset ReadAt = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static readonly LocalSearch Search = new(TitleNormalizer.Normalize("Harbor Light"), null, null, null, 50);

    private async Task SeedAsync()
    {
        await using var context = Db.CreateContext();
        var work = new Work
        {
            Id = Guid.CreateVersion7(),
            Kind = WorkKind.Book,
            Title = "Harbor Light",
            SortTitle = "Harbor Light",
            NormalizedTitle = TitleNormalizer.Normalize("Harbor Light"),
            CreatedAt = ReadAt.AddDays(-30),
        };
        context.Works.Add(work);
        context.Releases.Add(new Release { Id = Guid.CreateVersion7(), WorkId = work.Id, Format = ReleaseFormat.Hardcover, Source = ReleaseSource.Provider, CreatedAt = ReadAt.AddDays(-1) });
        context.Releases.Add(new Release { Id = Guid.CreateVersion7(), WorkId = work.Id, Format = ReleaseFormat.Paperback, Source = ReleaseSource.Provider, CreatedAt = ReadAt.AddDays(1) });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private ServiceProvider Services()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddScoped<ICurrentUser, CurrentUser>();
        services.AddDbContext<AppDbContext>(options => AppDbContextOptions.Configure(options, Db.ConnectionString));
        services.AddCatalogStorage();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task A_re_score_does_not_see_a_release_made_after_the_run_was_read_but_a_live_search_on_another_flow_does()
    {
        await SeedAsync();
        await using var services = Services();
        var recording = new EvalAnswerRecording("run1", ReadAt, EvalRecordingOrigin.Replay);
        var gate = new TaskCompletionSource();
        var live = Task.Run(
            async () =>
            {
                await gate.Task;
                await using var scope = services.CreateAsyncScope();
                var search = scope.ServiceProvider.GetRequiredService<ILocalCatalogSearch>();
                return (One: await search.FindAsync(Search, CancellationToken.None), Many: (await search.FindManyAsync([Search], CancellationToken.None))[0]);
            },
            TestContext.Current.CancellationToken);

        IReadOnlyList<LocalHit> one;
        IReadOnlyList<LocalHit> many;
        (IReadOnlyList<LocalHit> One, IReadOnlyList<LocalHit> Many) other;
        using (recording.Begin())
        {
            await using var scope = services.CreateAsyncScope();
            var search = scope.ServiceProvider.GetRequiredService<ILocalCatalogSearch>();
            one = await search.FindAsync(Search, TestContext.Current.CancellationToken);
            many = (await search.FindManyAsync([Search], TestContext.Current.CancellationToken))[0];
            gate.SetResult();
            other = await live;
        }

        one.Select(h => h.Release.Format).ShouldBe([ReleaseFormat.Hardcover]);
        many.Select(h => h.Release.Format).ShouldBe([ReleaseFormat.Hardcover]);
        other.One.Count.ShouldBe(2, "a live scan sees the newer release");
        other.Many.Count.ShouldBe(2);
        recording.Count.ShouldBe(0);
    }
}
