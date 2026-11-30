using CollectionMaxxing.Application.Audit;
using CollectionMaxxing.Application.Catalog;
using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Application.Libraries.Members;
using CollectionMaxxing.Application.Scanning;
using CollectionMaxxing.Application.Scanning.Learning;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Common;
using CollectionMaxxing.Domain.Identifiers;
using CollectionMaxxing.Domain.Items;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Application.Items;

/// <summary>Use case: swap an item's release and keep everything else (condition, location, notes, tags).</summary>
public static class RematchItem
{
    public sealed record Command(Guid LibraryId, Guid Id, Guid? ReleaseId);

    public sealed class Handler(IAppDbContext db, TimeProvider clock, IUserDirectory? users = null)
    {
        public async Task<Result<Versioned<ItemDto>>> HandleAsync(Command command, CancellationToken cancellationToken)
        {
            if (command.ReleaseId is not { } releaseId)
            {
                return ItemErrors.Invalid("item.release_required", "Say which release to switch to.", "releaseId");
            }

            var item = await db.Items.FirstOrDefaultAsync(
                i => i.LibraryId == command.LibraryId && i.Id == command.Id && i.DeletedAt == null, cancellationToken);
            if (item is null)
            {
                return ItemErrors.NotFound;
            }

            // A private release of another library looks exactly like one that doesn't exist.
            if (!await ItemProjection.CanUseReleaseAsync(db, command.LibraryId, releaseId, cancellationToken))
            {
                return ItemErrors.ReleaseNotFound;
            }

            item.ReleaseId = releaseId;
            return await SaveAndProjectAsync(db, clock, users, command.LibraryId, item, cancellationToken);
        }
    }

    /// <summary>
    /// Use case: verify an item's edition from its barcode (docs/16 §11). A barcode of the item's own work swaps the
    /// release in place — copies, location, notes and lending stay — verifies the edition and teaches the catalogue;
    /// a barcode of anything else is refused naming the owning title, and nothing changes.
    /// </summary>
    public static class UpgradeFromBarcode
    {
        public sealed record Command(Guid LibraryId, Guid Id, string Barcode);

        public sealed class Handler(
            IAppDbContext db,
            TimeProvider clock,
            CandidateResolver candidates,
            BarcodeResolver external,
            ReleaseStore releases,
            BarcodeLearner learner,
            IUserDirectory? users = null)
        {
            public async Task<Result<Versioned<ItemDto>>> HandleAsync(Command command, CancellationToken cancellationToken)
            {
                var item = await db.Items.FirstOrDefaultAsync(
                    i => i.LibraryId == command.LibraryId && i.Id == command.Id && i.DeletedAt == null, cancellationToken);
                if (item is null)
                {
                    return ItemErrors.NotFound;
                }

                if (!Identifier.TryParse(command.Barcode, out var id))
                {
                    return ItemErrors.Invalid("item.barcode_invalid", "That code couldn't be read. Scan it again.", "barcode");
                }

                var resolved = await ResolveAsync(command.LibraryId, id, cancellationToken);
                if (!resolved.IsSuccess)
                {
                    return resolved.Error!;
                }

                var releaseId = resolved.Value;

                // Through the tracker: a release the providers just named exists only in this unit of work until the save
                // below. A private release of another library looks exactly like one that doesn't exist.
                var next = await ItemProjection.LoadReleaseWithWorkAsync(db, releaseId, cancellationToken);
                if (next is null || (next.Release.OwnerLibraryId is not null && next.Release.OwnerLibraryId != command.LibraryId))
                {
                    return ItemErrors.ReleaseNotFound;
                }

                var current = await ItemProjection.LoadReleaseWithWorkAsync(db, item.ReleaseId, cancellationToken);
                if (current is null)
                {
                    return ItemErrors.ReleaseNotFound;
                }

                if (current.Work.Id != next.Work.Id)
                {
                    return new DomainError(
                        ErrorKind.Conflict,
                        "item.barcode_other_work",
                        $"That barcode belongs to {TitleCaser.ToTitleCase(next.Work.Title)}.");
                }

                item.ReleaseId = releaseId;
                item.EditionVerified = true;
                await learner.LearnAsync(command.LibraryId, releaseId, id, cancellationToken);
                return await SaveAndProjectAsync(db, clock, users, command.LibraryId, item, cancellationToken);
            }

            /// <summary>
            /// The release the barcode names: the catalogue first (a known code spends no provider call), then the
            /// providers. Barcode-proof means exactly one release, the T0 bar: a shared barcode or a close call is
            /// refused rather than guessed at.
            /// </summary>
            private async Task<Result<Guid>> ResolveAsync(Guid libraryId, Identifier id, CancellationToken cancellationToken)
            {
                var local = await candidates.FindLocalAsync(libraryId, [id], cancellationToken);
                if (local.TryGetValue(id.Value, out var releaseIds))
                {
                    return releaseIds.Count == 1
                        ? releaseIds[0]
                        : new DomainError(
                            ErrorKind.Conflict,
                            "item.barcode_ambiguous",
                            "That barcode matches several editions, so it can't verify this one on its own.");
                }

                var answer = await external.ResolveAsync(id, cancellationToken);
                if (answer.Verdict == ResolutionVerdict.Pending)
                {
                    return new DomainError(
                        ErrorKind.Conflict, "item.barcode_pending", "The catalog couldn't answer in time. Scan it again.");
                }

                if (answer.Verdict == ResolutionVerdict.NotFound)
                {
                    return new DomainError(ErrorKind.NotFound, "item.barcode_not_found", "No edition has that barcode yet.");
                }

                if (answer.Verdict != ResolutionVerdict.Matched || answer.Options.Count != 1)
                {
                    return new DomainError(
                        ErrorKind.Conflict,
                        "item.barcode_ambiguous",
                        "That barcode matches several editions, so it can't verify this one on its own.");
                }

                var option = answer.Options[0];
                return option.LocalReleaseId
                    ?? (await releases.EnsureAsync(option.Provider!, libraryId, cancellationToken)).Id;
            }
        }
    }

    /// <summary>
    /// Use case: change an owned item's format, platform or edition (issue #897). The item moves to the release of the same
    /// work that has them: an existing sibling, else a release the library keeps for itself. Its cover choice, photo and
    /// every other field stay; its edition is no longer verified; its feature print follows it. Nothing is merged: copies
    /// of that release the library already holds stay separate items, and the answer says how many there are.
    /// A field left out (or a blank platform) stays as the release has it.
    /// </summary>
    public static class ChangeEdition
    {
        /// <summary>The release column's width.</summary>
        public const int MaxEditionLength = 200;

        public sealed record Command(Guid LibraryId, Guid Id, string? IfMatch, ReleaseFormat? Format, string? Platform, string? Edition);

        public sealed class Handler(
            IAppDbContext db, TimeProvider clock, EditionReleases releases, IAuditLog audit, IUserDirectory? users = null)
        {
            public async Task<Result<Versioned<ItemDto>>> HandleAsync(Command command, CancellationToken cancellationToken)
            {
                var item = await db.Items.FirstOrDefaultAsync(
                    i => i.LibraryId == command.LibraryId && i.Id == command.Id && i.DeletedAt == null, cancellationToken);
                if (item is null)
                {
                    return ItemErrors.NotFound;
                }

                if (!ItemVersion.Matches(command.IfMatch, item.Version))
                {
                    return ItemErrors.PreconditionFailed;
                }

                var current = await ItemProjection.LoadReleaseWithWorkAsync(db, item.ReleaseId, cancellationToken);
                if (current is null)
                {
                    return ItemErrors.ReleaseNotFound;
                }

                var origin = current.Release;
                var format = command.Format ?? origin.Format;
                if (format != origin.Format && !ReleaseFormats.Fits(format, current.Work.Kind))
                {
                    return ItemErrors.Invalid(
                        "item.format_does_not_fit", $"A {current.Work.Kind.ToString().ToLowerInvariant()} doesn't come in that format.", "format");
                }

                if (command.Edition?.Trim().Length > MaxEditionLength)
                {
                    return ItemErrors.Invalid("item.edition_too_long", $"An edition can be at most {MaxEditionLength} characters.", "edition");
                }

                var platformId = origin.PlatformId;
                if (!string.IsNullOrWhiteSpace(command.Platform))
                {
                    var platforms = await db.Platforms.AsNoTracking().ToListAsync(cancellationToken);
                    if (EditionReleases.PlatformOf(platforms, command.Platform) is not { } named)
                    {
                        return ItemErrors.Invalid("item.platform_unknown", "That platform isn't in the catalog.", "platform");
                    }

                    if (current.Work.Kind != WorkKind.Game)
                    {
                        return ItemErrors.Invalid("item.platform_not_for_kind", "Only games have a platform.", "platform");
                    }

                    platformId = named;
                }

                var edition = command.Edition ?? origin.Edition;
                if (format == origin.Format && platformId == origin.PlatformId && EditionReleases.SameEdition(edition, origin.Edition))
                {
                    return await AnswerAsync(item, cancellationToken); // nothing changes: nothing is written
                }

                var now = clock.GetUtcNow();
                var targetId = await releases.FindOrAddAsync(origin, format, platformId, edition, command.LibraryId, null, now, cancellationToken);
                if (targetId == item.ReleaseId)
                {
                    return await AnswerAsync(item, cancellationToken);
                }

                var oldReleaseId = item.ReleaseId;
                item.ReleaseId = targetId;
                item.EditionVerified = false;
                item.UpdatedAt = now;

                // The print is the same picture of the same copy: it points at the new release so art matching keeps working.
                // Its release id can't be changed in place, so the row is replaced. A print the item already has there stays.
                var prints = await db.ItemFeaturePrints.Where(p => p.ItemId == item.Id && p.ReleaseId == oldReleaseId).ToListAsync(cancellationToken);
                var kept = await db.ItemFeaturePrints.Where(p => p.ItemId == item.Id && p.ReleaseId == targetId).Select(p => p.Revision).ToListAsync(cancellationToken);
                foreach (var print in prints)
                {
                    db.ItemFeaturePrints.Remove(print);
                    if (!kept.Contains(print.Revision))
                    {
                        db.ItemFeaturePrints.Add(new ItemFeaturePrint
                        {
                            Id = Guid.CreateVersion7(),
                            LibraryId = print.LibraryId,
                            ItemId = print.ItemId,
                            ReleaseId = targetId,
                            Data = print.Data,
                            Revision = print.Revision,
                            CreatedAt = print.CreatedAt,
                        });
                    }
                }

                audit.Record(
                    AuditActions.ItemEditionChanged, "item", item.Id, item.LibraryId,
                    new Dictionary<string, object> { ["fromReleaseId"] = oldReleaseId, ["toReleaseId"] = targetId });
                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    return ItemErrors.PreconditionFailed;
                }

                return await AnswerAsync(item, cancellationToken);
            }

            private async Task<Result<Versioned<ItemDto>>> AnswerAsync(Item item, CancellationToken cancellationToken)
            {
                // Copies the library holds (owned, lent or missing, as the stats count them); the wishlist and sold ones are not.
                var others = await db.Items.AsNoTracking().CountAsync(
                    i => i.LibraryId == item.LibraryId && i.ReleaseId == item.ReleaseId && i.Id != item.Id && i.DeletedAt == null
                        && (i.Status == ItemStatus.Owned || i.Status == ItemStatus.Lent || i.Status == ItemStatus.Missing),
                    cancellationToken);
                var tagIds = await ItemProjection.TagIdsAsync(db, item.LibraryId, item.Id, cancellationToken);
                var dto = await ItemProjection.ToDtoAsync(item, tagIds, users, cancellationToken);
                return new Versioned<ItemDto>(dto with { OtherCopiesOnRelease = others }, item.Version);
            }
        }
    }

    private static async Task<Result<Versioned<ItemDto>>> SaveAndProjectAsync(
        IAppDbContext db, TimeProvider clock, IUserDirectory? users, Guid libraryId, Item item, CancellationToken cancellationToken)
    {
        item.UpdatedAt = clock.GetUtcNow();
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return ItemErrors.PreconditionFailed;
        }

        var tagIds = await ItemProjection.TagIdsAsync(db, libraryId, item.Id, cancellationToken);
        return new Versioned<ItemDto>(await ItemProjection.ToDtoAsync(item, tagIds, users, cancellationToken), item.Version);
    }
}
