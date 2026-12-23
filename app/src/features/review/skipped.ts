// A scan's skipped rows (#709), as pure functions: Review hides them, but the person can open them, see why each was skipped
// and put one back. The server skips a read on its own (a repeat, a lost place, a fragment, a spine the catalog has nothing for)
// and says which in `skipReason`, as it does for a release the library owns or has on its wishlist; a row the person skipped has none.
import type { CandidateDto, SkipReason } from '@/api/generated/models';
import { UNKNOWN_ITEM, unresolvedTitleOf } from './grouping';

export type SkippedRow = { candidate: CandidateDto; reason: SkipReason | null };

/** The reason in plain words. `person` is a row the person skipped themselves. */
export const SKIP_REASON_COPY: Record<NonNullable<SkipReason> | 'person', string> = {
  repeat: 'Read twice',
  place: "Couldn't tell where it sat",
  fragment: 'Only part of a title',
  unfound_spine: 'Nothing in the catalog matched',
  owned: 'Already in your library',
  wishlist: 'On your wishlist',
  // The server's own read of the shelf (#814/#809). True for both rows it moves here: a repeat or fragment of a title it read,
  // and a row only the iPhone's model read. It says what happened without claiming which side was right.
  server_did_not_see: 'The server read this shelf differently',
  person: 'You skipped it',
};

/** A cover or a loose item is not a shelf: what the server read differently is named for what was photographed. */
export const serverReadDifferently = (shotKind: CandidateDto['shotKind'] | undefined): string =>
  shotKind === 'single_cover'
    ? 'The server read this cover differently'
    : shotKind === 'loose_item'
      ? 'The server read this photo differently'
      : SKIP_REASON_COPY.server_did_not_see;

export const skipReasonLabel = (reason: SkipReason | null, shotKind?: CandidateDto['shotKind']): string =>
  reason === 'server_did_not_see' ? serverReadDifferently(shotKind) : SKIP_REASON_COPY[reason ?? 'person'];

/**
 * A server read that a phone row stands in for (#885): the server saves it skipped as a repeat of that row. It is never shown as a
 * card, so it is not a skipped row to put back (Put back would make a second card for the same tape). A phone row skipped as a
 * repeat, and a server row the person skipped (no server reason), are still listed.
 */
const standsBehindAPhoneRow = (c: CandidateDto): boolean => c.source === 'picture_server_model' && c.skipReason === 'repeat';

/** Rows that were skipped and did not become items, in the order they were scanned. */
export const skippedCandidates = (list: readonly CandidateDto[]): CandidateDto[] =>
  list.filter((c) => c.decision === 'rejected' && !c.createdItemId && !standsBehindAPhoneRow(c)).sort((a, b) => a.seq - b.seq);

export const skippedRows = (list: readonly CandidateDto[]): SkippedRow[] =>
  skippedCandidates(list).map((candidate) => ({ candidate, reason: candidate.skipReason ?? null }));

/** What was read: the matched title, else the best guess at one, else the text the phone read, else its code. */
export function skippedTitleOf(c: CandidateDto): string {
  const text = c.visibleText?.trim();
  return c.release?.title ?? unresolvedTitleOf(c) ?? (text || (c.rawCode ? `Code ${c.rawCode}` : UNKNOWN_ITEM));
}
