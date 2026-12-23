// The server upgrade (#809, #935, ADR-033): after `identify` has answered for a shelf or cover snap, and while the server that hosts
// the library says it can read them, the snap's still goes to the server's own reader, one at a time: covers first, then oldest first.
// What comes back only adds rows the phone missed or moves untouched phone rows to "skipped". There is no mode and no toggle, and
// every failure is silent: the phone's read stands.
//
// A shelf's phone rows are on the screen all along. A cover's are held back while the PC reads it (`hold`, `COVER_WAIT_MS`): the
// phone's text alone is often wrong on a cover, and a card that changes under the person's eyes is worse than a short wait.
//
// What leaves the phone is the still, shrunk (2048 px for a shelf, 1024 px for a cover) and re-encoded as a JPEG (the photo's hidden
// details do not survive that), and the shrunk copy is deleted afterwards. Nothing in a warning or a log carries a title or a file path.
import type { CandidateDto } from '@/api/generated/models';
import { logger } from '@/lib/auth/log';
import { ApiError } from '@/lib/http';
import { fitLongEdge } from '../autosnap/snapPhoto';
import { useCardsStore } from '../cards/cardsStore';
import { discardPicturesOf } from '../pictureFiles';
import { withoutDiscarded } from '../session/discards';
import { announce } from '../session/sessionApi';
import { isSingleItemShot } from '../shotkind/shotKind';
import { MAX_VERIFY_BYTES, type CoverVerifyDeps } from './coverVerify';
import type { LostKind, PicSnap } from './pipelineStore';
import type { PipelineDeps } from './SnapPipeline';

/** The long edge the still is shrunk to before it leaves the phone (the server takes up to 4096 px). */
export const SHELF_LONG_EDGE = 2048;
/** A cover reads as well at this size, in a fraction of the time. */
export const COVER_LONG_EDGE = 1024;
/** How long a cover's phone read is held back for the PC's: a cold start included. A later answer still settles the row. */
export const COVER_WAIT_MS = 8_000;
/** The wait starts over as the cover moves along (queued, then sending), but no card is held longer than this after it was first held. */
export const COVER_HARD_WAIT_MS = 20_000;
/**
 * A photo the phone read nothing on has only the server to name it, so a busy server is asked this many times before it is given up:
 * the first tries as for any photo, then 30 s, 60 s, 2 min, 4 min and 5 min apart.
 */
export const WORDLESS_MAX_TRIES = 8;
const FIRST_BUSY_BACKOFF_MS = 30_000;
const BUSY_STATUSES = [429, 502, 503, 504];
/** How long one upload may take. A read takes 12 to 30 seconds, sometimes longer after the server has been idle. */
export const SHELF_TIMEOUT_MS = 150_000;
/** A busy or unavailable server is asked this many times in all, with the wait it names between them. */
export const SHELF_MAX_TRIES = 3;
const DEFAULT_WAIT_MS = 5_000;
const MIN_WAIT_MS = 1_000;
const MAX_WAIT_MS = 60_000;
/** The first try after a dropped send comes this soon: a request that went away is often the phone's, not the server's (#873). */
export const FIRST_DROP_RETRY_MS = 5_000;
/** With no connection the second try waits this long, doubling to the cap (60 s, 120 s ...). */
export const FIRST_OFFLINE_WAIT_MS = 30_000;
const MAX_OFFLINE_WAIT_MS = 5 * 60_000;

/** What the pipeline needs to send a shelf snap: the same file pieces :verify-cover uses, and what the server says it can do. */
export interface ShelfUploadDeps extends CoverVerifyDeps {
  /** Whether the server that hosts the library can read shelves (its recognition config's `shelfReader`). */
  enabled(): boolean;
  /** Whether it can read single covers too (`coverReader`). */
  coverEnabled(): boolean;
  /** Asks the server for its config again; called when it answers that it has no reader after all. */
  refresh(): Promise<unknown>;
  /** How long a cover is held back; `COVER_WAIT_MS` unless a test says. */
  waitMs?: number;
}

type Outcome = 'done' | 'gave_up' | 'retry_later' | 'wait' | 'reader_off' | 'aborted';

const codeIs = (error: ApiError, code: string) => error.problem.code === code || (error.problem.type?.endsWith(code) ?? false);

/** A cover snap: one item, not a shot for one Review row (the server takes none of those). */
export const isCoverSnap = (snap: Pick<PicSnap, 'shotKind' | 'boundCandidateId'>) => isSingleItemShot(snap.shotKind) && !snap.boundCandidateId;

/** A photo the phone read nothing on: the server's reader is all there is to name it. */
const isWordless = (snap: Pick<PicSnap, 'items' | 'phase'>) => snap.phase === 'read' && snap.items.length === 0;

/** A shelf snap: not a single cover, a loose item or a barcode, and not a cover shot for one Review row. */
export const isShelfSnap = (snap: Pick<PicSnap, 'shotKind' | 'boundCandidateId'>) =>
  !isSingleItemShot(snap.shotKind) && snap.shotKind !== 'barcode' && !snap.boundCandidateId;

export class ShelfUpgrades {
  private running: Promise<void> | undefined;
  private stopped = false;
  private inFlight: { snapId: string; sessionId: string; controller: AbortController } | undefined;
  /** Sends made so far per snap this run, and when a snap the server was too busy for may be tried again. */
  private readonly tries = new Map<string, number>();
  private readonly retryAt = new Map<string, number>();
  /** How many times in a row a send found no connection, per snap. */
  private readonly waits = new Map<string, number>();
  /** The sessions whose server answered "no reader": nothing more goes for them. */
  private readonly readerOff = new Set<string>();

  private unsubscribeTray: (() => void) | undefined;
  /** The covers held back once already in this run, and the timers that end the wait. */
  private readonly armed = new Set<string>();
  private readonly holds = new Map<string, ReturnType<typeof setTimeout>>();
  /** When each held cover is shown whatever happens. */
  private readonly limits = new Map<string, number>();
  /** Photos on the longer back-off: they wait their turn without holding up the ones behind them. */
  private readonly later = new Set<string>();
  /** Told when a photo the phone could read nothing on came to nothing at the server too. */
  private onNothing: () => void = () => undefined;
  /** The one timer that runs the queue again when the oldest snap's wait (Retry-After, back-off) is over. */
  private wake: ReturnType<typeof setTimeout> | undefined;

  constructor(
    private deps: PipelineDeps,
    private now: () => number,
  ) {}

  /** A screen that opens again hands over its own deps and clock; the queue, its tries and its waits stay. */
  adopt(deps: PipelineDeps, now: () => number) {
    this.deps = deps;
    this.now = now;
  }

  /** Whether `sessionId` is still the scan this library's tray holds: not discarded, added or replaced. The screen being open does not matter. */
  private isCurrent(sessionId: string) {
    return this.deps.tray.getState().sessionId === sessionId;
  }

  private get shelf() {
    return this.deps.shelf;
  }

  /** A library switch or sign-out stopped the queue; opening the library again starts it. */
  get isStopped() {
    return this.stopped;
  }

  setNothingHandler(handler: () => void) {
    this.onNothing = handler;
  }

  /** Whether the server can take this snap's still. */
  private readable(snap: PicSnap) {
    if (!this.shelf || (snap.sessionId && this.readerOff.has(snap.sessionId))) return false;
    return isCoverSnap(snap) ? this.shelf.coverEnabled() : isShelfSnap(snap) && this.shelf.enabled();
  }

  /**
   * A cover is about to be asked about: its rows stay off the screen until the server's read lands, cannot come, or `COVER_WAIT_MS`
   * passes. Rows already shown stay shown. The hard limit counts from here, not from the snap: a cover sent late (after no
   * connection, or a killed app) would otherwise show and then change.
   */
  hold(snapId: string) {
    const snap = this.deps.store.getState().snaps.find((s) => s.snapId === snapId);
    if (!snap || !isCoverSnap(snap) || !this.readable(snap)) return;
    this.armed.add(snapId);
    useCardsStore.getState().hold(snapId, snap.items.map((i) => i.localId));
    this.limits.set(snapId, this.now() + COVER_HARD_WAIT_MS);
    this.arm(snapId);
  }

  /** The wait starts over (the cover is queued, or its own upload starts), up to the hard limit. Only a cover still held. */
  private rearm(snapId: string) {
    if (!this.holds.has(snapId)) return;
    // Queued behind a shelf that is being read, it waits as long as it may: the usual wait would be over before its turn.
    const ahead = this.inFlight && this.deps.store.getState().snaps.find((s) => s.snapId === this.inFlight?.snapId);
    this.arm(snapId, ahead && ahead.snapId !== snapId && isShelfSnap(ahead) ? COVER_HARD_WAIT_MS : undefined);
  }

  private arm(snapId: string, wait = this.shelf?.waitMs ?? COVER_WAIT_MS) {
    clearTimeout(this.holds.get(snapId));
    const left = (this.limits.get(snapId) ?? 0) - this.now();
    const timer = setTimeout(() => this.show(snapId), Math.max(0, Math.min(wait, left)));
    (timer as { unref?: () => void }).unref?.();
    this.holds.set(snapId, timer);
  }

  private forgetHold(snapId: string) {
    clearTimeout(this.holds.get(snapId));
    this.holds.delete(snapId);
    this.limits.delete(snapId);
  }

  /** The wait for a cover is over: what is known about it joins the cards. */
  private show(snapId: string) {
    this.forgetHold(snapId);
    announce(useCardsStore.getState().release(snapId));
  }

  /** The scan a held cover belongs to is over: nothing of it is shown. */
  private unhold(snapId: string) {
    this.forgetHold(snapId);
    useCardsStore.getState().drop(snapId);
  }

  /** A snap with no rows of its own that the server will add nothing to: off the receipt, its pictures deleted, and the loss noted. */
  private dropEmpty(snapId: string, lost: LostKind = 'unread') {
    const snap = this.deps.store.getState().snaps.find((s) => s.snapId === snapId);
    if (!snap || !isWordless(snap)) return false;
    this.deps.store.getState().removeSnap(snapId);
    if (snap.trigger !== 'auto') this.deps.store.getState().noteLost(snap.libraryId, lost);
    this.deps.snaps.unpin(snapId);
    void Promise.all([this.deps.snaps.forget(snapId), discardPicturesOf(snapId)]);
    return true;
  }

  /**
   * The uploads run for as long as the scan is open, not as long as the scanner screen is: they start with the signed-in app (or
   * the scanner, whichever is first) and a snap a killed app left waiting is sent now. Calling it again changes nothing for one
   * already in flight.
   */
  begin() {
    this.stopped = false;
    // Discard and Add (on Review, with the scanner closed) end the scan these photos are sent for: an upload in flight stops with it.
    this.unsubscribeTray?.();
    this.unsubscribeTray = this.deps.tray.subscribe(() => this.recheck());
    // A cover a killed app left waiting is held back again, unless its card is on the screen already.
    for (const snap of this.waiting()) if (!this.armed.has(snap.snapId)) this.hold(snap.snapId);
    this.run();
  }

  /** A library switch or sign-out: what is in flight is aborted and nothing waits any more. Leaving the scanner does not call this. */
  stop() {
    this.stopped = true;
    this.unsubscribeTray?.();
    this.unsubscribeTray = undefined;
    this.cancelWake();
    this.inFlight?.controller.abort();
    for (const snapId of [...this.holds.keys()]) this.unhold(snapId);
    this.armed.clear();
    this.later.clear();
    // A photo with nothing read on it has only this upload: it stays queued for its library. (Sign-out and Discard remove the snaps.)
    for (const snap of this.queued()) if (!isWordless(snap)) this.deps.store.getState().setShelfUpload(snap.snapId, false);
  }

  /** `identify` answered for this snap: it joins the queue when the server can read what it is (a shelf or a cover). */
  consider(snapId: string) {
    const snap = this.deps.store.getState().snaps.find((s) => s.snapId === snapId);
    if (!snap || !snap.sessionId) return;
    if (!this.readable(snap)) {
      this.show(snapId);
      if (this.dropEmpty(snapId, 'failed')) this.onNothing(); // the server stopped saying it can read between identify and now
      return;
    }
    this.deps.store.getState().setShelfUpload(snapId, true);
    this.deps.snaps.pin(snapId); // the still stays until the upgrade is done or given up
    this.rearm(snapId);
    this.run();
  }

  /** Runs the queue again at `at` (ms since the epoch), replacing any earlier timer: the queue does not depend on a screen to try again. */
  private wakeAt(at: number) {
    this.cancelWake();
    if (this.stopped) return;
    const timer = setTimeout(() => {
      this.wake = undefined;
      this.run();
    }, Math.max(0, at - this.now()));
    (timer as { unref?: () => void }).unref?.(); // never keeps a Node process (a test) alive
    this.wake = timer;
  }

  private cancelWake() {
    if (this.wake !== undefined) clearTimeout(this.wake);
    this.wake = undefined;
  }

  /** Sends what is due. Safe to call at any time; one upload runs at a time. */
  run() {
    if (this.stopped || this.running) return;
    this.running = this.loop().finally(() => {
      this.running = undefined;
    });
  }

  /** The tray's session changed (Discard, Add) or a snap went: an upload for a scan that is over is aborted, the queue for it cleared. */
  recheck() {
    const flight = this.inFlight;
    const snaps = this.deps.store.getState().snaps;
    if (flight && (!this.isCurrent(flight.sessionId) || !snaps.some((s) => s.snapId === flight.snapId))) flight.controller.abort();
    for (const snap of snaps) {
      if (snap.shelfUpload && (!snap.sessionId || !this.isCurrent(snap.sessionId))) this.deps.store.getState().setShelfUpload(snap.snapId, false);
    }
    for (const snapId of [...this.holds.keys()]) {
      const snap = snaps.find((s) => s.snapId === snapId);
      if (!snap || (snap.sessionId && !this.isCurrent(snap.sessionId))) this.unhold(snapId);
    }
  }

  private queued(): PicSnap[] {
    return this.deps.store.getState().snaps.filter((s) => s.libraryId === this.deps.libraryId && s.shelfUpload);
  }

  /** What is to be sent, in the order it goes: a cover takes a second or two, so it goes before any shelf still waiting. */
  private waiting(): PicSnap[] {
    return this.queued()
      .filter((s) => s.sent)
      .sort((a, b) => Number(isCoverSnap(b)) - Number(isCoverSnap(a)) || a.createdAt - b.createdAt);
  }

  private clearAll() {
    for (const snap of this.queued()) this.finish(snap.snapId, 'gave_up', undefined, 'failed');
  }

  private async loop() {
    for (;;) {
      if (this.stopped) return;
      const waiting = this.waiting();
      const next = waiting.find((s) => !this.later.has(s.snapId) || (this.retryAt.get(s.snapId) ?? 0) <= this.now());
      if (!next) {
        if (waiting.length > 0) this.wakeAt(Math.min(...waiting.map((s) => this.retryAt.get(s.snapId) ?? 0)));
        return;
      }
      if (!this.readable(next)) {
        this.finish(next.snapId, 'gave_up'); // the server cannot read this kind (any more): the phone's read stands
        continue;
      }
      const due = this.retryAt.get(next.snapId) ?? 0;
      if (due > this.now()) {
        this.wakeAt(due); // the oldest waits out its Retry-After; nothing jumps the queue
        return;
      }
      const outcome = await this.upload(next);
      // No connection: no cover is going to be read soon, so none keeps its rows back.
      if (outcome === 'wait') for (const snapId of [...this.holds.keys()]) this.show(snapId);
      if (outcome === 'retry_later' && this.later.has(next.snapId)) continue; // the ones behind it go meanwhile
      if (outcome === 'wait' || outcome === 'retry_later') {
        this.wakeAt(this.retryAt.get(next.snapId) ?? this.now());
        return;
      }
      if (outcome === 'reader_off') {
        const sessionId = next.sessionId;
        if (sessionId) this.readerOff.add(sessionId);
        this.clearAll();
        void this.shelf?.refresh().catch(() => undefined); // the server's config says what it can do now
        return;
      }
    }
  }

  private async upload(snap: PicSnap): Promise<Outcome> {
    const { store, snaps, api } = this.deps;
    const shelf = this.shelf;
    const sessionId = snap.sessionId;
    const stored = snaps.get(snap.snapId);
    if (sessionId && !this.isCurrent(sessionId)) return this.finish(snap.snapId, 'aborted');
    if (!shelf || !sessionId || !stored) return this.finish(snap.snapId, 'gave_up');
    this.rearm(snap.snapId);
    const controller = new AbortController();
    let timedOut = false;
    const timer = setTimeout(() => {
      timedOut = true;
      controller.abort();
    }, SHELF_TIMEOUT_MS);
    this.inFlight = { snapId: snap.snapId, sessionId, controller };
    let sent: string | undefined;
    let posting = false;
    try {
      const target = fitLongEdge(stored.width, stored.height, isCoverSnap(snap) ? COVER_LONG_EDGE : SHELF_LONG_EDGE);
      // Always re-encoded, even when it is small enough: that is what leaves the photo's hidden details behind.
      const shrunk = await shelf.shrink({ uri: stored.stillUri, width: stored.width, height: stored.height, orientation: 1 }, target);
      // The stored still is never posted and never deleted as if it were the shrunk copy.
      if (shrunk.uri === stored.stillUri) return this.finish(snap.snapId, 'gave_up', 'the photo was not re-encoded');
      sent = shrunk.uri;
      if (controller.signal.aborted) return this.finish(snap.snapId, 'aborted');
      const file = await shelf.readFile(shrunk.uri);
      if (file.size > MAX_VERIFY_BYTES) return this.finish(snap.snapId, 'gave_up'); // the server takes up to 4 MB
      posting = true;
      this.tries.set(snap.snapId, (this.tries.get(snap.snapId) ?? 0) + 1);
      const rows = await api.readShelf(sessionId, snap.sendId ?? snap.snapId, file, controller.signal);
      if (controller.signal.aborted || !this.isCurrent(sessionId) || !store.getState().snaps.some((s) => s.snapId === snap.snapId))
        return this.finish(snap.snapId, 'aborted');
      this.merge(rows);
      this.adoptRows(snap.snapId, rows);
      return this.finish(snap.snapId, 'done');
    } catch (error) {
      if (timedOut) return this.finish(snap.snapId, 'gave_up', 'timed out', 'busy');
      if (controller.signal.aborted) return this.finish(snap.snapId, 'aborted');
      if (!posting) return this.finish(snap.snapId, 'gave_up', 'the photo could not be prepared'); // a file problem is not the connection's
      return this.failed(snap.snapId, error);
    } finally {
      clearTimeout(timer);
      this.inFlight = undefined;
      if (sent) await shelf.discard(sent).catch(() => undefined); // the shrunk copy is always deleted
    }
  }

  private failed(snapId: string, error: unknown): Outcome {
    if (!(error instanceof ApiError)) return this.waitForConnection(snapId); // fetch itself failed: no connection; the upload goes when it is back
    const status = error.status;
    if (status === 409 && codeIs(error, 'scan.reader_off')) return 'reader_off';
    if (status === 401) return this.waitForConnection(snapId); // signed out: the sign-in sends it
    if (status === 429 || status >= 500) {
      // Busy, unavailable or away (Retry-After): Apple's read stands and the same picture is asked again, a few times.
      const tries = this.tries.get(snapId) ?? 0;
      const snap = this.deps.store.getState().snaps.find((s) => s.snapId === snapId);
      const wordless = !!snap && isWordless(snap);
      const limit = wordless ? WORDLESS_MAX_TRIES : SHELF_MAX_TRIES;
      if (tries >= limit)
        return this.finish(snapId, 'gave_up', `status ${status} after ${limit} tries`, BUSY_STATUSES.includes(status) ? 'busy' : 'failed');
      let wait = Math.min(MAX_WAIT_MS, Math.max(MIN_WAIT_MS, error.retryAfterMs ?? DEFAULT_WAIT_MS));
      if (wordless && tries >= SHELF_MAX_TRIES) {
        this.later.add(snapId);
        wait = Math.min(MAX_OFFLINE_WAIT_MS, Math.max(wait, FIRST_BUSY_BACKOFF_MS * 2 ** (tries - SHELF_MAX_TRIES)));
      }
      this.retryAt.set(snapId, this.now() + wait);
      return 'retry_later';
    }
    // 404 (the server does not know the snap), 409 (not a shelf, the session is closed), 400, 413, 415 and the like: asking
    // again would only be refused again.
    return this.finish(snapId, 'gave_up', `status ${status}`, 'failed');
  }

  /** A send that never reached the server does not count as a try. */
  private waitForConnection(snapId: string): Outcome {
    this.tries.set(snapId, Math.max(0, (this.tries.get(snapId) ?? 1) - 1));
    // Back off (5 s, 30 s, 60 s, ... 5 min) so the photo is not shrunk and re-encoded again with every flush while there is no connection.
    const waits = (this.waits.get(snapId) ?? 0) + 1;
    this.waits.set(snapId, waits);
    const wait = waits === 1 ? FIRST_DROP_RETRY_MS : FIRST_OFFLINE_WAIT_MS * 2 ** (waits - 2);
    this.retryAt.set(snapId, this.now() + Math.min(MAX_OFFLINE_WAIT_MS, wait));
    return 'wait';
  }

  /** The upgrade is over for this snap, one way or another: it leaves the queue. Warnings carry a status, never a title or a path. */
  private finish(snapId: string, outcome: Outcome, why?: string, lost: LostKind = 'unread'): Outcome {
    // Aborted while its scan is still the one in the tray is a library switch: a photo with nothing else to name it stays queued.
    const snap = this.deps.store.getState().snaps.find((s) => s.snapId === snapId);
    if (outcome === 'aborted' && snap && isWordless(snap) && snap.sessionId && this.isCurrent(snap.sessionId)) return outcome;
    this.later.delete(snapId);
    this.tries.delete(snapId);
    this.waits.delete(snapId);
    this.retryAt.delete(snapId);
    this.deps.store.getState().setShelfUpload(snapId, false);
    if (outcome !== 'aborted') {
      this.show(snapId); // after the merge above: the settled rows appear once
      if (this.dropEmpty(snapId, lost)) this.onNothing();
    }
    if (outcome === 'gave_up' && why) logger.warn(`A shelf photo was not read by the server (${why}).`);
    return outcome;
  }

  /** A photo the phone read nothing on gets the server's finds as its items, so it has its receipt line and its picture in Review. */
  private adoptRows(snapId: string, rows: CandidateDto[]) {
    const snap = this.deps.store.getState().snaps.find((s) => s.snapId === snapId);
    if (!snap || snap.items.length > 0) return;
    for (const row of rows.filter((c) => c.decision !== 'rejected')) {
      const title = row.release?.title ?? row.visibleText ?? '';
      const localId = row.localId ?? row.id;
      const payload = { localId, text: title, title, kind: 'other' as const, order: 0, confidence: 'low' as const };
      this.deps.store.getState().upsertItem(snapId, { localId, text: title, title, payload, candidateId: row.id });
    }
  }

  /**
   * The server's rows join the cards the way `identify` answers and events do: the rows it added arrive (announced once, as any
   * new row), the phone's rows it skipped follow the one rule for skipped rows (cardsStore `skip`: no card, kept as skipped, the
   * receipt line stays settled, Review can put them back). A row the person has acted on is never touched.
   */
  private merge(rows: CandidateDto[]) {
    const cards = useCardsStore.getState();
    // A skip only applies to a row that still has a card (one the person removed has none and stays gone), never to a discarded
    // one, and never to one the person has acted on. `skip` itself ignores a row with no card.
    const skipped = withoutDiscarded(rows.filter((c) => c.decision === 'rejected')).filter((c) => {
      const mine = cards.byId[c.id];
      return !mine || (mine.decision === 'undecided' && !mine.userEdited && !mine.createdItemId);
    });
    const added = withoutDiscarded(rows.filter((c) => c.decision !== 'rejected'));
    announce(cards.merge(added));
    cards.skip(skipped);
  }
}


/**
 * One queue per library, shared by the scanner's pipeline and the signed-in app's bridge, so a scanner that closes (or opens again)
 * neither aborts a read nor starts a second one. Keyed by the pipeline store so a test's kit has a queue of its own.
 */
const shared = new WeakMap<object, Map<string, ShelfUpgrades>>();

export function sharedShelfUpgrades(deps: PipelineDeps, now: () => number): ShelfUpgrades {
  let byLibrary = shared.get(deps.store);
  if (!byLibrary) shared.set(deps.store, (byLibrary = new Map()));
  let upgrades = byLibrary.get(deps.libraryId);
  if (upgrades) upgrades.adopt(deps, now);
  else byLibrary.set(deps.libraryId, (upgrades = new ShelfUpgrades(deps, now)));
  return upgrades;
}

/** The app came back to the front: what is due is sent now (a timer may not have run while the app slept). */
export function runShelfUploads(store: object, libraryId: string) {
  shared.get(store)?.get(libraryId)?.run();
}

/** The signed-in app starts (or picks up) this library's uploads: what a killed app left waiting is sent. */
export function resumeShelfUploads(deps: PipelineDeps) {
  sharedShelfUpgrades(deps, () => (deps.now ?? Date.now)()).begin();
}

/** A library switch or sign-out: every upload in flight (of `libraryId` only, or of all but `except`) is aborted and nothing waits. */
export function stopShelfUploads(store: object, filter: { libraryId?: string; except?: string } = {}) {
  for (const [libraryId, upgrades] of shared.get(store) ?? []) {
    if ((filter.libraryId === undefined || filter.libraryId === libraryId) && filter.except !== libraryId) upgrades.stop();
  }
}

/** Snaps or the tray changed outside the pipeline (a clear): an upload for what is gone is aborted. */
export function recheckShelfUploads(store: object, libraryId?: string) {
  for (const [id, upgrades] of shared.get(store) ?? []) if (libraryId === undefined || libraryId === id) upgrades.recheck();
}
