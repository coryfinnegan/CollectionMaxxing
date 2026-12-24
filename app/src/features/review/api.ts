// Review's calls to the API, as plain functions over the generated client. Candidate answers are merged into the
// shared cards store, so the scanner and Review always show the same candidate.
import type {
  CandidateDto,
  CommitResultDto,
  DecideCandidateRequest,
  ScanSessionDto,
  UndoAutoCommitResultDto,
  UndoResultDto,
} from '@/api/generated/models';
import {
  commitScanSession,
  decideCandidate,
  scanBarcodes,
  searchForCandidate,
  undoAutoCommit as undoAutoCommitRequest,
  undoScanCommit,
} from '@/api/generated/scanning/scanning';
import type { StoreApi } from 'zustand/vanilla';
import { newIdempotencyKey } from '@/features/item/etag';
import { useCardsStore } from '@/features/scan/cards/cardsStore';
import { dropCandidateLocally, dropPictureItemLocally, flushDiscardOutbox, getDiscardOutbox, pruneDiscarded, withoutDiscarded } from '@/features/scan/session/discards';
import { loadSessionSnapshot, mergeSnapshotIntoCards } from '@/features/scan/session/sessionApi';
import { seedFromSnapshot } from '@/features/scan/session/sessionCounters';
import { deciding, recordDecision } from '@/features/scan/session/rowDecisions';
import { addedCount, isSessionClosed, letGoIfFinished, letGoOnClosed } from '@/features/scan/session/finished';
import type { TrayStore } from '@/features/scan/tray/trayStore';
import { localDateString } from '@/lib/dates';
import { ApiError } from '@/lib/http';
import { commitBody, committable, type Draft } from './plan';
import { skippedCandidates } from './skipped';

const keep = (sessionId: string, candidate: CandidateDto) => useCardsStore.getState().merge([candidate], { announce: false, sessionId });

export async function patchCandidate(sessionId: string, candidateId: string, body: DecideCandidateRequest): Promise<CandidateDto> {
  const decided = deciding(sessionId);
  const answered = recordDecision(candidateId);
  const response = await decideCandidate(sessionId, candidateId, body)
    .finally(answered)
    .catch(letGoOnClosed(sessionId));
  if (response.status !== 200) throw new ApiError(response.status, {});
  keep(sessionId, response.data);
  await decided([response.data]);
  return response.data;
}

export async function searchCandidate(
  sessionId: string,
  candidateId: string,
  text: string,
  contextWorkIds?: string[],
): Promise<CandidateDto> {
  const decided = deciding(sessionId);
  const answered = recordDecision(candidateId);
  const response = await searchForCandidate(sessionId, candidateId, { text, contextWorkIds })
    .finally(answered)
    .catch(letGoOnClosed(sessionId));
  if (response.status !== 200) throw new ApiError(response.status, {});
  keep(sessionId, response.data);
  await decided([response.data]);
  return response.data;
}

/** Skip: the server will not add it, and Review stops showing it. A picture's item goes too: it is settled, not still being read. */
export async function skipCandidate(sessionId: string, candidateId: string): Promise<void> {
  const rejected = await patchCandidate(sessionId, candidateId, { decision: 'rejected' });
  useCardsStore.getState().remove(rejected.id);
  dropPictureItemLocally(sessionId, rejected);
}

/**
 * Discard: the rows leave Review at once — their cards, tray lines and snap items go with them — and the rejects
 * are queued so they land even when the app is killed first. Never throws: a discard that cannot reach the server
 * stays queued, and the rows stay gone. The counters reseed from the fresh snapshot, so the bar agrees at once.
 */
export async function discardCandidates({
  libraryId,
  sessionId,
  candidates,
  tray,
}: {
  libraryId: string;
  sessionId: string;
  candidates: readonly CandidateDto[];
  tray: StoreApi<TrayStore>;
}): Promise<void> {
  const queue = getDiscardOutbox();
  const decided = deciding(sessionId);
  for (const c of candidates) {
    recordDecision(c.id)(); // gone from here on, whatever a fetch already under way says
    queue.enqueue({ libraryId, sessionId, candidateId: c.id });
    dropCandidateLocally({ tray, libraryId, candidate: c });
  }
  await flushDiscardOutbox({ libraryId });
  try {
    const snapshot = await loadSessionSnapshot(sessionId);
    pruneDiscarded(snapshot.candidates);
    seedFromSnapshot(sessionId, snapshot);
  } catch {
    // The rows are gone and the rejects are queued; the stream reseeds the counters when it can.
  }
  await decided(candidates); // once for all of them
}

/**
 * Takes back one T0 auto-add: the event's items go, and the candidate comes back with its evidence for the
 * person to decide. One Idempotency-Key per attempt: a retry after a lost answer gets the first answer back.
 */
export async function undoAutoCommit(
  sessionId: string,
  candidateId: string | undefined,
  key: string = newIdempotencyKey(),
): Promise<CandidateDto> {
  const response = await undoAutoCommitRequest(
    sessionId,
    candidateId === undefined ? null : { candidateId },
    { headers: { 'Idempotency-Key': key } },
  );
  if (response.status !== 200) throw new ApiError(response.status, {});
  const undone = (response.data as unknown as UndoAutoCommitResultDto).candidate;
  keep(sessionId, undone);
  return undone;
}

/**
 * A bound capture: the stable read belongs to one Review row, which upgrades in place (same candidate id).
 * One Idempotency-Key per attempt: a retry after a lost answer gets the first answer back.
 */
export async function submitBoundBarcode(
  sessionId: string,
  candidateId: string,
  code: { value: string; symbology: string },
  key: string = newIdempotencyKey(),
): Promise<CandidateDto> {
  const response = await scanBarcodes(
    sessionId,
    { codes: [{ value: code.value, symbology: code.symbology }], candidateId },
    { headers: { 'Idempotency-Key': key } },
  ).catch(async (error: unknown) => {
    await letGoIfFinished(error, sessionId);
    throw error;
  });
  if (response.status !== 200) throw new ApiError(response.status, {});
  const [upgraded] = response.data.candidates;
  if (!upgraded) throw new ApiError(response.status, {});
  keep(sessionId, upgraded);
  return upgraded;
}

/** What Review starts from: the session's own location, status and channel. */
export type SessionReviewContext = Pick<ScanSessionDto, 'status' | 'defaultLocationId' | 'defaultStatus' | 'channel'> & {
  /** The session's skipped rows (#709): not in the cards, but Review lists them so one can be put back. */
  skipped: CandidateDto[];
  /** How many items the scan has put in the library. */
  added: number;
};

/** Loads the whole session into the cards store (a resumed scan, or Review opened first) and returns its context. */
export async function loadIntoCards(sessionId: string, wanted: () => boolean = () => true): Promise<SessionReviewContext> {
  const session = await loadSessionSnapshot(sessionId);
  if (wanted()) mergeSnapshotIntoCards(session.candidates, sessionId); // the cards can be another library's by now
  return {
    status: session.status,
    defaultLocationId: session.defaultLocationId,
    defaultStatus: session.defaultStatus,
    channel: session.channel,
    skipped: skippedCandidates(withoutDiscarded(session.candidates)),
    added: addedCount(session.candidates),
  };
}

/**
 * A decision sent on the way to the commit. A finished scan refuses it, and the commit goes on all the same: this is how a retry
 * after a lost answer looks, and only the commit, with the same key, can get the first answer back.
 */
export const decideForCommit = (sessionId: string, candidateId: string, body: DecideCandidateRequest): Promise<unknown> =>
  patchCandidate(sessionId, candidateId, body).catch((error: unknown) => {
    if (!isSessionClosed(error)) throw error;
  });

/**
 * Adds what is checked. The server only adds *accepted* candidates, so the decisions are made to match the
 * checkboxes first; then one commit (one transaction, one Idempotency-Key per attempt) that carries Add to, Status,
 * condition and the per-line overrides. Throws if the commit failed: nothing was added then.
 */
export async function commitDraft(
  sessionId: string,
  list: readonly CandidateDto[],
  draft: Draft,
  key: string,
  /** Called as the commit itself goes out: a failure before that added nothing. */
  sending?: () => void,
): Promise<CommitResultDto> {
  const chosen = committable(list, draft);
  const chosenIds = new Set(chosen.map((c) => c.id));
  for (const c of chosen) {
    if (c.decision !== 'accepted') await decideForCommit(sessionId, c.id, { decision: 'accepted' });
  }
  // Something accepted earlier from a scanner card but unticked here must not be added.
  for (const c of list) {
    if (!chosenIds.has(c.id) && c.decision === 'accepted') await decideForCommit(sessionId, c.id, { decision: 'undecided' });
  }

  // The day on the phone dates the new items. It stays out of commitBody: a retry after midnight is the same commit.
  const body = { ...commitBody(draft, [...chosenIds]), acquiredOn: localDateString() };
  sending?.();
  const response = await commitScanSession(sessionId, body, { headers: { 'Idempotency-Key': key } });
  if (response.status !== 200) throw new ApiError(response.status, {});
  return response.data;
}

/**
 * How many of these rows the commit made no item for: the commit's answer counts items, so only the session can say which rows
 * went in. 0 when it cannot be asked: nothing is said that might not be so.
 */
export async function rowsNotAdded(sessionId: string, rows: readonly CandidateDto[]): Promise<number> {
  try {
    const { candidates } = await loadSessionSnapshot(sessionId);
    const added = new Set(candidates.filter((c) => c.createdItemId).map((c) => c.id));
    if (added.size === 0) return 0; // the commit made items and this shows none of them: it cannot say which are missing
    return rows.filter((c) => !added.has(c.id)).length;
  } catch {
    return 0;
  }
}

/**
 * Undo after "Added N items": the server removes the items that commit made for good (not into Recently deleted), reopens the
 * session and sends its results back with every decision, edit and copy count as they were. Then they are loaded into the cards
 * store, so Review shows them again. One Idempotency-Key per toast: a retry after a lost answer gets the first answer back.
 * Throws if it failed (a 409 means it is too late, or an item changed since): the items are left as they are then.
 * `restore` runs as soon as the server has undone it and answers whether the phone takes the session back onto the cards; when it
 * does not, its rows stay out of them, and so they do when `shown` says no by the time they arrive. A load that fails after that is
 * not a failed undo: Review loads the session again itself.
 */
export async function undoCommit(sessionId: string, key: string, restore: () => boolean, shown?: () => boolean): Promise<UndoResultDto> {
  const response = await undoScanCommit(sessionId, { headers: { 'Idempotency-Key': key } });
  if (response.status !== 200) throw new ApiError(response.status, {});
  if (restore()) await loadIntoCards(sessionId, shown).catch(() => {});
  return response.data;
}
