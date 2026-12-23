// The scan session's calls to the API, using the generated client. Everything here is plain functions so the
// hooks and the tests can share them.
import { createScanSession, decideCandidate, getScanSession, scanBarcodes } from '@/api/generated/scanning/scanning';
import { createItem } from '@/api/generated/items/items';
import type { CandidateDto, CreateScanSessionRequest, ScanSessionDto } from '@/api/generated/models';
import { deviceUtcOffsetMinutes, localDateString } from '@/lib/dates';
import { ApiError } from '@/lib/http';
import { friendlyError } from '@/lib/problem';
import { haptics } from '@/lib/haptics';
import { authHeaders, baseUrl } from '@/lib/auth/session';
import type { SseMessage } from '@/lib/sse';
import { connectSse } from '@/lib/sse';
import { useCardsStore, type CardEvent } from '../cards/cardsStore';
import type { FlushDeps } from '../tray/trayStore';
import { isDiscarded, pruneDiscarded, withoutDiscarded } from './discards';
import { useAutoCommitUndoStore } from './autoCommitUndo';
import { isSessionGone, letGoIfFinished, letGoOnClosed } from './finished';
import { seedFromSnapshot, seedSessionCounters } from './sessionCounters';
import { recordDecision } from './rowDecisions';

let chain: Promise<unknown> = Promise.resolve();

/**
 * Plays result haptics one after another, so six cards arriving together do not buzz over each other.
 * An auto-add also becomes the session's "last add" for the Undo snackbar, when the session is known.
 */
export function announce(events: { id: string; event: CardEvent }[], sessionId?: string) {
  for (const { id, event } of events) {
    chain = chain.then(() =>
      event === 'owned'
        ? haptics.owned()
        : event === 'new'
          ? haptics.isNew()
          : event === 'added'
            ? haptics.succeed()
            : haptics.notFound(),
    );
    if (event === 'added' && sessionId) useAutoCommitUndoStore.getState().setLast({ sessionId, candidateId: id });
  }
}

const creating = new Map<string, Promise<string>>();

/** The trays whose scanner is open right now. A tray is one library's, so this says which library's scanner is on screen. */
const openScanners = new Map<object, number>();

/** A scanner for this tray opened. Returns what to call when it closes. */
export function enterScanner(tray: object): () => void {
  openScanners.set(tray, (openScanners.get(tray) ?? 0) + 1);
  return () => {
    const left = (openScanners.get(tray) ?? 1) - 1;
    if (left > 0) openScanners.set(tray, left);
    else openScanners.delete(tray);
  };
}

export const isScannerOpen = (tray: object) => (openScanners.get(tray) ?? 0) > 0;

/**
 * Makes the library's scan session. Barcodes and pictures can both ask at once; they share one request per library,
 * so there is one session. Each library has its own in-flight request: Library B never receives Library A's session.
 * The context (location, status, media, channel) rides along so Review inherits it. So does the phone's UTC offset, whoever
 * asks: the server dates what the session adds (a commit, an auto-add) by the day the person is in, and only the phone knows it.
 */
export function createSessionOnce(libraryId: string, body: CreateScanSessionRequest = {}): Promise<string> {
  const running = creating.get(libraryId);
  if (running) return running;
  const next = (async () => {
    const response = await createScanSession(libraryId, { utcOffsetMinutes: deviceUtcOffsetMinutes(), ...body });
    if (response.status !== 201) throw new ApiError(response.status, {});
    return response.data.id;
  })().finally(() => {
    if (creating.get(libraryId) === next) creating.delete(libraryId);
  });
  creating.set(libraryId, next);
  return next;
}

/**
 * @param isCurrent whether `sessionId` is still the scan on screen. A batch's answer that lands after a library switch or a
 *   Discard is not drawn into the cards.
 */
export function flushDeps(
  libraryId: string,
  sessionBody: () => CreateScanSessionRequest = () => ({}),
  isCurrent: (sessionId: string) => boolean = () => true,
): FlushDeps {
  return {
    createSession: () => createSessionOnce(libraryId, sessionBody()),
    async sendBatch(sessionId, batch) {
      const response = await scanBarcodes(
        sessionId,
        { codes: batch.entries.map((e) => ({ value: e.value, symbology: e.symbology, copies: e.copies })) },
        { headers: { 'Idempotency-Key': batch.key } },
      );
      if (response.status !== 200) throw new ApiError(response.status, {});
      if (!isCurrent(sessionId)) return;
      announce(useCardsStore.getState().merge(response.data.candidates, { sessionId }), sessionId);
    },
    letGo: (tray, sessionId, error) => letGoIfFinished(error, sessionId, { tray, libraryId }),
    classify(error) {
      if (!(error instanceof ApiError)) return { offline: true }; // fetch itself failed: no connection
      if (error.status >= 500) return { offline: true };
      return { offline: false, message: friendlyError(error), resetSession: isSessionGone(error) };
    },
  };
}

/** The snapshot of a session, used to resume after the app was killed. */
export async function loadSession(sessionId: string, since?: number): Promise<CandidateDto[]> {
  return (await loadSessionSnapshot(sessionId, since)).candidates;
}

/**
 * Puts a loaded session into the cards: the snapshot confirms discarded and rejected candidates, it never brings one back.
 * A rejected candidate that already has a card (the server skipped it after it was drawn) loses the card.
 */
export function mergeSnapshotIntoCards(candidates: readonly CandidateDto[], sessionId?: string): void {
  pruneDiscarded(candidates);
  const cards = useCardsStore.getState();
  const kept = withoutDiscarded(candidates);
  cards.skip(
    kept.filter((c) => c.decision === 'rejected'),
    { sessionId },
  );
  cards.merge(
    kept.filter((c) => c.decision !== 'rejected'),
    { announce: false, sessionId },
  );
}

/** The whole session: its candidates plus the context Review starts from (location, status, media, channel). */
export async function loadSessionSnapshot(sessionId: string, since?: number): Promise<ScanSessionDto> {
  const response = await getScanSession(sessionId, since === undefined ? undefined : { since });
  if (response.status !== 200) throw new ApiError(response.status, {});
  return response.data;
}

// The event cursor is the candidate's changeSeq (it goes up on every insert and update), not seq (the creation order).
const toMessage = (c: CandidateDto): SseMessage => ({ event: 'candidate.updated', id: String(c.changeSeq), data: JSON.stringify(c) });

/** Where to continue from for a session that already has candidates: the newest change seen, or none for an empty one. */
export const resumeCursor = (candidates: CandidateDto[]): string | undefined => {
  const last = candidates.reduce((max, c) => Math.max(max, c.changeSeq), 0);
  return last > 0 ? String(last) : undefined;
};

/**
 * Routes one session event: candidates merge into the cards, `session.counters` seeds the counters bar. An event that lands
 * when `isCurrent` says its scan is no longer the one on screen is dropped.
 */
export function routeSessionMessage(sessionId: string, message: SseMessage, isCurrent: () => boolean = () => true) {
  if (!isCurrent()) return;
  if (message.event === 'session.counters') {
    try {
      const body = JSON.parse(message.data) as { counters?: unknown; changeSeq?: unknown };
      // The change counter rides in the body; the event id says the same when the body does not.
      const changeSeq = typeof body.changeSeq === 'number' ? body.changeSeq : message.id === undefined ? 0 : Number(message.id);
      seedSessionCounters(sessionId, { counters: body.counters, changeSeq });
    } catch {
      // a malformed event is skipped; the next one or the next poll fills the gap
    }
    return;
  }
  if (message.event !== 'candidate.added' && message.event !== 'candidate.updated' && message.event !== 'candidate.auto_committed')
    return;
  try {
    const candidate = JSON.parse(message.data) as Partial<CandidateDto>;
    // A discarded candidate never comes back: not while its reject is queued, not after it landed (a rejected
    // candidate has no card — Review filters it, and the scanner never drew one for it).
    if (candidate.id && isDiscarded(candidate.id)) return;
    if (candidate.decision === 'rejected') {
      // The server skipped a candidate that has a card: it leaves the cards for the skipped rows (the one rule, see cardsStore).
      if (candidate.id) useCardsStore.getState().skip([candidate as CandidateDto], { sessionId });
      return;
    }
    announce(useCardsStore.getState().merge([candidate], { sessionId }), sessionId);
  } catch {
    // a malformed event is skipped; the next one or the next poll fills the gap
  }
}

/** Follows the session's events; falls back to polling `?since=` when the stream keeps failing. */
export function followSession(
  sessionId: string,
  lastEventId: string | undefined,
  tuning: { retryMs?: number; pollMs?: number } = {},
  isCurrent: () => boolean = () => true,
) {
  return connectSse({
    url: `${baseUrl()}/api/v1/scan-sessions/${sessionId}/events`,
    headers: () => authHeaders('GET'),
    lastEventId,
    ...tuning,
    onMessage: (message) => routeSessionMessage(sessionId, message, isCurrent),
    poll: async (last) => {
      // The snapshot carries the whole session's counters even when it carries only the changed candidates.
      const snapshot = await loadSessionSnapshot(sessionId, last === undefined ? 0 : Number(last));
      if (!isCurrent()) return [];
      seedFromSnapshot(sessionId, snapshot);
      return snapshot.candidates.map(toMessage);
    },
  });
}

/** + Add: accept just this candidate. It is created when the batch is committed at Review. */
export async function acceptCandidate(sessionId: string, candidate: CandidateDto): Promise<void> {
  const answered = recordDecision(candidate.id);
  const response = await decideCandidate(sessionId, candidate.id, { decision: 'accepted' }).finally(answered).catch(letGoOnClosed(sessionId));
  if (response.status !== 200) throw new ApiError(response.status, {});
  useCardsStore.getState().merge([response.data], { sessionId });
}

/** Wishlist: there is no per-candidate wishlist in the scan API, so this creates the wishlist item right away. */
export async function wishlistCandidate(libraryId: string, candidate: CandidateDto): Promise<void> {
  if (!candidate.release) return;
  const response = await createItem(
    libraryId,
    { releaseId: candidate.release.id, status: 'wishlist', acquiredOn: localDateString() },
    { headers: { 'Idempotency-Key': `wishlist-${candidate.id}` } },
  );
  if (response.status !== 201) throw new ApiError(response.status, {});
}

