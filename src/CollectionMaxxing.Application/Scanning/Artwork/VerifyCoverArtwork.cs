using System.Diagnostics;
using System.Security.Cryptography;
using CollectionMaxxing.Application.Catalog;
using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Application.Scanning.Photo;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Common;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CollectionMaxxing.Application.Scanning.Artwork;

/// <summary>
/// Use case: the phone posts a cover capture for an undecided close call, and the server compares it against each
/// alternative's cover image (docs/02, #438 stage 2). The alternatives are re-ranked by the combined text + visual
/// score; when the top cover is a clear visual match with a clear margin it is preselected for Review, which shows it
/// checked — the person can still pick another. The capture is verified and discarded, never stored.
/// Posting again re-verifies and replaces the earlier scores.
/// </summary>
/// <remarks>
/// The session lock is never held across the slow part: the candidate is snapshotted, the covers are fetched and
/// compared without the lock, and the answer lands on a row read fresh under the lock. Anything that changed meanwhile
/// (a re-resolve, a decision, a closed session) is refused instead of overwritten.
/// </remarks>
public static class VerifyCoverArtwork
{
    public sealed record Command(Guid SessionId, Guid CandidateId, ReadOnlyMemory<byte> Capture, CoverQuad? Quad);

    /// <summary>How long the larger picture is waited for, so a slow host never holds up the stored address's own.</summary>
    private static readonly TimeSpan LargerPictureTimeout = TimeSpan.FromSeconds(4);

    public sealed class Handler(
        IAppDbContext db,
        ICurrentUser currentUser,
        ISessionLock sessionLock,
        ICoverFetcher covers,
        ICoverStore coverStore,
        ICoverVerifier verifier,
        IOptionsMonitor<ScoringOptions> scoring,
        TimeProvider clock)
    {
        public async Task<Result<CandidateDto>> HandleAsync(Command command, CancellationToken cancellationToken)
        {
            if (CoverQuad.Validate(command.Quad) is { } invalid)
            {
                return invalid;
            }

            if (await ScanSessions.FindMineAsync(db, currentUser, command.SessionId, cancellationToken) is not { } session)
            {
                return ScanningErrors.SessionNotFound;
            }

            // Detached on purpose: the write below reads the row fresh under the lock, so this snapshot can be told from it.
            var snapshot = await db.ScanCandidates.AsNoTracking()
                .FirstOrDefaultAsync(c => c.SessionId == session.Id && c.Id == command.CandidateId, cancellationToken);
            if (snapshot is null)
            {
                return ScanningErrors.CandidateNotFound;
            }

            if (session.Status != ScanSessionStatus.Open)
            {
                return ScanningErrors.SessionClosed;
            }

            if (Refuse(snapshot) is { } refused)
            {
                return refused;
            }

            var cleaned = JpegSanitizer.Clean(command.Capture.Span);
            if (!cleaned.IsSuccess)
            {
                return cleaned.Error!;
            }

            var alternatives = CandidateJson.ReadAlternatives(snapshot.AlternativesJson);
            if (alternatives.Count == 0)
            {
                return CoverVerifyErrors.NoCovers;
            }

            var started = Stopwatch.GetTimestamp();
            var releases = OnePerRelease(alternatives);
            var attempts = await CompareAllAsync(command.Quad, cleaned.Value.Bytes, releases, cancellationToken);
            var compared = attempts.Where(a => a.Comparison is not null).ToList();
            if (compared.Count == 0)
            {
                // Nothing had a cover at all, or everything that did failed transiently: only the second is worth retrying.
                return attempts.All(a => a.Failure is CoverVerification.NoCover or CoverVerification.CoverTooSmall)
                    ? CoverVerifyErrors.NoCovers
                    : CoverVerifyErrors.Unavailable;
            }

            var options = scoring.CurrentValue.CoverVerify;
            var (ranked, preselected) = Rank(compared, releases.Count, options);
            if (preselected is { } leader
                && await CompareDoubtedAgainAsync(command.Quad, cleaned.Value.Bytes, compared, leader, options, cancellationToken))
            {
                (ranked, preselected) = Rank(compared, releases.Count, options);
            }

            if (preselected is { } top && SharesPicture(top, compared))
            {
                preselected = null;
            }

            var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

            await using (await sessionLock.AcquireAsync(session.Id, cancellationToken))
            {
                // The session may have been closed while the covers were compared.
                var status = await db.ScanSessions.AsNoTracking().Where(s => s.Id == session.Id).Select(s => s.Status).SingleAsync(cancellationToken);
                if (status != ScanSessionStatus.Open)
                {
                    return ScanningErrors.SessionClosed;
                }

                var candidate = await db.ScanCandidates
                    .FirstOrDefaultAsync(c => c.SessionId == session.Id && c.Id == command.CandidateId, cancellationToken);
                if (candidate is null)
                {
                    return ScanningErrors.CandidateNotFound;
                }

                if (Refuse(candidate) is { } changed)
                {
                    return changed;
                }

                if (candidate.AlternativesJson != snapshot.AlternativesJson)
                {
                    return CoverVerifyErrors.Changed;
                }

                WriteAnswer(candidate, alternatives, ranked, attempts, preselected, elapsed);
                await db.SaveChangesAsync(cancellationToken);
                return (await CandidateProjection.ToDtosAsync(db, [candidate], cancellationToken))[0];
            }
        }

        /// <summary>Why the row cannot be verified, or null when it can: decided, auto-added, settled, or no close call.</summary>
        private static DomainError? Refuse(ScanCandidate candidate)
        {
            if (candidate.AutoCommittedItemIds is { Length: > 0 })
            {
                return ScanningErrors.AutoCommitted;
            }

            var trace = CandidateJson.ReadTrace(candidate.TraceJson);
            var alternatives = CandidateJson.ReadAlternatives(candidate.AlternativesJson);
            if (ArtworkLinks.IsDecidedByPerson(candidate, alternatives, trace))
            {
                return ArtworkErrors.Decided;
            }

            if (candidate.Resolution != CandidateResolution.Ambiguous)
            {
                return CoverVerifyErrors.NotNeeded;
            }

            // A close call the server flagged for artwork (a spine never is: it has no cover to compare), one whose
            // on-device artwork ran but could not settle it (a recorded artwork step on this still-ambiguous row — a
            // spine or barcode never records one, so they stay refused), or one already cover-verified and being
            // corrected. Anything else was settled without pictures.
            var alreadyCompared = trace.Steps.Any(s => s.Provider == CoverVerification.StepName);
            var artCompared = trace.Steps.Any(s => s.Provider == ScoreCandidateArtwork.StepName);
            return trace.NeedsArt || artCompared || alreadyCompared ? null : CoverVerifyErrors.NotNeeded;
        }

        /// <summary>
        /// The releases the list names, each once: two entries can name the same one (a provider result pointed at a
        /// release the catalogue already holds, #514). The entry that names a cover address stands for the release.
        /// </summary>
        private static List<StoredAlternative> OnePerRelease(IReadOnlyList<StoredAlternative> alternatives) =>
            alternatives
                .GroupBy(a => a.ReleaseId)
                .Select(same => (same.FirstOrDefault(a => IsAbsoluteHttp(a.CoverUrl)) ?? same.First()) with { Score = same.Max(a => a.Score) })
                .ToList();

        private static (IReadOnlyList<CoverVerification.RankedCover> Ranked, Guid? Preselected) Rank(
            IReadOnlyList<Attempt> compared, int alternatives, CoverVerifyOptions options) =>
            CoverVerification.Rank(
                compared.Select(c => (c.Alternative.ReleaseId, c.Alternative.Score, c.Comparison!.Inliers)).ToList(),
                alternatives,
                options,
                compared.ToDictionary(c => c.Alternative.ReleaseId, c => c.Comparison!.CoverWidth));

        /// <summary>
        /// SIFT can miss a cover once: the same pair has answered 0 and then 121. So before <paramref name="leader"/>
        /// is picked, each other cover that read as no match is compared once more, side by side, and keeps the higher
        /// count. True when a count went up.
        /// </summary>
        private async Task<bool> CompareDoubtedAgainAsync(
            CoverQuad? quad, byte[] capture, List<Attempt> compared, Guid leader, CoverVerifyOptions options, CancellationToken cancellationToken)
        {
            var doubted = compared
                .Where(a => a.Alternative.ReleaseId != leader && a.Comparison!.Inliers <= options.WeakInliers)
                .ToList();
            var again = await Task.WhenAll(doubted.Select(a => CompareOneAsync(quad, capture, a.Alternative, a.Cover!, a.Marks, cancellationToken)));
            var raised = false;
            foreach (var (first, second) in doubted.Zip(again))
            {
                if (second.Comparison is { } comparison && comparison.Inliers > first.Comparison!.Inliers)
                {
                    compared[compared.IndexOf(first)] = second;
                    raised = true;
                }
            }

            return raised;
        }

        /// <summary>
        /// One release's comparison. <paramref name="Marks"/> name the pictures it was read from: their addresses
        /// without the size, and their bytes.
        /// </summary>
        private sealed record Attempt(
            StoredAlternative Alternative, CoverComparison? Comparison, string? Failure, IReadOnlyList<string> Marks, byte[]? Cover = null);

        /// <summary>A cover as read for comparing, or why there is none, and what names the pictures behind it.</summary>
        private sealed record CoverRead(byte[]? Bytes, string? Failure, IReadOnlyList<string> Marks);

        /// <summary>
        /// Whether another alternative shows the picked one's picture. The inliers of one picture move from run to run,
        /// so no score between the two means anything.
        /// </summary>
        private static bool SharesPicture(Guid releaseId, IReadOnlyList<Attempt> compared)
        {
            var mine = compared.First(a => a.Alternative.ReleaseId == releaseId).Marks;
            return compared.Any(a => a.Alternative.ReleaseId != releaseId && a.Marks.Intersect(mine).Any());
        }

        private static string AddressMark(string address) => "at:" + ComparisonCover.PictureKey(address);

        private static string BytesMark(ReadOnlySpan<byte> picture) => "is:" + Convert.ToHexString(SHA256.HashData(picture));

        /// <summary>
        /// Where an alternative's cover comes from: a provider download, a stored blob (with the address it was
        /// downloaded from, when it has one), or nowhere.
        /// </summary>
        private sealed record CoverSource(string? FetchUrl, string? BlobPath, string? Missing, string? SourceUrl = null);

        private async Task<List<Attempt>> CompareAllAsync(
            CoverQuad? quad, byte[] capture, List<StoredAlternative> releases, CancellationToken cancellationToken)
        {
            // The sources resolve one at a time: they touch the database, which answers one caller at a time. Only the
            // downloads, reads and comparisons below run side by side.
            var sources = new List<(StoredAlternative Alternative, CoverSource Source)>(releases.Count);
            foreach (var alternative in releases)
            {
                sources.Add((alternative, await ResolveSourceAsync(alternative, cancellationToken)));
            }

            var tasks = sources.Select(s => AttemptAsync(quad, capture, s.Alternative, s.Source, cancellationToken));
            return (await Task.WhenAll(tasks)).ToList();
        }

        /// <summary>
        /// Where the alternative's cover lives: a provider cover by its URL, a catalogue release's stored one by release
        /// id (its <c>/media</c> URL is for serving, not fetching), else the provider address saved on the release — the
        /// one the answer shows for a release whose cover was never stored (#961) — or nowhere.
        /// </summary>
        private async Task<CoverSource> ResolveSourceAsync(StoredAlternative alternative, CancellationToken cancellationToken)
        {
            if (IsAbsoluteHttp(alternative.CoverUrl))
            {
                return new CoverSource(alternative.CoverUrl, null, null);
            }

            var release = await db.Releases.Where(r => r.Id == alternative.ReleaseId)
                .Select(r => new { r.CoverAssetId, r.ProviderPayloadsJson })
                .SingleOrDefaultAsync(cancellationToken);
            var asset = release?.CoverAssetId is not { } assetId
                ? null
                : await db.Assets.Where(a => a.Id == assetId).Select(a => new { a.BlobPath, a.SourceUrl }).SingleOrDefaultAsync(cancellationToken);
            if (asset?.BlobPath is { } blobPath)
            {
                return new CoverSource(null, blobPath, null, asset.SourceUrl);
            }

            var saved = CoverOutcome.CoverUrlOf(release?.ProviderPayloadsJson);
            return IsAbsoluteHttp(saved)
                ? new CoverSource(saved, null, null)
                : new CoverSource(null, null, CoverVerification.NoCover);
        }

        private async Task<Attempt> AttemptAsync(
            CoverQuad? quad, byte[] capture, StoredAlternative alternative, CoverSource source, CancellationToken cancellationToken)
        {
            var (bytes, failure, marks) = await CoverBytesAsync(source, cancellationToken);
            return bytes is null
                ? new Attempt(alternative, null, failure!, marks)
                : await CompareOneAsync(quad, capture, alternative, bytes, marks, cancellationToken);
        }

        /// <summary>One comparison of a cover already read; a failure is recorded, not thrown.</summary>
        private async Task<Attempt> CompareOneAsync(
            CoverQuad? quad, byte[] capture, StoredAlternative alternative, byte[] bytes, IReadOnlyList<string> marks,
            CancellationToken cancellationToken)
        {
            try
            {
                var comparison = await verifier.CompareAsync(capture, bytes, quad, cancellationToken);
                return comparison.CoverTooSmall
                    ? new Attempt(alternative, null, CoverVerification.CoverTooSmall, marks)
                    : new Attempt(alternative, comparison, null, marks, bytes);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // One unreadable cover must not fail the verification of the rest.
            catch (Exception)
#pragma warning restore CA1031
            {
                return new Attempt(alternative, null, CoverVerification.CompareFailed, marks);
            }
        }

        /// <summary>
        /// The cover bytes from a resolved source. A provider's "not available" notice is no cover, however it arrived.
        /// </summary>
        private async Task<CoverRead> CoverBytesAsync(CoverSource source, CancellationToken cancellationToken)
        {
            if (source.Missing is not null)
            {
                return new CoverRead(null, source.Missing, []);
            }

            var read = source.FetchUrl is not null
                ? await DownloadAsync(source.FetchUrl, cancellationToken)
                : await StoredAsync(source, cancellationToken);
            return read.Bytes is not null && ComparisonCover.IsPlaceholder(read.Bytes)
                ? new CoverRead(null, CoverVerification.NoCover, read.Marks)
                : read;
        }

        /// <summary>The larger picture, or null when it cannot be had in <see cref="LargerPictureTimeout"/>.</summary>
        private async Task<FetchedCover?> LargerAsync(string address, CancellationToken cancellationToken)
        {
            using var limit = new CancellationTokenSource(LargerPictureTimeout, clock);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
            try
            {
                return (await covers.FetchAsync(address, either.Token)).Cover;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        /// <summary>
        /// The picture at the address, or the larger one the host has of it (#961). Both are asked for at once, so the
        /// larger adds no waiting, and it is taken only when it holds up against the stored address's own picture.
        /// </summary>
        private async Task<CoverRead> DownloadAsync(string url, CancellationToken cancellationToken)
        {
            var larger = ComparisonCover.AddressFor(url);
            var asStored = covers.FetchAsync(url, cancellationToken);
            var asLarger = larger == url ? Task.FromResult<FetchedCover?>(null) : LargerAsync(larger, cancellationToken);
            await Task.WhenAll(asStored, asLarger);

            var stored = await asStored;
            if (stored.Cover is null)
            {
                return new CoverRead(null, stored.FailureReason ?? CoverFailure.FetchFailed, [AddressMark(url)]);
            }

            var small = stored.Cover.Bytes.ToArray();
            var big = await asLarger;
            var used = big is not null && ComparisonCover.IsBetter(small, big.Bytes.Span) ? big.Bytes.ToArray() : small;
            return new CoverRead(used, null, [AddressMark(url), BytesMark(small), BytesMark(used)]);
        }

        /// <summary>
        /// The stored file, read whole: blobs are server-written and were size-bounded when stored. One saved from a
        /// small address is too narrow to compare, so the larger picture from its source is used where that holds up.
        /// The file itself is left as it is.
        /// </summary>
        private async Task<CoverRead> StoredAsync(CoverSource source, CancellationToken cancellationToken)
        {
            await using var stream = await coverStore.OpenReadAsync(source.BlobPath!, cancellationToken);
            if (stream is null)
            {
                return new CoverRead(null, CoverFailure.FetchFailed, []);
            }

            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken);
            var file = buffer.ToArray();

            if (source.SourceUrl is { } origin
                && ComparisonCover.SizeOf(file) is { Width: < CoverVerification.MinCoverWidth }
                && ComparisonCover.AddressFor(origin) is var larger && larger != origin
                && await LargerAsync(larger, cancellationToken) is { } big
                && ComparisonCover.IsBetter(file, big.Bytes.Span))
            {
                var used = big.Bytes.ToArray();
                return new CoverRead(used, null, [AddressMark(origin), BytesMark(file), BytesMark(used)]);
            }

            return new CoverRead(file, null, source.SourceUrl is { } from ? [AddressMark(from), BytesMark(file)] : [BytesMark(file)]);
        }

        private static bool IsAbsoluteHttp(string? url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var absolute)
            && (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps);

        private static void WriteAnswer(
            ScanCandidate candidate,
            IReadOnlyList<StoredAlternative> alternatives,
            IReadOnlyList<CoverVerification.RankedCover> ranked,
            IReadOnlyList<Attempt> attempts,
            Guid? preselected,
            long elapsedMs)
        {
            var failures = attempts.Where(a => a.Comparison is null).ToDictionary(a => a.Alternative.ReleaseId, a => a.Failure!);
            var scores = ranked.ToDictionary(r => r.ReleaseId);

            // Compared covers best first, then whatever could not be compared in its old order; every entry keeps its
            // text score, and every release gets one score row so a wrong pick can be diagnosed later.
            var reordered = ranked.SelectMany(r => alternatives.Where(a => a.ReleaseId == r.ReleaseId))
                .Concat(alternatives.Where(a => !scores.ContainsKey(a.ReleaseId)))
                .ToList();
            candidate.AlternativesJson = CandidateJson.Serialize(reordered);

            var coverScores = reordered.DistinctBy(a => a.ReleaseId).Select(a =>
                scores.TryGetValue(a.ReleaseId, out var r)
                    ? new CoverScore(a.ReleaseId, r.Inliers, r.Visual, r.Combined, null)
                    : new CoverScore(a.ReleaseId, null, null, null, failures.GetValueOrDefault(a.ReleaseId, CoverVerification.NoCover))).ToList();

            var trace = CandidateJson.ReadTrace(candidate.TraceJson);
            var steps = trace.Steps.Where(s => s.Provider != CoverVerification.StepName).ToList();
            steps.Add(new TraceStep(
                CoverVerification.StepName, preselected is null ? "ranked" : "preselected", elapsedMs, ranked[0].Combined));
            candidate.TraceJson = CandidateJson.Serialize(trace with
            {
                Steps = steps,
                CoverScores = coverScores,
                CoverPick = preselected is { } pick ? new StoredCoverPick(pick, CoverVerification.PreselectReason) : null,
            });
        }
    }
}
