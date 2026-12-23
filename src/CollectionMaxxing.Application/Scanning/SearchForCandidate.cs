using System.Diagnostics;
using CollectionMaxxing.Application.Catalog;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Application.Items;
using CollectionMaxxing.Application.Scanning.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Common;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CollectionMaxxing.Application.Scanning;

/// <summary>
/// What the local catalogue has for a read, as scorer candidates, and the step that records the lookup (none when there was
/// nothing to look up). <c>WorkIdsByKey</c> maps each candidate's key to its work, so a neighbour bias can find its own.
/// </summary>
public sealed record LocalPool(
    IReadOnlyList<(CandidateRelease Scoring, ResolutionOption Option)> Items, TraceStep? Step, IReadOnlyDictionary<string, Guid> WorkIdsByKey)
{
    public static LocalPool Empty { get; } = new([], null, new Dictionary<string, Guid>());
}

/// <summary>What the providers said about a read: the releases, the steps taken, and whether any provider failed or ran out of time.</summary>
public sealed record ProviderAnswers(IReadOnlyList<ProviderRelease> Found, IReadOnlyList<TraceStep> Steps, bool AnyFailed)
{
    public static ProviderAnswers None { get; } = new([], [], false);
}

/// <summary>
/// Looks for a release by the person's own words: the local catalogue first (trigram similarity), then the providers. A typed
/// title is one signal, so a result is never "sure": it comes back as a list to pick from (docs/02 section 6).
/// </summary>
/// <remarks>
/// The search is also available in its three steps (<see cref="FindLocalAsync"/>, <see cref="AskProvidersAsync(CatalogQuery, CancellationToken, CancellationToken)"/>,
/// <see cref="Score"/>) so that a caller with many reads (<c>/identify</c>) can run the database step one read at a time and the
/// provider step for all of them at once, within one time budget.
/// </remarks>
public sealed class TextSearchResolver(
    IAppDbContext db,
    ILocalCatalogSearch local,
    IEnumerable<ICatalogProvider> providers,
    ScanningOptions options,
    ILogger<TextSearchResolver> logger)
{
    private const int Limit = 10;
    private const int Alternatives = 3;
    private const int LocalCap = 50;

    private readonly IReadOnlyList<ICatalogProvider> _providers = providers.ToList();

    public Task<BarcodeResolution> SearchAsync(string text, CancellationToken cancellationToken) =>
        SearchAsync(text, null, null, null, cancellationToken);

    /// <summary>
    /// Like <see cref="SearchAsync(string, CancellationToken)"/>, with what the person corrected on the candidate: a format, a
    /// platform or an edition is one more signal for the scorer (and the providers), never a filter.
    /// </summary>
    public Task<BarcodeResolution> SearchAsync(
        string text, ReleaseFormat? format, string? platform, string? edition, CancellationToken cancellationToken) =>
        SearchAsync(text, format, platform, edition, null, cancellationToken);

    /// <summary>
    /// Like the above, with the segment neighbours' works (design §8(d)): releases of those works sort higher, as a ranking
    /// bias only — never a filter, and the globally-best match can never drop out of the top three.
    /// </summary>
    public async Task<BarcodeResolution> SearchAsync(
        string text,
        ReleaseFormat? format,
        string? platform,
        string? edition,
        IReadOnlyCollection<Guid>? contextWorkIds,
        CancellationToken cancellationToken)
    {
        var read = new ReadItem { Title = text, Format = format, Platform = platform, Edition = edition };
        var found = await FindLocalAsync(text, cancellationToken);
        var query = new CatalogQuery { Title = text, Format = format, Platform = platform, Limit = Limit };
        using var failFast = ProviderCalls.FailFast(); // a person is waiting
        var answers = await AskProvidersAsync(query, options.ResolveBudget, cancellationToken);
        return Score(read, CatalogProjection.Profile, found, answers, pendingWhenProvidersFailed: false, contextWorkIds, found.WorkIdsByKey);
    }

    /// <summary>The releases the local catalogue has for a title (trigram search), as scorer candidates. Uses the database: one call at a time.</summary>
    public async Task<LocalPool> FindLocalAsync(string text, CancellationToken cancellationToken)
    {
        var normalized = TitleNormalizer.Normalize(text);
        if (normalized.Length == 0)
        {
            return LocalPool.Empty;
        }

        var started = Stopwatch.GetTimestamp();
        var hits = await local.FindAsync(new LocalSearch(normalized, null, null, null, LocalCap), cancellationToken);
        var step = new TraceStep("catalogue", hits.Count > 0 ? "hit" : "miss", (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return PoolOf(hits, step, await PlatformsOfAsync(hits, cancellationToken));
    }

    /// <summary>
    /// <see cref="FindLocalAsync"/> for several titles at once: the pool of each, in order, from a few queries instead of a few each.
    /// A title that appears twice is looked up once. The lookup time on each step is the batch's time shared by the titles looked up.
    /// Uses the database: one call at a time.
    /// </summary>
    public async Task<IReadOnlyList<LocalPool>> FindLocalManyAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        var normalized = texts.Select(TitleNormalizer.Normalize).ToList();
        var titles = normalized.Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (titles.Count == 0)
        {
            return [.. normalized.Select(_ => LocalPool.Empty)];
        }

        var started = Stopwatch.GetTimestamp();
        var found = await local.FindManyAsync([.. titles.Select(title => new LocalSearch(title, null, null, null, LocalCap))], cancellationToken);
        var milliseconds = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds / titles.Count;
        var platforms = await PlatformsOfAsync(found.SelectMany(hits => hits).ToList(), cancellationToken);
        var pools = new Dictionary<string, LocalPool>(StringComparer.Ordinal);
        for (var i = 0; i < titles.Count; i++)
        {
            pools[titles[i]] = PoolOf(found[i], new TraceStep("catalogue", found[i].Count > 0 ? "hit" : "miss", milliseconds), platforms);
        }

        return [.. normalized.Select(title => title.Length == 0 ? LocalPool.Empty : pools[title])];
    }

    private async Task<Dictionary<Guid, Platform>> PlatformsOfAsync(IReadOnlyList<LocalHit> hits, CancellationToken cancellationToken)
    {
        var platformIds = hits.Select(h => h.Release.PlatformId).OfType<Guid>().Distinct().ToList();
        return platformIds.Count == 0
            ? []
            : await db.Platforms.AsNoTracking().Where(p => platformIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
    }

    private static LocalPool PoolOf(IReadOnlyList<LocalHit> hits, TraceStep step, Dictionary<Guid, Platform> platforms)
    {
        var pool = new List<(CandidateRelease Scoring, ResolutionOption Option)>();
        var workIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var hit in hits)
        {
            var platform = hit.Release.PlatformId is { } id && platforms.TryGetValue(id, out var found) ? found.Name : null;
            pool.Add((
                new CandidateRelease
                {
                    Key = hit.Release.Id.ToString(),
                    Title = hit.Work.Title,
                    Kind = hit.Work.Kind,
                    Format = hit.Release.Format,
                    Platform = platform,
                    Year = hit.Release.ReleaseDate?.Year ?? hit.Work.OriginalYear,
                    Creators = ItemProjection.Creators(hit.Work.CreatorsJson),
                    Edition = hit.Release.Edition,
                },
                new ResolutionOption(hit.Release.Id, null, 0)));
            workIds.TryAdd(hit.Release.Id.ToString(), hit.Work.Id);
        }

        return new LocalPool(pool, step, workIds);
    }

    /// <summary>Asks the providers that know the query's kind (all of them when it has none), within <paramref name="budget"/>.</summary>
    public async Task<ProviderAnswers> AskProvidersAsync(CatalogQuery query, TimeSpan budget, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(budget);
        return await AskProvidersAsync(query, cancellationToken, timeout.Token);
    }

    /// <summary>
    /// Asks the providers that know the query's kind, until <paramref name="budgetToken"/> is cancelled. A provider that fails or
    /// runs out of time (thrown, or reported by the provider layer) is recorded, not thrown, and not asked down the rest of its
    /// ladder; only <paramref name="callerToken"/> cancelling escapes. Touches no database,
    /// so reads can be asked in parallel. Each provider goes down <see cref="Ladder"/> on its own, keeping every release it
    /// found, until it answers with a title close to the one it was asked. "Close", not "anything": a bare-words search with a
    /// misread author still answers, with unrelated books. "On its own": one provider's close companion volume says nothing
    /// about whether another, stricter one needs the plainer query (second eval run). The steps keep every rung.
    /// </summary>
    public async Task<ProviderAnswers> AskProvidersAsync(CatalogQuery query, CancellationToken callerToken, CancellationToken budgetToken)
    {
        var steps = new List<TraceStep>();
        var asked = _providers.Where(p => query.Kind is { } kind ? p.Supports(kind) : Enum.GetValues<WorkKind>().Any(p.Supports)).ToList();
        var answers = await Task.WhenAll(asked.Select(p => AskUntilCloseAsync(p, query, steps, callerToken, budgetToken)));
        return new ProviderAnswers(answers.SelectMany(a => a.Found).ToList(), steps, answers.Any(a => a.Failed));
    }

    /// <summary>The most candidates asked for their alternative titles for one read.</summary>
    public const int MaxAlternativeTitleAsks = 3;

    /// <summary>
    /// For a film or TV read that nothing matched, asks the film catalogue for the alternative titles of the best few candidates
    /// that carry the read's leading distinctive word (a film read by the title on its box, whose catalogue title is another),
    /// so the scorer can compare the read with them (<see cref="CandidateRelease.AlternativeTitles"/>). The caller asks once per
    /// read, with the profile the read is scored with and the catalogue's candidates (<paramref name="found"/>). Nothing is asked
    /// when any candidate, the catalogue's or a provider's, already scores at that profile's matched threshold by its own title (an
    /// alternative title must never take a match away from the film the read names), for a read of a book, a game or another
    /// kind, or for a candidate of another kind. The calls run at the same time, within <paramref name="budgetToken"/>. A call that
    /// fails, runs out of time or is refused leaves that candidate exactly as it was, and is logged by type only; it never fails the
    /// search or marks it as unanswered. Only <paramref name="callerToken"/> cancelling escapes. Touches no database.
    /// </summary>
    public async Task<ProviderAnswers> WithAlternativeTitlesAsync(
        ReadItem read, ScoringProfile profile, LocalPool found, ProviderAnswers answers, CancellationToken callerToken, CancellationToken budgetToken)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(found);
        ArgumentNullException.ThrowIfNull(answers);

        if (read.Kind is not (null or WorkKind.Film or WorkKind.Tv) || string.IsNullOrWhiteSpace(read.Title) || budgetToken.IsCancellationRequested)
        {
            return answers;
        }

        var askable = answers.Found
            .Where(release => release.Kind is WorkKind.Film or WorkKind.Tv && _providers.OfType<IAlternativeTitleProvider>().Any(p => p.HasAlternativeTitles(release)))
            .ToList();
        if (askable.Count == 0)
        {
            return answers;
        }

        // The pool as Score builds it: the catalogue's candidates, then the providers' that the catalogue does not hold. A provider
        // release the catalogue holds stands for the catalogue's candidate (its key), so it can still be asked.
        var pool = found.Items.Select(o => o.Scoring).ToList();
        var keyOf = pool.ToDictionary(c => CatalogProjection.DuplicateKey(c.Title, c.Year, c.Platform, c.Creators), c => c.Key, StringComparer.Ordinal);
        var asking = new Dictionary<string, ProviderRelease>(StringComparer.Ordinal);
        foreach (var release in answers.Found)
        {
            var duplicateKey = CatalogProjection.DuplicateKey(release.Title, release.Year, release.Platform, release.Creators);
            if (!keyOf.TryGetValue(duplicateKey, out var key))
            {
                key = release.ToCandidate().Key;
                keyOf[duplicateKey] = key;
                pool.Add(release.ToCandidate());
            }

            if (askable.Contains(release))
            {
                asking.TryAdd(key, release);
            }
        }

        var ranked = MatchScorer.Evaluate(read, pool, profile).Ranked;
        if (Math.Round(ranked[0].Score, 9) >= Math.Round(profile.Thresholds.MatchedScore, 9))
        {
            return answers;
        }

        var top = ranked
            .Where(scored => asking.ContainsKey(scored.Release.Key))
            .Select(scored => asking[scored.Release.Key])
            .Where(release => Identify.TrimmedSpans.FindCarriesLeadingWords(read.Title, new Identify.TrimmedSpan(string.Empty, string.Empty), release.Title, []))
            .Take(MaxAlternativeTitleAsks)
            .ToList();
        if (top.Count == 0)
        {
            return answers;
        }

        var asked = await Task.WhenAll(top.Select(release => AlternativeTitlesOfAsync(release, callerToken, budgetToken)));
        var withTitles = top.Zip(asked).Where(pair => pair.Second is { Count: > 0 }).ToDictionary(pair => pair.First.ToCandidate().Key, pair => pair.Second!, StringComparer.Ordinal);
        if (withTitles.Count == 0)
        {
            return answers;
        }

        var steps = answers.Steps.Append(new TraceStep("alternative_titles", $"{withTitles.Count} of {top.Count} asked", 0)).ToList();
        return answers with
        {
            Found = [.. answers.Found.Select(release => withTitles.TryGetValue(release.ToCandidate().Key, out var titles) ? release with { AlternativeTitles = titles } : release)],
            Steps = steps,
        };
    }

    private async Task<IReadOnlyList<string>?> AlternativeTitlesOfAsync(ProviderRelease release, CancellationToken callerToken, CancellationToken budgetToken)
    {
        var provider = _providers.OfType<IAlternativeTitleProvider>().First(p => p.HasAlternativeTitles(release));
        try
        {
            return await provider.AlternativeTitlesAsync(release, budgetToken);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug("Provider {Provider} ran out of time when asked for alternative titles.", provider.Name);
            }

            return null;
        }
#pragma warning disable CA1031 // An optional extra call: whatever goes wrong with it leaves the candidates as they were.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.LogWarning("Provider {Provider} failed ({Failure}) when asked for alternative titles.", provider.Name, exception.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// For a book read as "Main: Subtitle" with an author that nothing matched, asks for the works of the main title and adds
    /// those whose subtitle agrees with the read's, each also known to the scorer as "title: subtitle": a work is often titled
    /// without its subtitle ("Strangers"), and is then not found under the whole. It runs after every provider finished its
    /// ladder, and only adds: a work of the main title alone, with another subtitle or none, is left out, so a series name never
    /// takes the place of a book. Nothing is asked when a candidate scores at <paramref name="profile"/>'s matched threshold,
    /// or is titled with the whole read or with what follows its colon. A call that fails or runs out of time leaves the answers
    /// as they were; only <paramref name="callerToken"/> cancelling escapes. Touches no database.
    /// </summary>
    public async Task<ProviderAnswers> WithSubtitledWorksAsync(
        ReadItem read, ScoringProfile profile, LocalPool found, ProviderAnswers answers, CancellationToken callerToken, CancellationToken budgetToken)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(found);
        ArgumentNullException.ThrowIfNull(answers);

        if (read.Title?.Contains(':') != true || read.Kind is not (null or WorkKind.Book) || string.IsNullOrWhiteSpace(read.Creator) || budgetToken.IsCancellationRequested
            || _providers.OfType<ISubtitleSearchProvider>().FirstOrDefault(p => p.Supports(WorkKind.Book)) is not { } provider)
        {
            return answers;
        }

        var title = TitleNormalizer.StripAccents(read.Title);
        var split = title.IndexOf(':', StringComparison.Ordinal);
        var main = title[..split].Trim();
        var mainKey = TitleNormalizer.Normalize(main);
        var readKey = TitleNormalizer.Normalize(title);
        var subtitleKey = TitleNormalizer.Normalize(title[(split + 1)..]);
        if (mainKey.Length == 0 || subtitleKey.Length == 0)
        {
            return answers;
        }

        var pool = PoolWith(found, answers);
        if (pool.Any(o => TitleNormalizer.Normalize(o.Scoring.Title) is var key && (key == readKey || key == subtitleKey))
            || (pool.Count > 0 && Math.Round(MatchScorer.Evaluate(read, pool.Select(o => o.Scoring).ToList(), profile).Ranked[0].Score, 9)
                >= Math.Round(profile.Thresholds.MatchedScore, 9)))
        {
            return answers;
        }

        var started = Stopwatch.GetTimestamp();
        IReadOnlyList<SubtitledRelease>? works;
        try
        {
            works = await provider.SearchWithSubtitlesAsync(
                new CatalogQuery { Title = main, Creator = read.Creator, Kind = WorkKind.Book }, budgetToken);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            return answers;
        }
#pragma warning disable CA1031 // An optional extra call: whatever goes wrong with it leaves the candidates as they were.
        catch (Exception exception) when (exception is not OperationCanceledException)
#pragma warning restore CA1031
        {
            logger.LogWarning("Provider {Provider} failed ({Failure}) when asked for subtitles.", provider.Name, exception.GetType().Name);
            return answers;
        }

        var readWords = SubtitleWords(subtitleKey);
        var agreeing = (works ?? [])
            .Where(work => TitleNormalizer.Normalize(work.Release.Title) == mainKey && SubtitleWords(TitleNormalizer.Normalize(work.Subtitle)) is { Count: > 0 } words
                && (words.IsSubsetOf(readWords) || readWords.IsSubsetOf(words)))
            .Select(work => work.Release with { AlternativeTitles = [$"{work.Release.Title}: {work.Subtitle}"] })
            .ToList();
        if (agreeing.Count == 0)
        {
            return answers;
        }

        // A work the first searches already found gains its subtitle where it stands; the others follow what they found.
        var byId = agreeing.DistinctBy(release => (release.Provider, release.ExternalId)).ToDictionary(release => (release.Provider, release.ExternalId));
        var known = answers.Found.Select(release => (release.Provider, release.ExternalId)).ToHashSet();
        return answers with
        {
            Found =
            [
                .. answers.Found.Select(release => byId.TryGetValue((release.Provider, release.ExternalId), out var subtitled) ? subtitled : release),
                .. byId.Where(pair => !known.Contains(pair.Key)).Select(pair => pair.Value),
            ],
            Steps = [.. answers.Steps, new TraceStep("main_title", $"{byId.Count} added", (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds)],
        };
    }

    // Every word of a normalised subtitle, the one-letter ones too: "Book A" is not "Book B".
    private static HashSet<string> SubtitleWords(string normalized) =>
        normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

    /// <summary>A found title at least this similar to the query's is close: the Ambiguous line of the default thresholds.</summary>
    internal const double CloseTitle = 0.6;

    /// <summary>The most trailing words a retry drops, and the fewest it leaves.</summary>
    private const int MaxDroppedWords = 2;

    private const int MinWordsLeft = 2;

    /// <summary>
    /// The fewest words a read has before a retry drops its leading words. A read of two words is all title (dropping one
    /// from "TNX EVERYONE" leaves a single word, which finds anything), while a sticker number, a stray pair of letters or
    /// the first name of an author stands in front of plenty of three-word reads.
    /// </summary>
    private const int MinWordsForLeadingDrop = 3;

    /// <summary>
    /// The queries to try, plainest last, none twice, and every one with the title's accents stripped (an accent an OCR read
    /// puts on an English word, "TÉENAGE", is noise): as read; with the title alone, when the read named a creator (#438
    /// stage 1: the fallback, never the default); without the title's last word, and its last two, while two words are left (a
    /// spine read by OCR often runs other print into the title, "... NIGHT QXRTVZ", and a title search finds nothing with it);
    /// with its numbers written the other way, 3 as III and III as 3 (the catalogue may spell a sequel the other way than the
    /// cover); then, when the read has at least three words, without its first word, and its first two, while two words are left,
    /// each also with the numbers swapped (a misread or unrelated first word, "SLEEP AWAY" for "Sleepaway" or a sticker number,
    /// sinks a search the rest of the title would find). A rung whose words are only an edition phrase ("Director's Cut",
    /// <see cref="Identify.EditionPhrases"/>) is not asked: it names an edition, not a title.
    /// </summary>
    private static IEnumerable<CatalogQuery> Ladder(CatalogQuery asRead)
    {
        var query = asRead with { Title = TitleNormalizer.StripAccents(asRead.Title) };
        var asked = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Key(query) };
        yield return query;
        var titleOnly = query with { Creator = null };
        if (!string.IsNullOrWhiteSpace(query.Creator) && asked.Add(Key(titleOnly)))
        {
            yield return titleOnly;
        }

        var words = query.Title.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var rungs = new List<string[]>();
        for (var drop = 1; drop <= MaxDroppedWords && words.Length - drop >= MinWordsLeft; drop++)
        {
            rungs.Add(words[..^drop]);
        }

        rungs.AddRange(TitleNumerals.Swapped(words));
        for (var skip = 1; words.Length >= MinWordsForLeadingDrop && skip <= MaxDroppedWords && words.Length - skip >= MinWordsLeft; skip++)
        {
            var rest = words[skip..];
            rungs.Add(rest);
            rungs.AddRange(TitleNumerals.Swapped(rest));
        }

        foreach (var rung in rungs.Select(rung => titleOnly with { Title = string.Join(' ', rung) }))
        {
            // Words dropped down to an edition phrase ("Director's Cut") leave no title to search for.
            if (!Identify.EditionPhrases.IsOnlyAPhrase(rung.Title) && asked.Add(Key(rung)))
            {
                yield return rung;
            }
        }
    }

    /// <summary>Two rungs are the same when they have the same title (whatever its case) and creator.</summary>
    private static string Key(CatalogQuery rung) => $"{rung.Title}\n{rung.Creator}";

    private async Task<Attempt> AskUntilCloseAsync(
        ICatalogProvider provider, CatalogQuery query, List<TraceStep> steps, CancellationToken callerToken, CancellationToken budgetToken)
    {
        var found = new List<ProviderRelease>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rung in Ladder(query))
        {
            var attempt = await AskAsync(provider, rung, steps, callerToken, budgetToken);
            found.AddRange(attempt.Found.Where(release => seen.Add($"{release.Provider}:{release.ExternalId}")));
            if (attempt.Failed)
            {
                return new Attempt(found, Failed: true);
            }

            // The rung's title is normalized once, not once per release it is compared with.
            var rungTitle = new ComparableTitle(rung.Title);
            if (budgetToken.IsCancellationRequested || attempt.Found.Any(release => rungTitle.Similarity(new ComparableTitle(release.Title)) >= CloseTitle))
            {
                break;
            }
        }

        return new Attempt(found, Failed: false);
    }

    /// <summary>
    /// Scores everything found against the read and decides. Pure. With <paramref name="pendingWhenProvidersFailed"/>, a read
    /// that found nothing good while a provider was down or slow is Pending (worth asking again) instead of NotFound.
    /// <paramref name="contextWorkIds"/> biases the ranking toward the segment neighbours' works (design §8(d)): the verdict
    /// and every score stay exactly as the scorer computed them. <paramref name="kindContext"/> is the kind the rest of the
    /// read's snap agreed on (<see cref="Identify.KindContext"/>): for a read that names no kind, a close call lists releases of
    /// that kind's family first when they score within <see cref="KindBias"/> of the others — the same bias, the same rules.
    /// </summary>
    public static BarcodeResolution Score(
        ReadItem read,
        ScoringProfile profile,
        LocalPool found,
        ProviderAnswers answers,
        bool pendingWhenProvidersFailed,
        IReadOnlyCollection<Guid>? contextWorkIds = null,
        IReadOnlyDictionary<string, Guid>? workIdsByKey = null,
        WorkKind? kindContext = null,
        IReadOnlyCollection<string>? printedPlatforms = null)
    {
        var steps = new List<TraceStep>();
        if (found.Step is { } localStep)
        {
            steps.Add(localStep);
        }

        steps.AddRange(answers.Steps);

        var pool = PoolWith(found, answers);
        var nothing = pendingWhenProvidersFailed && answers.AnyFailed
            ? BarcodeResolution.Pending(steps)
            : new BarcodeResolution(ResolutionVerdict.NotFound, [], null, steps);
        if (pool.Count == 0)
        {
            return nothing;
        }

        var result = MatchScorer.Evaluate(read, pool.Select(o => o.Scoring).ToList(), profile);
        var byKey = pool.ToDictionary(o => o.Scoring.Key, o => o.Option, StringComparer.Ordinal);
        steps.Add(new TraceStep("scorer", result.Outcome.ToString().ToLowerInvariant(), 0, (result.Ranked.Count > 0 ? result.Ranked[0].Score : (double?)null)));
        if (result.Outcome == MatchOutcome.NotFound)
        {
            return nothing;
        }

        // The snap's kind speaks only for a read that named none, and only in a close call: a Matched top has a lead far beyond
        // the bias (KindBias is under MatchedLead by default), but a profile may be tuned, and the verdict is about the top.
        var kindFamily = (read.Kind is null or WorkKind.Other) && result.Outcome == MatchOutcome.Ambiguous ? kindContext : null;
        // The shot's printed platforms speak, in the same close call, only for a read that named no platform.
        var printed = result.Outcome == MatchOutcome.Ambiguous && string.IsNullOrWhiteSpace(read.Platform) && printedPlatforms is { Count: > 0 }
            ? printedPlatforms.Select(PlatformNames.Canonicalize).OfType<string>().ToHashSet(StringComparer.Ordinal)
            : null;
        var ranked = BiasRanking(result.Ranked, contextWorkIds, workIdsByKey, kindFamily, printed, out var boosted, out var kindMoved, out var platformMoved);
        if (boosted > 0)
        {
            steps.Add(new TraceStep("context", "biased", 0));
        }

        if (kindMoved)
        {
            steps.Add(new TraceStep("kind", "biased", 0));
        }

        if (platformMoved)
        {
            steps.Add(new TraceStep("platform", "biased", 0));
        }

        // Which kind the offer prefers when it has to make room: the read's own, else the snap's. With neither, any other kind will do.
        var prefer = read.Kind is { } ownKind and not WorkKind.Other ? ownKind : kindContext;
        var offered = Varied(ranked, result.Ranked[0].Release.Key, prefer, out var varied);
        if (varied)
        {
            steps.Add(new TraceStep("offer", "varied", 0));
        }

        var options = offered.Take(Alternatives).Select(r => byKey[r.Release.Key] with { Score = r.Score, Terms = r.Terms }).ToList();
        return new BarcodeResolution(
            result.Outcome == MatchOutcome.Matched ? ResolutionVerdict.Matched : ResolutionVerdict.Ambiguous, options, null, steps);
    }

    /// <summary>The catalogue's candidates, then the providers' that the catalogue does not hold.</summary>
    private static List<(CandidateRelease Scoring, ResolutionOption Option)> PoolWith(LocalPool found, ProviderAnswers answers)
    {
        var pool = found.Items.ToList();
        var known = pool.Select(o => CatalogProjection.DuplicateKey(o.Scoring.Title, o.Scoring.Year, o.Scoring.Platform, o.Scoring.Creators)).ToHashSet(StringComparer.Ordinal);
        foreach (var release in answers.Found)
        {
            var duplicateKey = CatalogProjection.DuplicateKey(release.Title, release.Year, release.Platform, release.Creators);
            if (known.Add(duplicateKey))
            {
                pool.Add((release.ToCandidate(), new ResolutionOption(null, release, 0)));
            }
            else if (release.AlternativeTitles.Count > 0)
            {
                // The catalogue already holds this release: the provider's copy is dropped, but the other titles it was asked for go on
                // the catalogue's candidate, for scoring only (nothing is stored).
                var at = pool.FindIndex(o => o.Scoring.AlternativeTitles.Count == 0
                    && CatalogProjection.DuplicateKey(o.Scoring.Title, o.Scoring.Year, o.Scoring.Platform, o.Scoring.Creators) == duplicateKey);
                if (at >= 0)
                {
                    pool[at] = (pool[at].Scoring with { AlternativeTitles = release.AlternativeTitles }, pool[at].Option);
                }
            }
        }

        return pool;
    }

    /// <summary>How much higher a segment neighbour sorts, in score units. Small on purpose: it settles close calls, never landslides.</summary>
    public const double ContextBias = 0.05;

    /// <summary>
    /// How much higher a release of the snap's kind sorts for a read that named none, in score units: a quarter of the Matched
    /// lead (0.08 by default), so it settles a tie, or a gap of a hair, and nothing more. Smaller than <see cref="ContextBias"/>:
    /// a neighbour is a work the person is known to be scanning, while the snap's kind is only what most of its other reads say.
    /// </summary>
    public const double KindBias = 0.02;

    /// <summary>
    /// How much higher a release on a platform the read's shot prints sorts for a read that named no platform, in score units: the
    /// kind bonus, for the same reason (it settles a tie or a gap of a hair, and nothing more).
    /// </summary>
    public const double PlatformBias = KindBias;

    /// <summary>
    /// Reorders a scored ranking toward the neighbours' works and, for a read that names no kind, toward the snap's kind
    /// (<paramref name="kindContext"/>, null for none). The scores are untouched — only the order changes — and the unbiased best
    /// is pinned into the top three, so the bias reorders but can never hide the globally-best match. A release's sort key is
    /// its score plus its bonuses, rounded to the scorer's nine decimals so that a gap a bonus exactly closes is a tie (the
    /// scorer's order stands). <paramref name="boosted"/> counts the ranked releases that got the neighbour bonus;
    /// <paramref name="kindMoved"/> says the kind bonus changed which releases are offered, or in which order. A read that named no
    /// platform also sees first the releases on a platform its shot prints (<paramref name="printedPlatforms"/>, canonical names, null for
    /// none) by <see cref="PlatformBias"/>, and among releases still level after every bonus the printed one goes first, so a print beats
    /// the providers' order; <paramref name="platformMoved"/> says that changed the offer. Pure.
    /// </summary>
    private static List<ScoredRelease> BiasRanking(
        IReadOnlyList<ScoredRelease> ranked,
        IReadOnlyCollection<Guid>? contextWorkIds,
        IReadOnlyDictionary<string, Guid>? workIdsByKey,
        WorkKind? kindContext,
        HashSet<string>? printedPlatforms,
        out int boosted,
        out bool kindMoved,
        out bool platformMoved)
    {
        boosted = 0;
        kindMoved = false;
        platformMoved = false;
        var neighbours = contextWorkIds is { Count: > 0 } && workIdsByKey is not null
            ? contextWorkIds as IReadOnlySet<Guid> ?? contextWorkIds.ToHashSet()
            : null;
        if (ranked.Count == 0 || (neighbours is null && kindContext is null && printedPlatforms is null))
        {
            return ranked.ToList();
        }

        double NeighbourBonus(ScoredRelease entry) =>
            neighbours is not null && workIdsByKey!.TryGetValue(entry.Release.Key, out var workId) && neighbours.Contains(workId) ? ContextBias : 0;

        boosted = ranked.Count(entry => NeighbourBonus(entry) > 0);
        var neighbourOrder = Ordered(ranked, NeighbourBonus);
        double KindBonus(ScoredRelease entry) => kindContext is { } kind && Identify.KindContext.InFamily(entry.Release.Kind, kind) ? KindBias : 0;

        var kindOrder = neighbourOrder;
        if (kindContext is not null)
        {
            kindOrder = Ordered(ranked, entry => NeighbourBonus(entry) + KindBonus(entry));
            kindMoved = !SameOffer(kindOrder, neighbourOrder);
        }

        if (printedPlatforms is null)
        {
            return kindOrder;
        }

        bool OnPrinted(ScoredRelease entry) => PlatformNames.Canonicalize(entry.Release.Platform) is { } platform && printedPlatforms.Contains(platform);
        var order = Ordered(ranked, entry => NeighbourBonus(entry) + KindBonus(entry) + (OnPrinted(entry) ? PlatformBias : 0), OnPrinted);
        platformMoved = !SameOffer(order, kindOrder);
        return order;
    }

    private static bool SameOffer(List<ScoredRelease> one, List<ScoredRelease> other) =>
        one.Take(Alternatives).Select(entry => entry.Release.Key).SequenceEqual(other.Take(Alternatives).Select(entry => entry.Release.Key));

    /// <summary>
    /// How far below the third release of one work a release of another kind may score and still take its place, in score units:
    /// the same hair the kind ordering settles (<see cref="KindBias"/>), because this is the same close call seen from the other
    /// side. A read with only a title compared scores every same-titled release the same, so in practice these are ties.
    /// </summary>
    public const double LevelScore = KindBias;

    /// <summary>
    /// The order with the three offered never three releases of one work while a same-titled release of another kind scores level
    /// with the third of them: on a shelf of tapes three editions of the same-named novel shut the film out of the list the person
    /// picks from. The level release takes the third slot and the edition it displaced slides to
    /// fourth; nothing else moves, no score changes, and the verdict is the scorer's. One work is one kind, title and set of
    /// creators, so three editions of a novel are one and a same-titled film is another, while two same-titled novels by different
    /// authors are two works and both stay offered. The release the scorer ranked best is never the one displaced: at worst it
    /// slides to third (<see cref="Ordered"/>) and it stays selectable. <paramref name="prefer"/> is the kind the offer makes room
    /// for when something says which one that is (the read's own kind, else the snap's): on a shelf of films a same-titled novel
    /// never takes a slot from the film, which is the whole point of knowing the shelf. With no kind to prefer, any other kind
    /// will do. <paramref name="varied"/> says the offer changed. Pure.
    /// </summary>
    private static List<ScoredRelease> Varied(List<ScoredRelease> order, string bestKey, WorkKind? prefer, out bool varied)
    {
        varied = false;
        if (order.Count <= Alternatives)
        {
            return order;
        }

        var third = order[Alternatives - 1];
        var work = WorkOf(order[0].Release);
        if (third.Release.Key == bestKey || order.Take(Alternatives).Any(entry => !string.Equals(WorkOf(entry.Release), work, StringComparison.Ordinal)))
        {
            return order;
        }

        var level = order.Skip(Alternatives).FirstOrDefault(entry =>
            entry.Release.Kind != order[0].Release.Kind
            && (prefer is not { } kind || Identify.KindContext.InFamily(entry.Release.Kind, kind))
            && SameTitle(entry.Release, third.Release)
            && Math.Round(third.Score - entry.Score, 9) <= LevelScore);
        if (level is null)
        {
            return order;
        }

        varied = true;
        var withLevel = order.Where(entry => entry.Release.Key != level.Release.Key).ToList();
        withLevel.Insert(Alternatives - 1, level);
        return withLevel;
    }

    /// <summary>
    /// The work a release belongs to, for the offer: its kind, its normalised title and its creators, never its year or format, so
    /// three editions of one novel are one work. A release that names no creator is a work of its own and groups with nothing: with
    /// no creator there is nothing to say that two same-titled films are the same film, and the film catalogues often give none.
    /// </summary>
    private static string WorkOf(CandidateRelease release) =>
        release.Creators.Count == 0
            ? $"{release.Kind}|{release.Key}"
            : $"{release.Kind}|{CatalogProjection.DuplicateKey(release.Title, null, null, release.Creators)}";

    private static bool SameTitle(CandidateRelease one, CandidateRelease other) =>
        string.Equals(TitleNormalizer.Normalize(one.Title), TitleNormalizer.Normalize(other.Title), StringComparison.Ordinal);

    private static List<ScoredRelease> Ordered(IReadOnlyList<ScoredRelease> ranked, Func<ScoredRelease, double> bonus, Func<ScoredRelease, bool>? first = null)
    {
        // The sort is stable, so releases level after the bonuses keep the scorer's order, except that those `first` names go before the rest.
        var order = ranked.OrderByDescending(entry => Math.Round(entry.Score + bonus(entry), 9)).ThenByDescending(entry => first?.Invoke(entry) == true).ToList();

        // The unbiased best stays selectable whatever the bonuses say: at worst it slides to third.
        var best = ranked[0].Release.Key;
        if (order.FindIndex(entry => entry.Release.Key == best) > Alternatives - 1)
        {
            order.RemoveAll(entry => entry.Release.Key == best);
            order.Insert(Alternatives - 1, ranked[0]);
        }

        return order;
    }

    private sealed record Attempt(IReadOnlyList<ProviderRelease> Found, bool Failed);

    private async Task<Attempt> AskAsync(
        ICatalogProvider provider, CatalogQuery query, List<TraceStep> steps, CancellationToken callerToken, CancellationToken budget)
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = "miss";
        var failed = false;
        IReadOnlyList<ProviderRelease> found = [];
        try
        {
            // An adapter that cannot reach its provider answers "nothing" without throwing; the report tells that from "not
            // known". One report per call: the providers are asked at the same time, and each must hear only its own failures.
            using var report = ProviderCalls.Observe();
            found = await provider.SearchAsync(query, budget);
            failed = report.Failed;
            outcome = failed ? "failed" : found.Count > 0 ? "hit" : "miss";
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A provider may fail in any way; none of them may fail the search.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.LogWarning("Provider {Provider} failed ({Failure}) during a search.", provider.Name, exception.GetType().Name);
            outcome = "failed";
            failed = true;
        }

        lock (steps)
        {
            steps.Add(new TraceStep(provider.Name, outcome, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds));
        }

        return new Attempt(found, failed);
    }
}

/// <summary>
/// Use case: search again for one scanned item with the person's own words (for a code nobody knew, or a wrong match). The
/// item goes back to "pick one" with what was found; nothing is decided for the person.
/// </summary>
public static class SearchForCandidate
{
    public const int MaxTextLength = 200;

    /// <summary>The most neighbour works a search may carry. A segment holds at most 40 items, so this never binds a real one.</summary>
    public const int MaxContextWorkIds = 40;

    public sealed record Command(Guid SessionId, Guid CandidateId, string? Text, IReadOnlyList<Guid>? ContextWorkIds = null);

    public sealed class Handler(
        IAppDbContext db, ICurrentUser currentUser, ISessionLock sessionLock, CandidateResolver resolver, TextSearchResolver search)
    {
        public async Task<Result<CandidateDto>> HandleAsync(Command command, CancellationToken cancellationToken)
        {
            var text = command.Text?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                return ScanningErrors.Invalid("scan.text_required", "Type what to search for.", "text");
            }

            if (text.Length > MaxTextLength)
            {
                return ScanningErrors.Invalid("scan.text_too_long", $"Search text can be at most {MaxTextLength} characters.", "text");
            }

            if (command.ContextWorkIds is { } context)
            {
                if (context.Any(id => id == Guid.Empty))
                {
                    return ScanningErrors.Invalid("scan.context_invalid", "Every context work id must be a real id.", "contextWorkIds");
                }

                if (context.Count > MaxContextWorkIds)
                {
                    return ScanningErrors.Invalid(
                        "scan.context_too_many", $"A search carries at most {MaxContextWorkIds} context works.", "contextWorkIds");
                }
            }

            if (await ScanSessions.FindMineAsync(db, currentUser, command.SessionId, cancellationToken) is not { } session)
            {
                return ScanningErrors.SessionNotFound;
            }

            var candidate = await db.ScanCandidates.FirstOrDefaultAsync(
                c => c.SessionId == session.Id && c.Id == command.CandidateId, cancellationToken);
            if (candidate is null)
            {
                return ScanningErrors.CandidateNotFound;
            }

            if (session.Status != ScanSessionStatus.Open)
            {
                return ScanningErrors.SessionClosed;
            }

            if (candidate.AutoCommittedItemIds is { Length: > 0 })
            {
                return ScanningErrors.AutoCommitted;
            }

            var started = Stopwatch.GetTimestamp();
            var found = await search.SearchAsync(
                text, candidate.EditedFormat, candidate.EditedPlatform, candidate.EditedEdition, command.ContextWorkIds, cancellationToken);

            // On a cover shot the server has read, a searched row is the person's: it stands, and the rule runs again. The lock is taken only
            // now, never across the providers' call above.
            var shot = await CoverSettle.ShotOfAsync(db, session.Id, candidate.Id, cancellationToken);
            await using var held = shot is null ? null : await sessionLock.AcquireAsync(session.Id, cancellationToken);
            var cover = await CoverSettle.ReadShotAsync(db, session.Id, shot, cancellationToken);
            if (shot is not null)
            {
                await db.ScanCandidates.Entry(candidate).ReloadAsync(cancellationToken); // what another request did meanwhile
                var status = await db.ScanSessions.AsNoTracking().Where(s => s.Id == session.Id).Select(s => s.Status).SingleAsync(cancellationToken);
                if (status != ScanSessionStatus.Open)
                {
                    return ScanningErrors.SessionClosed;
                }

                if (candidate.AutoCommittedItemIds is { Length: > 0 })
                {
                    return ScanningErrors.AutoCommitted;
                }
            }

            if (cover is not null)
            {
                CoverSettle.TakeForThePerson(candidate);
                if (ShelfSnapSettle.IsSkipped(candidate))
                {
                    candidate.Decision = CandidateDecision.Undecided; // the server's skip goes; only the person's own rejection stays
                }
            }

            await resolver.ApplyAsync(session.LibraryId, candidate, found, cancellationToken);
            resolver.SetVisibleText(candidate, text);

            // Fallback (d) fired: mark the trace, so evals can audit fallback usage per candidate. Unknown context ids simply
            // match nothing — the bias degrades to a plain search, never an error, never a filter.
            var trace = CandidateJson.ReadTrace(candidate.TraceJson);
            candidate.TraceJson = CandidateJson.Serialize(trace with
            {
                Steps =
                [
                    .. trace.Steps,
                    new TraceStep("search", command.ContextWorkIds is { Count: > 0 } ? "biased" : "plain", (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds),
                ],
            });

            if (cover is not null)
            {
                await CoverSettle.AfterPersonAsync(db, cover, cancellationToken);
            }

            await db.SaveChangesAsync(cancellationToken);
            return (await CandidateProjection.ToDtosAsync(db, [candidate], cancellationToken))[0];
        }
    }
}
