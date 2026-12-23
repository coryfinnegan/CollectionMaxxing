// The client end of the recognition pipeline (docs/02 "Per snap"). A snap's still is read on the phone, its items appear on
// the receipt as they are read, and one `identify` call per snap sends only their text and fields. A close call has its
// candidates' artwork compared here and only the distances go back; when it stays ambiguous, :verify-cover compares the
// cover still itself (#438 stage 2). Offline, the read still happens and the call waits; the read results are saved, so a
// killed app loses nothing.
//
// Scanning never adds anything: no item is created and no candidate is accepted here. Add, Wishlist and Review do that.
import type { StoreApi } from 'zustand/vanilla';
import type { CandidateDto, CreateScanSessionRequest } from '@/api/generated/models';
import type { Rect } from '@/native/cm-vision';
import { UNKNOWN_ITEM } from '@/features/review/grouping';
import { logger } from '@/lib/auth/log';
import { ApiError } from '@/lib/http';
import { LOCAL_PREFIX, useCardsStore } from '../cards/cardsStore';
import type { SnapEvent } from '../autosnap/useAutoSnap';
import { discardPicture, discardPicturesOf, trackPicture } from '../pictureFiles';
import { isSingleItemShot, type ShotKind } from '../shotkind/shotKind';
import { announce, flushDeps } from '../session/sessionApi';
import { flushDiscardOutbox, getDiscardOutbox } from '../session/discards';
import { isSessionClosed, letGoIfFinished } from '../session/finished';
import type { TrayStore } from '../tray/trayStore';
import type { ReadItem, ReadOptions, SnapReading, Still } from '../recognition/types';
import { compareArtwork, type ArtDeps, type ItemPicture } from './artStep';
import { coverCaptureOf, verifyCoverPhoto, type CoverVerifyDeps } from './coverVerify';
import { identifyRequestOf, picItemOf } from './payload';
import type { PipelineApi } from './pipelineApi';
import { codeIs } from './pipelineApi';
import { sharedShelfUpgrades, type ShelfUpgrades, type ShelfUploadDeps } from './shelfUpgrade';
import type { PicItem, PicSnap, PipelineStore } from './pipelineStore';
import type { SnapStore } from './snapStore';

/** Makes the small picture of one item from its box on the still, and returns where it is. Undefined when it cannot. */
export interface CropMaker {
  thumb(still: Still, box: Rect): Promise<string | undefined>;
}

export interface Reader {
  read(still: Still, onItem: (item: ReadItem) => void, options?: ReadOptions): Promise<SnapReading>;
}

export interface PipelineDeps {
  libraryId: string;
  tray: StoreApi<TrayStore>;
  store: StoreApi<PipelineStore>;
  snaps: SnapStore;
  recognition: Reader;
  api: PipelineApi;
  crops: CropMaker;
  art: ArtDeps;
  /** #438 stage 2: posts the cover still to :verify-cover when a close call stays ambiguous. */
  coverVerify: CoverVerifyDeps;
  /** CAM-3e: a release id when this crop is something the person has confirmed before. Leave it out and sending never waits for a crop. */
  localMatch?: (crop: { uri: string }) => Promise<string | undefined>;
  /**
   * #809: sends a shelf snap's still to the server's shelf reader once `identify` has answered, while the server says it can read
   * shelves. Leave it out and nothing is ever sent (an older server, or a build without it).
   */
  shelf?: ShelfUploadDeps;
  newId?: () => string;
  now?: () => number;
}

const randomId = () =>
  'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, (c) => {
    const r = Math.floor(Math.random() * 16);
    return (c === 'x' ? r : (r & 0x3) | 0x8).toString(16);
  });

/** Snaps being read right now, across screens, so a screen that opens again does not read the same snap twice. */
const reading = new Set<string>();

/** How long to wait after a 429 when the server did not say, and the limits on what it says. */
const DEFAULT_WAIT_MS = 5_000;
const MIN_WAIT_MS = 1_000;
const MAX_WAIT_MS = 2 * 60_000;

/** A picture the server answers with an error of its own (500) is tried this many times, with a longer wait after each, then parked. */
const MAX_TRIES = 5;
const FIRST_RETRY_MS = 5_000;
const MAX_RETRY_MS = 60_000;
/** 502, 503 and 504 say the server is not there (a gateway in front of it, or it is starting), which is nobody's fault but the connection's. */
const isServerAway = (status: number) => status === 502 || status === 503 || status === 504;
const retryWait = (failures: number) => Math.min(MAX_RETRY_MS, FIRST_RETRY_MS * 2 ** (failures - 1));

const SLOW_DOWN = 'The server asked us to slow down. Your pictures are saved and will finish in a moment.';
const TOO_BIG = 'A picture had too many items to look up at once. Take it again from a bit closer.';
const CANNOT_SEND = "Couldn't look up a picture, so nothing was added from it. Take it again.";
const PARKED = "Couldn't send a picture. It stays on this phone and is tried again when the scanner opens.";
const NOTHING_READ = "Couldn't read that. Move a little closer.";
const READ_FAILED = "Couldn't read that picture. Try taking it again.";

const isSnapInUse = (error: ApiError) => error.problem.code === 'scan.snap_in_use' || (error.problem.type?.endsWith('scan.snap_in_use') ?? false);

const boxKey = (snapId: string, localId: string) => `${snapId}:${localId}`;
const sameBox = (a: Rect | undefined, b: Rect | undefined) => JSON.stringify(a) === JSON.stringify(b);

export class SnapPipeline {
  private barcodeInView: () => boolean = () => false;
  private onOutcome: (found: boolean) => void = () => undefined;
  private flushing: Promise<void> | undefined;
  private readonly crops = new Map<string, { box: Rect | undefined; task: Promise<string | undefined> }>();
  private readonly artTried = new Set<string>();
  private artChain: Promise<void> = Promise.resolve();
  private unsubscribe: (() => void) | undefined;
  /** After a 429: nothing is sent before this time (ms since the epoch). */
  private holdUntil = 0;
  /** Bound covers waiting for their answer, by snap: leaving the scanner is per screen, so it stays out of the store. */
  private readonly boundDone = new Map<string, () => void>();
  /** Stopped: the screen is gone or the library was switched. Nothing it still waits for is drawn into the cards. */
  private stopped = false;
  /** Failed sends of each snap the server answered 500 for, when each may be tried again, and the ones given up on for this run. */
  private readonly failures = new Map<string, number>();
  private readonly retryAt = new Map<string, number>();
  private readonly parked = new Set<string>();
  private sessionBody: () => CreateScanSessionRequest = () => ({});
  private onNotice: (message: string | null) => void = () => undefined;
  private noticed = false;

  private readonly upgrades: ShelfUpgrades;

  constructor(private readonly deps: PipelineDeps) {
    this.upgrades = sharedShelfUpgrades(deps, () => this.now());
    this.upgrades.setNothingHandler(() => this.onOutcome(false)); // the pipeline store holds what is said about it
  }

  /** A barcode that can be read right now wins over a picture. */
  setBarcodeProbe(probe: () => boolean) {
    this.barcodeInView = probe;
  }

  /** Told after each read whether it found anything, so repeated misfires raise auto-snap's thresholds. */
  setOutcomeHandler(handler: (found: boolean) => void) {
    this.onOutcome = handler;
  }

  /**
   * The session context (where finds go, their status, what is being scanned) a session made by a picture starts with. Read at
   * the moment the session is made, so it is whatever the person has chosen by then. Without it a session starts empty.
   */
  setSessionBody(provider: () => CreateScanSessionRequest) {
    this.sessionBody = provider;
  }

  /** Told when a picture the person took is dropped (a message), and when the next one is read fine (null). */
  setNoticeHandler(handler: (message: string | null) => void) {
    this.onNotice = handler;
  }

  /** Starts watching for close calls and picks up snaps a killed app left half-read. */
  start() {
    // Not stop(): that would give up the shelf uploads a killed app left waiting, which this start picks up.
    this.unsubscribe?.();
    this.stopped = false;
    this.unsubscribe = useCardsStore.subscribe(() => this.scanForCloseCalls());
    this.scanForCloseCalls();
    // Every snap still here has unresolved work: pin it before trimming, so retention never takes it.
    for (const snap of this.deps.store.getState().snaps) {
      if (snap.libraryId === this.deps.libraryId) this.deps.snaps.pin(snap.snapId);
    }
    void this.deps.snaps.prune();
    this.resume();
    this.upgrades.begin();
  }

  stop() {
    this.stopped = true;
    this.unsubscribe?.();
    this.unsubscribe = undefined;
    // The shelf uploads are not stopped here: they belong to the scan, not to this screen (a library switch or sign-out stops them).
  }

  /** Whether a photo with no readable text can still be named by the server: its picture alone is sent. */
  private serverCanSee(shotKind: ShotKind | undefined) {
    const shelf = this.deps.shelf;
    if (!shelf?.coverEnabled()) return false;
    return isSingleItemShot(shotKind) || (shotKind === 'shelf_segment' && shelf.enabled());
  }

  /** Whether an answer for `sessionId` still belongs on screen: the scanner is still open and the scan was not discarded or replaced. */
  private isCurrent(sessionId: string) {
    return !this.stopped && this.deps.tray.getState().sessionId === sessionId;
  }

  /**
   * One picture from the shutter or auto-snap. Resolves once it is read and sent (or queued): true when the phone read nothing on it and
   * the server's reader is still to say what it is.
   */
  async onSnap(event: SnapEvent, options: { recognition?: Reader; bound?: { candidateId: string; onDone(): void } } = {}): Promise<boolean> {
    // A barcode in view wins: the barcode path reads it, no picture is sent. An imported picture is not what the camera sees.
    // A bound shutter capture is deliberate (one row waits for it), so it wins back.
    if (event.trigger !== 'import' && !options.bound && this.barcodeInView()) {
      await discardPicture(event.photo.uri); // the scaled snap is not used: nothing of it stays on the phone
      return false;
    }
    // Review's "Snap cover" is one item by definition, whatever the framing said.
    const shotKind: ShotKind = options.bound ? 'single_cover' : event.shotKind;
    const { store, snaps } = this.deps;
    const snapId = (this.deps.newId ?? randomId)();
    const photoUri = trackPicture(event.photo.uri, snapId); // the scaled snap: deleted once the store has its own copy
    store.getState().addSnap({
      snapId,
      libraryId: this.deps.libraryId,
      trigger: event.trigger,
      shotKind,
      segmentId: (this.deps.newId ?? randomId)(),
      createdAt: this.now(),
      thumbUri: event.photo.uri,
      phase: 'reading',
      sent: false,
      items: [],
      unreadableCount: 0,
      ...(options.bound ? { boundCandidateId: options.bound.candidateId } : {}),
    });
    if (options.bound) this.boundDone.set(snapId, options.bound.onDone);
    reading.add(snapId);
    snaps.pin(snapId); // unresolved from here until it is dropped, swept or sent and settled
    const stored = await snaps.saveStill(snapId, event.photo);
    if (stored) {
      store.getState().setSnapThumb(snapId, stored.stillUri); // the receipt line shows the store's copy, not the file about to go
      await discardPicture(photoUri);
      if (!store.getState().snaps.some((s) => s.snapId === snapId)) void this.drop(snapId); // cleared while it was being kept
    }
    const still: Still = stored
      ? { uri: stored.stillUri, width: stored.width, height: stored.height }
      : { uri: event.photo.uri, width: event.photo.width, height: event.photo.height };
    // A shutter picture (and a cover snapped for a Review row) is deliberate: if it comes to nothing the person is told.
    const deliberate = event.trigger === 'shutter' || !!options.bound;
    const wordless = await this.read(snapId, still, options.recognition ?? this.deps.recognition, shotKind, deliberate);
    await this.flush();
    return wordless;
  }

  /** Returns true when nothing was read on the phone and the picture waits for the server's reader instead. */
  private async read(snapId: string, still: Still, recognition: Reader, shotKind?: ShotKind, deliberate = false): Promise<boolean> {
    const { store } = this.deps;
    reading.add(snapId);
    try {
      // The reader routes on what the framing said (#504): a cover shot reads as one item, a shelf shot splits.
      const result = await recognition.read(
        still,
        (item) => {
          store.getState().upsertItem(snapId, picItemOf(item));
          this.makeCrop(snapId, still, item);
        },
        { shotKind },
      );
      const items = result.items.map(picItemOf);
      // Nothing read on the phone, but the server can look at the picture: a cover, or a shelf when its shelf reader is on too.
      // A photo taken without saying what it is (`unknown`) goes as a cover.
      const snap = store.getState().snaps.find((s) => s.snapId === snapId);
      const bound = !!snap?.boundCandidateId;
      const sentAs = shotKind === 'unknown' ? ('single_cover' as const) : shotKind;
      // Auto-snap framing a "shelf" with no words often only means its gate fired: that picture is not sent.
      const misfire = snap?.trigger === 'auto' && sentAs === 'shelf_segment';
      const forTheServer = items.length === 0 && !bound && !misfire && this.serverCanSee(sentAs);
      store.getState().finishRead(snapId, {
        items,
        unreadableCount: result.unreadableCount,
        engine: result.engine,
        fellBackFrom: result.fellBackFrom,
        printKind: result.printKind,
        ...(forTheServer && shotKind === 'unknown' ? { shotKind: sentAs } : {}),
      });
      for (const item of result.items) this.makeCrop(snapId, still, item);
      if (forTheServer) {
        this.notify(null);
        return true;
      } else if (items.length === 0) {
        // Nothing found: the line fades out. It costs nothing, and the person hears about it only if they took it on purpose.
        void this.drop(snapId);
        this.onOutcome(false);
        if (deliberate) this.notify(NOTHING_READ);
      } else {
        this.onOutcome(true);
        this.notify(null);
      }
    } catch (error) {
      logger.warn(`A picture could not be read: ${error instanceof Error ? error.message : String(error)}`);
      void this.drop(snapId); // a picture that cannot be read is dropped, never a crash
      this.onOutcome(false);
      if (deliberate) this.notify(READ_FAILED);
    } finally {
      reading.delete(snapId);
    }
    return false;
  }

  /** Tells the screen a one-line message, or that the last one is out of date. Silence is not repeated. */
  private notify(message: string | null) {
    if (message === null && !this.noticed) return;
    this.noticed = message !== null;
    this.onNotice(message);
  }

  /** A snap that will not be used: off the receipt, out of the snap store, and none of its picture files left. */
  private async drop(snapId: string) {
    this.boundDone.delete(snapId); // a dropped bound cover answers nothing; the binding stays for the next shutter
    this.deps.store.getState().removeSnap(snapId);
    this.upgrades.recheck();
    useCardsStore.getState().dropLocal(snapId);
    this.deps.snaps.unpin(snapId);
    await Promise.all([this.deps.snaps.forget(snapId), discardPicturesOf(snapId)]);
  }

  /** The crop of one item, kept on the phone. The read does not wait for it. */
  private makeCrop(snapId: string, still: Still, item: ReadItem) {
    const key = boxKey(snapId, item.localId);
    // A piece the guard left boxless marks no place: no crop of it, and no box kept (the row has a title and lines, not a spot on the photo).
    const box = item.boxless ? undefined : item.box;
    if (this.crops.get(key) && sameBox(this.crops.get(key)?.box, box)) return;
    const task = (async () => {
      const made = box ? await this.deps.crops.thumb(still, box).catch(() => undefined) : undefined;
      const cropUri = made ? trackPicture(made, snapId) : undefined;
      const saved = await this.deps.snaps.saveItem(snapId, { localId: item.localId, text: item.text, box }, cropUri);
      // The store keeps its own copy of the crop, so the one that was made is deleted; with no copy it is the only one and stays
      // for the receipt, unless the snap is gone already.
      if (cropUri && (saved?.cropUri || !this.deps.snaps.get(snapId))) await discardPicture(cropUri);
      const uri = saved?.cropUri ?? (cropUri && !this.deps.snaps.get(snapId) ? undefined : cropUri);
      if (uri) this.deps.store.getState().setThumb(snapId, item.localId, uri);
      return uri;
    })().catch(() => undefined);
    this.crops.set(key, { box, task });
  }

  /** Re-reads snaps the app was killed in the middle of, from the still the snap store kept. */
  private resume() {
    for (const snap of this.deps.store.getState().snaps) {
      if (snap.libraryId !== this.deps.libraryId || snap.phase !== 'reading' || reading.has(snap.snapId)) continue;
      const stored = this.deps.snaps.get(snap.snapId);
      if (!stored) {
        // The still is gone too (the OS emptied the cache): count it, never silently complete it.
        this.deps.store.getState().noteOrphaned();
        void this.drop(snap.snapId);
        continue;
      }
      const still: Still = { uri: stored.stillUri, width: stored.width, height: stored.height };
      reading.add(snap.snapId);
      void this.read(snap.snapId, still, this.deps.recognition, snap.shotKind).then(() => this.flush());
    }
  }

  /** Sends every read snap that has not been sent, one `identify` per snap, oldest first. */
  flush(): Promise<void> {
    this.upgrades.run(); // a shelf photo waiting for the connection or for a busy server is tried again with every flush
    if (this.now() < this.holdUntil) return Promise.resolve(); // the server asked us to slow down (429)
    this.flushing ??= this.sendWaiting().finally(() => {
      this.flushing = undefined;
    });
    return this.flushing;
  }

  private now() {
    return (this.deps.now ?? Date.now)();
  }

  private async sendWaiting() {
    const { tray } = this.deps;
    const refused: string[] = [];
    try {
      await this.sendEach(refused);
    } finally {
      // Said once the send is over, so a snap that did go through after it cannot wipe what the person needs to know. A snap
      // given up on keeps being mentioned (unless something more urgent is on the line) for as long as it waits on the phone.
      const message = refused.at(-1) ?? (this.hasParked() && !tray.getState().problem ? PARKED : undefined);
      if (message) tray.getState().setOnline(tray.getState().online, message);
    }
  }

  private async sendEach(refused: string[]) {
    const { store, tray, api } = this.deps;
    const classify = flushDeps(this.deps.libraryId).classify;
    let resets = 0;
    const renamed = new Set<string>();
    for (;;) {
      if (this.stopped) return; // the screen is gone or the library was switched: what is waiting stays for the next time it opens
      // Barcodes first: identify waits while the tray still holds codes the server has not confirmed. The tray's own
      // flush sends them; the next pipeline flush tries again. A tray with a problem of its own (a refused batch, a
      // signed-out user) does not hold pictures up: only waiting work waits. Art-scores chain off identify's answers
      // and crops stay local, so the reconnect order is barcodes, then identify in shoot order, then art, then crops (§9).
      const unsentCodes = tray.getState().lines.some((l) => l.sentCopies < l.copies);
      if (unsentCodes && !tray.getState().problem) return;
      const next = store
        .getState()
        .snaps.filter((s) => s.libraryId === this.deps.libraryId && s.phase === 'read' && !s.sent && this.mayTry(s.snapId))
        .sort((a, b) => a.createdAt - b.createdAt)[0];
      if (!next) return;
      if (this.barcodeInView() && !next.boundCandidateId) return; // held until the barcode is out of view; a bound cover is deliberate
      let identifying = false;
      let sessionId: string | null = null; // the scan this send is for
      try {
        await this.findLocalMatches(next);
        if (this.stopped) return;
        const snap = store.getState().snaps.find((s) => s.snapId === next.snapId);
        if (!snap) continue; // removed while waiting
        if (snap.items.length === 0 && !this.serverCanSee(snap.shotKind)) {
          // Read for a server that no longer says it can read it: there is nothing to send.
          if (snap.trigger !== 'auto') store.getState().noteLost(snap.libraryId, 'failed');
          await this.drop(snap.snapId);
          continue;
        }
        sessionId = tray.getState().sessionId;
        if (!sessionId && snap.boundCandidateId) {
          // It was taken for a row of a scan that is over. A new scan has no such row, so none is made for it (#964).
          refused.push(CANNOT_SEND);
          await this.drop(snap.snapId);
          continue;
        }
        if (!sessionId) {
          const made = await api.createSession(this.deps.libraryId, this.sessionBody());
          // A scan can have taken the tray meanwhile (Undo, or one coming back): it is not replaced, the picture goes into it.
          sessionId = tray.getState().sessionId ?? made;
          tray.getState().setSessionId(sessionId);
        }
        identifying = true;
        this.upgrades.hold(snap.snapId); // a cover's rows wait for the server's read, however they arrive
        const candidates = await api.identify(sessionId, identifyRequestOf(snap));
        identifying = false;
        const byLocalId: Record<string, string> = {};
        for (const c of candidates) if (c.localId) byLocalId[c.localId] = c.id;
        store.getState().markSent(snap.snapId, sessionId, byLocalId); // the server has it, whoever is looking
        this.failures.delete(snap.snapId);
        // The answer was asked for a scan that may be over by now (a Discard): it goes nowhere. The server's read is still asked
        // for when only the library was switched; the session snapshot brings the cards back if the person returns to it.
        if (tray.getState().sessionId !== sessionId) return;
        if (this.stopped && this.upgrades.isStopped) {
          this.upgrades.consider(snap.snapId);
          return;
        }
        // A scanner that only closed (Review is a tap away) still draws the answer: the scan is the same one.
        // Rows the server skipped already (a repeat, a fragment) follow the one rule for skipped rows: no card, kept as skipped.
        const cards = useCardsStore.getState();
        announce(cards.merge(candidates.filter((c) => c.decision !== 'rejected')));
        cards.skip(candidates.filter((c) => c.decision === 'rejected'), { needCard: false });
        tray.getState().setOnline(true);
        this.upgrades.consider(snap.snapId); // the server's read follows, if it has one
        if (!this.stopped) this.finishBound(snap.snapId); // the row is upgraded now; a bound screen leaves
      } catch (error) {
        const status = error instanceof ApiError ? error.status : undefined;
        if (identifying && error instanceof ApiError && status !== undefined && status >= 500 && !isServerAway(status)) {
          // The server is there and fell over on this picture. Another one may go through, so this one waits its turn
          // (a little longer each time) and is parked after a few tries, so it can neither hold the others up nor be retried forever.
          this.noteFailure(next.snapId, refused);
          if (!tray.getState().online) tray.getState().setOnline(true);
          continue;
        }
        if (identifying && sessionId && isSessionClosed(error)) {
          // The server finished the scan and the phone had not heard (#964): the picture goes to a new one.
          if (!(await letGoIfFinished(error, sessionId, { tray, libraryId: this.deps.libraryId }))) return; // nobody can say yet: it waits
          tray.getState().setOnline(true);
          if (resets++ > 0) return;
          continue;
        }
        if (error instanceof ApiError && status === 429) {
          // Too many requests (docs/04): keep the snap, wait as long as the server said, then send it again unchanged.
          const wait = Math.min(MAX_WAIT_MS, Math.max(MIN_WAIT_MS, error.retryAfterMs ?? DEFAULT_WAIT_MS));
          this.holdUntil = this.now() + wait;
          tray.getState().setOnline(true, SLOW_DOWN);
          return;
        }
        if (error instanceof ApiError && status === 409 && isSnapInUse(error) && !renamed.has(next.snapId)) {
          // That id is held by another session. This picture has not been sent to this one, so it goes under a new id.
          renamed.add(next.snapId);
          store.getState().setSendId(next.snapId, (this.deps.newId ?? randomId)());
          continue;
        }
        const outcome = classify(error);
        if (outcome.offline) {
          tray.getState().setOnline(false); // the lines show QUEUED and the next flush tries again with the same snapId
          return;
        }
        if (outcome.resetSession) {
          // The scan session is gone. Its rows still hold the snapIds of what was sent to it, so every snap still waiting is
          // sent to the new session under a new id. A scan that took the tray meanwhile is not the one that is gone.
          if (sessionId) tray.getState().dropSession(sessionId);
          tray.getState().setOnline(true);
          for (const waiting of store.getState().snaps) {
            if (waiting.libraryId === this.deps.libraryId && waiting.phase === 'read' && !waiting.sent)
              store.getState().setSendId(waiting.snapId, (this.deps.newId ?? randomId)());
          }
          if (resets++ > 0) return; // twice in one send: the next flush tries again
          continue;
        }
        if (status === 401) {
          tray.getState().setOnline(true, outcome.message); // signed out: the read waits; signing in again sends it
          return;
        }
        // The server refused this one for good (400, 413 and the like); trying again would only refuse again. The person is told.
        refused.push(status === 413 ? TOO_BIG : CANNOT_SEND);
        await this.drop(next.snapId);
      }
    }
  }

  /** Whether a snap may be tried now: not given up on, and not still waiting out its last failure. */
  private mayTry(snapId: string) {
    return !this.parked.has(snapId) && (this.retryAt.get(snapId) ?? 0) <= this.now();
  }

  private hasParked() {
    return this.deps.store.getState().snaps.some((s) => this.parked.has(s.snapId));
  }

  private noteFailure(snapId: string, refused: string[]) {
    const failures = (this.failures.get(snapId) ?? 0) + 1;
    this.failures.set(snapId, failures);
    if (failures < MAX_TRIES) {
      this.retryAt.set(snapId, this.now() + retryWait(failures));
      return;
    }
    this.parked.add(snapId);
    this.retryAt.delete(snapId);
    logger.warn(`A picture was parked after ${failures} failed sends.`);
    refused.push(PARKED);
  }

  /** A bound cover got its answer: the waiting screen leaves. Once only; a later flush finds nothing to finish. */
  private finishBound(snapId: string) {
    const done = this.boundDone.get(snapId);
    if (!done) return;
    this.boundDone.delete(snapId);
    done();
  }

  /**
   * CAM-3e's hook: an item the person has confirmed before is sent with its release, and drawn as a local card at once. Sending
   * waits only as long as the crops take.
   */
  private async findLocalMatches(snap: PicSnap) {
    const match = this.deps.localMatch;
    if (!match) return;
    for (const item of snap.items) {
      if (item.payload.localMatchReleaseId) continue;
      const uri = await this.crops.get(boxKey(snap.snapId, item.localId))?.task;
      if (!uri) continue;
      const releaseId = await match({ uri }).catch(() => undefined);
      if (!releaseId || this.stopped) continue;
      this.deps.store.getState().setPayload(snap.snapId, item.localId, { ...item.payload, localMatchReleaseId: releaseId });
      this.showLocalCard(snap, item, releaseId);
    }
  }

  /**
   * A repeat of something the person confirmed before gets its card at once, from the match on the phone, offline too. It is a
   * display-only card until the server answers; the server's word replaces it (and verifies the release it was sent with).
   */
  private showLocalCard(snap: PicSnap, item: PicItem, releaseId: string) {
    const cards = useCardsStore.getState();
    const id = `${LOCAL_PREFIX}${snap.snapId}:${item.localId}`;
    if (cards.local[id] || Object.values(cards.byId).some((c) => c.localId === item.localId)) return;
    cards.showLocal({
      id,
      seq: 0,
      source: 'picture_apple_model',
      rawCode: null,
      symbology: null,
      visibleText: item.title || item.text,
      localId: item.localId,
      box: null,
      boxSource: null,
      resolution: 'matched',
      score: 1,
      artDistance: null,
      needsArt: false,
      needsCoverVerify: false,
      release: { id: releaseId, title: item.title || UNKNOWN_ITEM },
      inferred: null,
      alternatives: null,
      decision: 'undecided',
      copies: 1,
      alreadyOwnedCount: 0,
      ownedAt: null,
      createdItemId: null,
      changeSeq: 0,
      edits: null,
      userEdited: false,
      pendingReason: null,
      retryAfter: null,
    } as unknown as CandidateDto);
  }

  /** The scan this snap was sent to is over: its lines leave the receipt. */
  sweep() {
    const { store, tray } = this.deps;
    const before = store.getState().snaps.map((s) => s.snapId);
    store.getState().sweep(tray.getState().sessionId, this.deps.libraryId);
    this.upgrades.recheck(); // the scan is over: a shelf photo still on its way is aborted
    const after = new Set(store.getState().snaps.map((s) => s.snapId));
    for (const snapId of before) {
      if (after.has(snapId)) continue;
      useCardsStore.getState().dropLocal(snapId);
      this.deps.snaps.unpin(snapId); // the scan is over: retention may take the still again
      void discardPicturesOf(snapId);
    } // the snap store keeps its own copies for its retention
  }

  /** Remove a picture item: gone from the queue and the cards, and queued for reject so Review will not add it — even after a restart. */
  removeItem(snapId: string, localId: string) {
    const { store, tray } = this.deps;
    const item = store.getState().snaps.find((s) => s.snapId === snapId)?.items.find((i) => i.localId === localId);
    store.getState().removeItem(snapId, localId);
    if (!store.getState().snaps.some((s) => s.snapId === snapId)) {
      this.deps.snaps.unpin(snapId);
      void discardPicturesOf(snapId); // the last item is gone: the scaled snap that stayed for its receipt line goes too
    }
    useCardsStore.getState().dropLocal(snapId, localId);
    const card = item && this.cardOf(item);
    const sessionId = tray.getState().sessionId;
    if (card && sessionId) {
      useCardsStore.getState().remove(card.id);
      getDiscardOutbox().enqueue({ libraryId: this.deps.libraryId, sessionId, candidateId: card.id });
      void flushDiscardOutbox({ libraryId: this.deps.libraryId }).catch(() => undefined);
    } else if (card) {
      useCardsStore.getState().remove(card.id);
    }
  }

  private cardOf(item: PicItem): CandidateDto | undefined {
    const { byId } = useCardsStore.getState();
    const all = { ...useCardsStore.getState().holding, ...byId }; // a card still waiting for the server's read is removed too
    return (item.candidateId ? all[item.candidateId] : undefined) ?? Object.values(all).find((c) => c.localId === item.localId);
  }

  // ---- close calls ----------------------------------------------------------------------------------------------

  private scanForCloseCalls() {
    for (const card of Object.values(useCardsStore.getState().byId)) {
      if (!card.needsArt || this.artTried.has(card.id) || !this.itemFor(card)) continue;
      this.artTried.add(card.id); // once: a failure leaves the card as it is
      this.artChain = this.artChain.then(() => this.compareAndReport(card.id)).catch(() => undefined);
    }
  }

  private itemFor(card: CandidateDto): { snap: PicSnap; item: PicItem } | undefined {
    for (const snap of this.deps.store.getState().snaps) {
      if (snap.libraryId !== this.deps.libraryId) continue; // the same title scanned in another library is another picture
      const item = snap.items.find((i) => i.candidateId === card.id || (!!card.localId && i.localId === card.localId));
      if (item) return { snap, item };
    }
    return undefined;
  }

  private async pictureOf(snap: PicSnap, item: PicItem): Promise<ItemPicture | undefined> {
    await this.crops.get(boxKey(snap.snapId, item.localId))?.task;
    const stored = this.deps.snaps.get(snap.snapId);
    const kept = stored?.items.find((i) => i.localId === item.localId);
    if (kept?.cropUri) return { uri: kept.cropUri };
    if (stored && kept?.box) return { uri: stored.stillUri, box: kept.box };
    if (stored && snap.items.length === 1) return { uri: stored.stillUri }; // a single item: the whole picture is the item
    return undefined;
  }

  private async compareAndReport(candidateId: string) {
    const sessionId = this.deps.tray.getState().sessionId;
    const card = useCardsStore.getState().byId[candidateId];
    if (!sessionId || !card?.needsArt) return;
    const found = this.itemFor(card);
    if (!found) return;
    const picture = await this.pictureOf(found.snap, found.item);
    if (!picture) return;
    const distances = await compareArtwork(this.deps.art, card, picture);
    if (!this.isCurrent(sessionId)) return; // the scan is over (or the library was switched) while the covers were compared
    let current = card;
    if (distances) {
      try {
        const updated = await this.deps.api.scoreArt(sessionId, candidateId, distances);
        if (!this.isCurrent(sessionId)) return;
        if (updated) {
          announce(useCardsStore.getState().merge([updated]));
          current = useCardsStore.getState().byId[candidateId] ?? updated;
        }
      } catch (error) {
        // The server has hidden this row and wants nothing compared for it. Anything else leaves the card as it was: Pick one.
        if (error instanceof ApiError && codeIs(error, 'scan.art_not_needed')) return;
      }
    }
    // #438 stage 2: still an ambiguous close call the server wants verified — the on-device comparison
    // could not run (provider books carry no artwork URLs) or could not settle it (a recorded :art comes back
    // needsArt=false with needsCoverVerify=true, #486). The server compares the cover photo itself; anything it
    // answers merges, anything else leaves the card as it was.
    if (current.resolution !== 'ambiguous' || !current.needsCoverVerify) return;
    const capture = coverCaptureOf(this.deps.snaps, found.snap, found.item);
    if (!capture) return;
    const verified = await verifyCoverPhoto(this.deps.coverVerify, this.deps.api, sessionId, current, capture);
    if (verified && this.isCurrent(sessionId)) announce(useCardsStore.getState().merge([verified]));
  }
}
