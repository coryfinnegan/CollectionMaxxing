// What the owner has chosen on Review, and what that means for the commit. All pure.
// Add to, Status, condition and per-line overrides ride along in the single commit request.
import type { CandidateDto, ItemCondition, ItemStatus, ReleaseDto } from '@/api/generated/models';
import { alternativesOf, canCommit, defaultChecked, groupOf } from './grouping';

export type ReviewStatus = Extract<ItemStatus, 'owned' | 'wishlist'>;

export type LineOverride = {
  /** `undefined` follows Add to; `null` means "Not placed" for this line. */
  locationId?: string | null;
  status?: ReviewStatus;
  condition?: ItemCondition;
  /** The number of copies on screen at the tap on Add, set only then (`withCopies`). Without it the server's number counts. */
  copies?: number;
};

export type Draft = {
  /** Explicit taps. A row that was never tapped follows its default. */
  checked: Record<string, boolean>;
  /** Staged pick-one selections: candidate id to the chosen alternative's release id. The commit resolves them first. */
  picks: Record<string, string>;
  addTo: string | null;
  status: ReviewStatus;
  overrides: Record<string, LineOverride>;
};

export const emptyDraft = (): Draft => ({ checked: {}, picks: {}, addTo: null, status: 'owned', overrides: {} });

/**
 * Whether a row the server shows because the person rejected another card of the same cover (#940) still waits for its own answer:
 * nobody has looked at it, so it starts unticked and is asked about.
 */
export const isAsked = (c: CandidateDto): boolean => !!c.replacesRejected && c.decision === 'undecided';

export const isChecked = (draft: Draft, c: CandidateDto): boolean => draft.checked[c.id] ?? (!isAsked(c) && defaultChecked(c, groupOf(c)));

/**
 * The edition the person has chosen on a pick-one row, by a tap or their answer on its card. The server's preselection
 * (`coverPick`) is only a suggestion: its card opens on it, and it is not chosen until the person says so. A staged id the
 * row no longer lists (a re-lookup swapped the alternatives) selects nothing, and rows outside the pick group never select.
 */
export const selectedPick = (draft: Draft, c: CandidateDto): ReleaseDto | null => {
  if (groupOf(c) !== 'pick') return null;
  const options = alternativesOf(c);
  const id = draft.picks[c.id];
  return options.find((r) => r.id === id) ?? null;
};

/** The pick-one rows with a selection: each resolves to one added item at commit. */
export const picked = (list: readonly CandidateDto[], draft: Draft): CandidateDto[] => list.filter((c) => selectedPick(draft, c));

/** The rows that will be added: checked, and decided enough to name a release. Never undecided, skipped or not-found rows. */
export const committable = (list: readonly CandidateDto[], draft: Draft): CandidateDto[] =>
  list.filter((c) => canCommit(c, groupOf(c)) && isChecked(draft, c));

/** The most copies one row can have (the server's `ScanningOptions.MaxCopies`). */
export const MAX_COPIES = 99;

/**
 * The commit says how many copies the person saw (#964): the server's number can differ, when the answer to a change was lost or
 * another phone changed it. Only for a row whose number was seen as one (more than one copy) or changed here (`recounted`); a
 * plain row is left out, so a row that arrives before a retry does not make it another request.
 */
export function withCopies(draft: Draft, rows: readonly CandidateDto[], recounted: ReadonlySet<string>): Draft {
  const overrides = { ...draft.overrides };
  for (const c of rows) {
    if (c.copies > 1 || recounted.has(c.id)) overrides[c.id] = { ...overrides[c.id], copies: c.copies };
  }
  return { ...draft, overrides };
}

/** The number on the button: checked rows plus staged pick-one selections. */
export const addCount = (list: readonly CandidateDto[], draft: Draft): number => committable(list, draft).length + picked(list, draft).length;

export const addLabel = (count: number) => (count === 1 ? 'Add 1 item' : `Add ${count} items`);

/** After Add. A title that was on the button and did not go in is said outright; fewer copies of one is not that. */
export function addedLine(created: number, leftOut: number): string {
  const added = `Added ${created} ${created === 1 ? 'item' : 'items'}`;
  return leftOut === 0 ? added : `${added}. ${leftOut} ${leftOut === 1 ? 'title was' : 'titles were'} left out.`;
}

/** Above Add in the list while pick rows have no edition chosen: Add closes the scan without them. */
export const unpickedLine = (n: number) =>
  n === 1 ? '1 item still needs a pick. Add leaves it out.' : `${n} items still need a pick. Add leaves them out.`;

/** Above Add while rows are still being looked up: Add closes the scan, so they cannot come along. */
export const leftOutLine = (pending: number) =>
  pending === 1 ? '1 item is still looking up. Add leaves it out.' : `${pending} items are still looking up. Add leaves them out.`;

export function effective(draft: Draft, id: string): { locationId: string | null; status: ReviewStatus; condition: ItemCondition } {
  const o = draft.overrides[id] ?? {};
  return {
    locationId: o.locationId === undefined ? draft.addTo : o.locationId,
    status: o.status ?? draft.status,
    condition: o.condition ?? null,
  };
}

export type CommitBody = {
  addTo?: string;
  status?: ReviewStatus;
  overrides?: { candidateId: string; locationId?: string; status?: ReviewStatus; condition?: ItemCondition; copies?: number }[];
  /** The day on the phone (YYYY-MM-DD); `commitDraft` adds it, so the request's identity does not change at midnight. */
  acquiredOn?: string;
};

/**
 * The one commit request body. Add to and Status are for every item; a line only appears in `overrides` when it
 * differs. (The contract cannot say "Not placed" for a single line, so a null location override is left out.)
 */
export function commitBody(draft: Draft, candidateIds: readonly string[]): CommitBody {
  const body: CommitBody = {};
  if (draft.addTo) body.addTo = draft.addTo;
  if (draft.status !== 'owned') body.status = draft.status;
  const overrides: NonNullable<CommitBody['overrides']> = [];
  for (const id of candidateIds) {
    const o = draft.overrides[id];
    if (!o) continue;
    const line: NonNullable<CommitBody['overrides']>[number] = { candidateId: id };
    if (o.locationId && o.locationId !== draft.addTo) line.locationId = o.locationId;
    if (o.status !== undefined && o.status !== draft.status) line.status = o.status;
    if (o.condition) line.condition = o.condition;
    if (o.copies) line.copies = o.copies;
    if (Object.keys(line).length > 1) overrides.push(line);
  }
  if (overrides.length > 0) body.overrides = overrides;
  return body;
}
