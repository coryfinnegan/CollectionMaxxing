// Review's brain: the session's candidates, the owner's draft choices, the commit (once) and the Undo toast.
import { useQueryClient } from '@tanstack/react-query';
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useStore } from 'zustand';
import type { StoreApi } from 'zustand/vanilla';
import type { CandidateDto, CommitResultDto, DecideCandidateRequest, ReleaseDto } from '@/api/generated/models';
import { newIdempotencyKey } from '@/features/item/etag';
import { invalidateLibraryItems } from '@/features/item/useItem';
import { useCardsStore } from '@/features/scan/cards/cardsStore';
import { getPipelineStore } from '@/features/scan/pipeline/pipelineStore';
import { syncLibrary } from '@/features/offline/sync';
import { flushDiscardOutbox, withoutDiscarded } from '@/features/scan/session/discards';
import { snapshotGate, watchDecisions } from '@/features/scan/session/rowDecisions';
import { isSingleItemShot } from '@/features/scan/shotkind/shotKind';
import { loadSessionSnapshot, mergeSnapshotIntoCards } from '@/features/scan/session/sessionApi';
import { addedCount, askScan, cardIds, holdScan, isFinished, isSessionGone, letGoOfScan } from '@/features/scan/session/finished';
import { watchReopen } from '@/features/scan/session/reopened';
import { shownLibraryId, useShownLibrary } from '@/features/scan/session/shownLibrary';
import { loadSessionMemory, resolveReviewDefaults } from '@/features/scan/session/sessionContext';
import { useLibraryRole } from '@/features/scan/session/useScanSession';
import { getTrayStore, watchSignOut } from '@/features/scan/tray/storage';
import type { TrayStore } from '@/features/scan/tray/trayStore';
import { haptics } from '@/lib/haptics';
import { ApiError } from '@/lib/http';
import { friendlyError } from '@/lib/problem';
import { commitDraft, decideForCommit, discardCandidates, loadIntoCards, patchCandidate, rowsNotAdded, searchCandidate, skipCandidate, undoCommit } from './api';
import { holdLate, type Late } from './carryOver';
import { canCommit, groupCandidates, groupOf, reviewable } from './grouping';
import { emptyWalk, stillReadingLine, undoWalk, type Answer, type WalkState } from './walk';
import { getWalkStore } from './walkStore';
import { flushProvisionalOutbox, keepAsUnverified } from './provisionals';
import { contextWorkIdsFor } from './searchContext';
import { skippedCandidates, skippedRows } from './skipped';
import { addCount, addedLine, commitBody, committable, emptyDraft, isChecked, picked, selectedPick, withCopies, type Draft, type LineOverride, type ReviewStatus } from './plan';

/** How long the "Added 11 items" toast offers Undo (docs/06 M5). */
export const UNDO_MS = 10_000;

/** `sessionId` and `undoKey` are what Undo needs: the session the commit closed, and the key that makes a retried Undo the same request. */
export type Toast = { message: string; sessionId: string; libraryId: string; /** The added scan's own tray: Undo can be tapped after a library switch. */ tray: StoreApi<TrayStore>; undoKey: string; canUndo: boolean; /** An Undo was sent and its answer never came: the server may have undone it. */ unsure?: boolean; warning?: string | null };

/** Undo was refused: it is too late (the commit is a couple of minutes old) or an item was changed since. The items stay as they are. */
const UNDO_REFUSED = "Couldn't undo. These items were added a while ago or have changed since, so they stay in your library.";

/** Undone, but another scan took the tray before the server answered: the undone one waits its turn. */
const UNDO_COMES_BACK = "Taken out of your library. This scan comes back after the one you're on.";

/** A new scan has started since the commit, so reopening the old one would lose the new one. The items stay. */
const UNDO_NEW_SCAN = "Couldn't undo because you've started a new scan. The items stay in your library.";

/** No answer to Add: it may have added them. Sending the same Add again finds out. */
const ADD_UNCONFIRMED = "Couldn't confirm the add. Tap Add again. Nothing is added twice.";

/** No answer to Undo, or no way to ask what it did. */
const UNDO_UNCONFIRMED = "Couldn't confirm the undo. Tap Undo again.";

/** No answer, or a server that fell over: the request may have been carried out. A refusal is an answer. */
const answerLost = (error: unknown) => !(error instanceof ApiError) || error.status >= 500;

/** A 409's title is only "Conflict": the server's own sentence says why. */
const refusal = (error: unknown) => (error instanceof ApiError && error.status === 409 && error.problem.detail) || friendlyError(error);

/** The longest a card waits for what the server chose after a decision. */
export const DECISION_WAIT_MS = 3_000;

const isCoverRow = (c: CandidateDto) => isSingleItemShot(c.shotKind ?? undefined);

/** Waits for `work`, but no longer than the person should. */
const withinWait = (work: Promise<unknown>) =>
  new Promise<void>((resolve) => {
    const timer = setTimeout(resolve, DECISION_WAIT_MS);
    void work.finally(() => {
      clearTimeout(timer);
      resolve();
    });
  });

/** The codes that have a card now. */
function codesSeen(): string[] {
  const { byId, skipped, holding } = useCardsStore.getState();
  return [byId, skipped, holding].flatMap((part) => Object.values(part)).flatMap((c) => c.rawCode ?? []);
}

/** The codes of listed rows the person could have added with this tap and did not: those in `adding` are not among them. */
function codesLeft(listed: readonly CandidateDto[], adding: readonly CandidateDto[]): string[] {
  const ids = new Set(adding.map((c) => c.id));
  return listed.filter((c) => !ids.has(c.id) && (canCommit(c, groupOf(c)) || groupOf(c) === 'pick')).flatMap((c) => c.rawCode ?? []);
}

/** The rows of the button's number that the scan, as the server has it, holds no item for. */
const missing = (rows: readonly CandidateDto[], counted: readonly CandidateDto[]) => counted.filter((c) => !rows.some((r) => r.id === c.id && r.createdItemId)).length;

export function useReview({
  libraryId,
  sessionId,
  store = getTrayStore(libraryId),
  undoMs = UNDO_MS,
}: {
  libraryId: string;
  sessionId: string | null;
  store?: StoreApi<TrayStore>;
  undoMs?: number;
}) {
  const { role, canAdd } = useLibraryRole(libraryId);
  useShownLibrary();
  const queryClient = useQueryClient();
  const byId = useCardsStore((s) => s.byId);
  const [draft, setDraft] = useState<Draft>(emptyDraft);
  const [loading, setLoading] = useState(!!sessionId);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [rowErrors, setRowErrors] = useState<Record<string, string>>({});
  const [rowBusy, setRowBusy] = useState<Record<string, boolean>>({});
  const [discardingAll, setDiscardingAll] = useState(false);
  /** Rows whose keep is queued offline: still visible T2 rows until the keep lands. */
  const [queued, setQueued] = useState<Record<string, boolean>>({});
  const [committing, setCommitting] = useState(false);
  const [commitError, setCommitError] = useState<string | null>(null);
  const [toast, setToast] = useState<Toast | null>(null);
  const [celebration, setCelebration] = useState<{ key: number; message: string } | null>(null);
  const [inStore, setInStore] = useState(false);
  /** The session's skipped rows (#709). They are not cards, so Review keeps its own copy: loaded with the session, added to by Skip, left by Put back. */
  const [skipped, setSkipped] = useState<CandidateDto[]>([]);
  const pristine = useRef(true); // a choice made before the session answers wins over its defaults
  const inFlight = useRef(false);
  const undoing = useRef(false);
  /** Rows whose copies were changed on this screen: the commit says their number, whether or not the change was answered. */
  const recounted = useRef(new Set<string>());
  /** The number a tap on More or Fewer copies asked for, shown in place of the server's until that change is answered. */
  const [asked, setAsked] = useState<Readonly<Record<string, number>>>({});
  /** Per row: the newest tap, and the change on its way. One at a time, so an older one cannot land on top of a newer one. */
  const taps = useRef(new Map<string, number>());
  const changing = useRef(new Map<string, Promise<unknown>>());
  /** Rows an Add was tapped with: their number stays as it was at that tap, even when the change then fails. */
  const tappedToAdd = useRef(new Set<string>());
  const unask = useCallback((id: string) => setAsked(({ [id]: _was, ...rest }) => rest), []);
  const attempt = useRef<{ signature: string; body: string; key: string } | null>(null);
  /**
   * The scan of an Add that got no answer (the server may have added it), with the codes the person saw at that Add, and each
   * request that went out for it: sent again as it was, the one that landed gets its own answer, and with it the Undo.
   */
  const unconfirmed = useRef<{ sessionId: string; saw: ReadonlySet<string>; sends: readonly (() => Promise<CommitResultDto>)[] } | null>(null);
  /** Codes too late for the last Add: they wait while its Undo is offered. */
  const late = useRef<Late | null>(null);
  const left = useRef(false);
  const celebrationKey = useRef(0);
  /** The scan of an Add whose outcome is not known: it stays on the phone, so the same Add can be sent again (#964). */
  const unanswered = useRef<(() => void) | null>(null);
  /** Goes up when this screen is left, or shows another scan: from then on nothing here can send that Add again. */
  const shownScan = useRef(0);
  useEffect(
    () => () => {
      shownScan.current += 1;
      unanswered.current?.();
      unanswered.current = null;
    },
    [sessionId],
  );

  /** The Undo of this scan's Add (of any, with no id) is over: its late codes go to the next scan. Not while it is on its way. */
  const offerOver = useCallback((id?: string) => {
    if (undoing.current || (id && late.current?.sessionId !== id)) return;
    late.current?.send();
    late.current = null;
  }, []);
  useEffect(() => {
    left.current = false;
    return () => {
      left.current = true;
      offerOver();
    };
  }, [offerOver]);

  const dismissCelebration = useCallback(() => setCelebration(null), []);

  const list = useMemo(() => reviewable(Object.values(byId)).map((c) => (asked[c.id] === undefined ? c : { ...c, copies: asked[c.id]! })), [byId, asked]);
  // The walk (#833): one card at a time, saved per session so it survives a kill and a trip to the camera.
  const walkStore = getWalkStore();
  const savedWalk = useStore(walkStore, (s) => (sessionId ? s.walks[sessionId] : undefined));
  const walk = useMemo(() => savedWalk ?? emptyWalk(), [savedWalk]);
  const updateWalk = useCallback(
    (change: (w: WalkState) => WalkState) => {
      if (sessionId) walkStore.getState().update(sessionId, change);
    },
    [sessionId, walkStore],
  );
  // A row the server skips while Review is open (its own read of a shelf photo arrives late, #809) is kept by the cards store as
  // skipped (one rule for every path, see cardsStore): it joins the skipped rows here, with its reason and Put back.
  const serverSkipped = useCardsStore((s) => s.skipped);
  // A row the person added on the walk that the server skipped and that the add could not reach (offline, or refused): the add
  // wins. It counts in Add N and is accepted again, first thing, by the commit.
  const rescued = useMemo(
    () => Object.values(serverSkipped).filter((c) => draft.checked[c.id] === true && (!!c.release || !!draft.picks[c.id])),
    [serverSkipped, draft.checked, draft.picks],
  );
  const skippedList = useMemo(() => {
    const known = new Set(skipped.map((c) => c.id));
    const kept = new Set(rescued.map((c) => c.id));
    const carded = new Set(list.map((c) => c.id)); // a row that is a card again is not skipped any more
    const rows = [...skipped, ...skippedCandidates(Object.values(serverSkipped)).filter((c) => !known.has(c.id) && !kept.has(c.id))];
    return skippedRows(rows.filter((c) => !carded.has(c.id)));
  }, [skipped, serverSkipped, rescued, list]);
  const groups = useMemo(() => groupCandidates(list), [list]);
  // Photos with no card yet: a cover whose card is held, and a photo nothing was read on, however long the server takes. Adding
  // closes the scan without the ones being read, and those not sent yet go into the next scan, so it takes a second, deliberate
  // tap. A photo auto-snap took that shows no words holds nothing back.
  const held = useCardsStore((s) => s.held);
  const snaps = useStore(getPipelineStore(), (s) => s.snaps);
  const waitingPhotos = snaps.filter(
    (s) =>
      s.libraryId === libraryId &&
      (!s.sent || s.sessionId === sessionId) &&
      !(s.trigger === 'auto' && s.items.length === 0) &&
      ((s.sent && !!held[s.snapId]) || (s.phase === 'read' && s.items.length === 0 && (!s.sent || !!s.shelfUpload))),
  );
  const unreadPhotos = waitingPhotos.length;
  const unsentPhotos = waitingPhotos.filter((s) => !s.sent).length;
  const snapsLost = useStore(getPipelineStore(), (s) => s.lost.some((l) => l.libraryId === libraryId));
  // Photos still being read for this scan, here or on the server: their finds join as they arrive.
  const reading = stillReadingLine(
    snaps.filter((s) => s.libraryId === libraryId && (!s.sent || s.sessionId === sessionId) && (s.phase === 'reading' || !s.sent || !!s.shelfUpload)).length,
  );
  const count = addCount(list, draft) + rescued.length;

  useEffect(() => {
    if (!sessionId) {
      setSkipped([]);
      setLoading(false);
      return;
    }
    let alive = true;
    setLoading(true);
    setLoadError(null);
    const letGo = (id: string) => {
      useCardsStore.getState().endSession(id);
      store.getState().dropSession(id);
    };
    // Kept until the load says what became of the scan, so what is queued for a finished one does not take it away first.
    const release = holdScan(sessionId);
    const untouched = watchReopen(sessionId);
    // Queued keeps and queued discards go first (a kill or a dead zone left them waiting), then the fresh snapshot.
    flushProvisionalOutbox({ libraryId, onStale: () => alive && void loadIntoCards(sessionId).catch(() => {}) })
      .catch(() => {})
      .then(() => flushDiscardOutbox({ libraryId }).catch(() => 0))
      .then(() => loadIntoCards(sessionId))
      .then((session) => {
        if (!alive) return;
        // Finished on the server (#964): the phone lets go of it. What was added is said, except for a scan that had come back.
        if (isFinished(session.status)) {
          if (!untouched()) return; // Undo put it back while the load was on its way
          const returned = store.getState().returned === sessionId;
          release();
          letGoOfScan(store, sessionId, libraryId);
          if (session.status === 'committed' && !returned && session.added > 0) {
            const message = addedLine(session.added, 0);
            setToast({ message, sessionId, libraryId, tray: store, undoKey: newIdempotencyKey(), canUndo: false });
          }
          return;
        }
        setInStore(session.channel === 'in_store');
        setSkipped(session.skipped);
        if (!pristine.current) return;
        const defaults = resolveReviewDefaults(session, loadSessionMemory(libraryId));
        setDraft((d) => ({ ...d, addTo: defaults.addTo, status: defaults.status }));
      })
      .catch((e) => {
        if (!alive) return;
        if (isSessionGone(e) && store.getState().returned === sessionId) return letGo(sessionId);
        setLoadError(`${friendlyError(e)} What you scanned is still saved.`);
      })
      .finally(() => {
        release();
        if (alive) setLoading(false);
      });
    return () => {
      alive = false;
    };
  }, [sessionId, libraryId, store]);

  // A decision or a search on a cover's row can make the server choose that cover's card again (#941); it never does for a shelf.
  // The decision answers with one row, and the scanner that follows the events is not under Review on every path, so the rest is
  // fetched here. The person waits for it only so long; what arrives later still counts, unless they have acted on the row since.
  const [serverGone, setServerGone] = useState<ReadonlySet<string>>(new Set());
  /** Discards of a cover's row still being answered: another card may be about to take its place. */
  const [settling, setSettling] = useState(0);
  useEffect(() => {
    if (!sessionId) return;
    let alive = true;
    const begin = snapshotGate();
    const stop = watchDecisions((decidedIn) => {
      const scan = store.getState().sessionId;
      const shown = Object.keys(useCardsStore.getState().byId);
      return async (decided) => {
        if (decidedIn !== sessionId || inFlight.current || !decided.some(isCoverRow)) return;
        const own = new Set(decided.map((c) => c.id));
        const apply = begin();
        const fetched = loadSessionSnapshot(sessionId)
          .then((snapshot) => {
            // Added or discarded meanwhile: its rows must not come back into the cards.
            if (!alive || store.getState().sessionId !== scan) return;
            const rows = apply(snapshot.candidates);
            if (!rows) return;
            mergeSnapshotIntoCards(
              rows.filter((c) => !own.has(c.id)),
              sessionId,
            );
            const skippedNow = useCardsStore.getState().skipped;
            setServerGone((gone) => new Set([...gone, ...shown.filter((id) => !own.has(id) && skippedNow[id])]));
            const fresh = new Set(rows.map((c) => c.id));
            setSkipped((before) => [...skippedCandidates(withoutDiscarded(rows)), ...before.filter((c) => !fresh.has(c.id))]);
          })
          .catch(() => undefined); // offline: the next load shows it
        await withinWait(fetched);
      };
    });
    return () => {
      alive = false;
      stop();
    };
  }, [sessionId, store]);

  /** A discard of a cover's row shows as waiting until what the server chose instead is here, or the wait is over. */
  const settle = async (rows: readonly CandidateDto[], discarding: Promise<void>) => {
    if (!rows.some(isCoverRow)) return discarding;
    setSettling((n) => n + 1);
    try {
      await withinWait(discarding);
    } finally {
      setSettling((n) => n - 1);
    }
  };

  useEffect(() => {
    if (!toast) return;
    if (!toast.canUndo) offerOver(toast.sessionId);
    const timer = setTimeout(() => {
      setToast(null);
      offerOver(toast.sessionId);
    }, undoMs);
    return () => clearTimeout(timer);
  }, [toast, undoMs, offerOver]);

  /** Takes the added scan off the phone's screen and tray. Its codes with no card in `saw` are held for the next scan. */
  const closeAdded = (id: string, saw: ReadonlySet<string>, close: () => void) => {
    setSkipped([]); // its skipped rows can no longer be put back
    // The commit said the numbers: a change still waiting its turn is not sent, and none of them is shown over the server's.
    for (const [row, tap] of taps.current) taps.current.set(row, tap + 1);
    tappedToAdd.current.clear();
    setAsked({});
    // A code with no card on screen may have reached the server too late to be added: it moves to the next scan.
    const unseen = store.getState().lines.filter((l) => !saw.has(l.code));
    close();
    offerOver(); // a newer Add: an earlier one's offer is over
    if (unseen.length > 0) late.current = holdLate(id, unseen, store);
    setDraft(emptyDraft());
    if (left.current) offerOver();
  };

  /**
   * The server says this scan was added, and no answer of this phone's did: it is said as after a restart, and there is no Undo.
   * The scan is let go of unless `keep`, when rows are still listed for the same Add to name.
   */
  const sayAdded = (id: string, added: number, saw: ReadonlySet<string>, keep = false, leftOut = 0) => {
    setCommitError(null);
    if (!keep) {
      unanswered.current?.();
      unanswered.current = null;
      unconfirmed.current = null;
      attempt.current = null;
      if (store.getState().sessionId === id) closeAdded(id, saw, () => letGoOfScan(store, id, libraryId));
      offerOver(); // there is no Undo to wait for
      walkStore.getState().forget(id);
    }
    void invalidateLibraryItems(queryClient, libraryId);
    void syncLibrary(libraryId);
    if (added > 0) setToast({ message: addedLine(added, leftOut), sessionId: id, libraryId, tray: store, undoKey: newIdempotencyKey(), canUndo: false });
  };

  const saying = useRef(sayAdded); // the newest one, for the answer below
  useEffect(() => {
    saying.current = sayAdded;
  });

  // The events can tell what became of an Add that got no answer: a row has an item. The server is asked whether it was the Add.
  const rowsWithItems = useMemo(() => Object.values(byId).filter((c) => c.createdItemId).length, [byId]);
  useEffect(() => {
    if (commitError !== ADD_UNCONFIRMED || !sessionId || rowsWithItems === 0) return;
    let alive = true;
    loadSessionSnapshot(sessionId)
      .then((session) => {
        const was = unconfirmed.current;
        if (!alive || inFlight.current || was?.sessionId !== sessionId || session.status !== 'committed') return;
        // Still listed: a row on screen that the scan just read holds no item for. The events can lag behind it.
        const withItem = new Set(session.candidates.filter((c) => c.createdItemId).map((c) => c.id));
        const listedStill = reviewable(Object.values(useCardsStore.getState().byId)).some((c) => !withItem.has(c.id));
        saying.current(sessionId, addedCount(session.candidates), was.saw, listedStill);
      })
      .catch(() => undefined); // the message stays, and Add asks again
    return () => {
      alive = false;
    };
  }, [commitError, rowsWithItems, sessionId]);

  const update = (patch: Partial<Draft>) => {
    pristine.current = false;
    setDraft((d) => ({ ...d, ...patch }));
  };
  const override = useCallback((id: string, change: LineOverride) => {
    pristine.current = false;
    setDraft((d) => ({ ...d, overrides: { ...d.overrides, [id]: { ...d.overrides[id], ...change } } }));
  }, []);
  const setChecked = useCallback((id: string, checked: boolean) => {
    pristine.current = false;
    setDraft((d) => ({ ...d, checked: { ...d.checked, [id]: checked } }));
  }, []);

  /** Stages a pick-one tap: radio behavior, so tapping the selected edition again changes nothing. The commit resolves it. */
  const select = useCallback((c: CandidateDto, release: ReleaseDto) => {
    pristine.current = false;
    setDraft((d) => (d.picks[c.id] === release.id ? d : { ...d, picks: { ...d.picks, [c.id]: release.id } }));
  }, []);

  /** Runs one row's server call with a busy flag and its own friendly error. True when it went through. */
  const onRow = useCallback(async (id: string, action: () => Promise<unknown>): Promise<boolean> => {
    setRowBusy((b) => ({ ...b, [id]: true }));
    setRowErrors(({ [id]: _cleared, ...rest }) => rest);
    try {
      await action();
      return true;
    } catch (error) {
      setRowErrors((e) => ({ ...e, [id]: friendlyError(error) }));
      return false;
    } finally {
      setRowBusy((b) => ({ ...b, [id]: false }));
    }
  }, []);

  // Only the open scan's walk is kept: a scan committed or discarded since leaves nothing behind. (With no scan open nothing is
  // pruned here: a Review opened before its tray loads must not wipe the walk it is about to resume.)
  useEffect(() => {
    if (sessionId) walkStore.getState().keepOnly(sessionId);
  }, [sessionId, walkStore]);
  // An answer given offline is in the saved walk, not on the server yet: it goes back into the draft, so Add still counts it.
  useEffect(() => {
    if (!sessionId) return;
    const accepted = (walkStore.getState().walks[sessionId]?.stack ?? []).filter((a) => a.kind === 'accepted');
    if (accepted.length === 0) return;
    setDraft((d) => ({
      ...d,
      checked: { ...d.checked, ...Object.fromEntries(accepted.map((a) => [a.id, true])) },
      picks: { ...d.picks, ...Object.fromEntries(accepted.filter((a) => a.releaseId).map((a) => [a.id, a.releaseId!])) },
    }));
  }, [sessionId, walkStore]);

  /**
   * Add to collection: the row is in the draft at once and the server hears now (the same PATCH the commit sends, moved earlier), so a
   * late server read cannot skip a row the person already accepted. Offline, or refused, it stays in the draft and goes at Add.
   */
  const accept = useCallback(
    async (c: CandidateDto, release?: ReleaseDto | null) => {
      if (!sessionId || !canAdd) return;
      pristine.current = false;
      const pick = !!release && groupOf(c) === 'pick';
      setDraft((d) => ({ ...d, checked: { ...d.checked, [c.id]: true }, picks: pick ? { ...d.picks, [c.id]: release.id } : d.picks }));
      try {
        await patchCandidate(sessionId, c.id, pick ? { releaseId: release.id } : { decision: 'accepted' });
      } catch {
        // Offline or refused: the draft holds the answer, and the commit sends it.
      }
    },
    [sessionId, canAdd],
  );

  /** Takes one answer back: the tick goes back to what it was, and the server hears the row is undecided again. */
  const reverse = useCallback(
    async (answer: Answer, c: CandidateDto | undefined): Promise<boolean> => {
      if (!sessionId || !canAdd) return false;
      pristine.current = false;
      setDraft((d) => {
        const { [answer.id]: _was, ...checked } = d.checked;
        const { [answer.id]: _pick, ...picks } = d.picks;
        return { ...d, checked: answer.prevChecked === undefined ? checked : { ...checked, [answer.id]: answer.prevChecked }, picks };
      });
      if (answer.kind === 'left') return true;
      if (answer.kind === 'skipped') {
        if (!c) return false;
        return onRow(c.id, async () => {
          await patchCandidate(sessionId, c.id, { decision: 'undecided' });
          setSkipped((rows) => rows.filter((r) => r.id !== c.id));
        });
      }
      // Accepted: the draft no longer adds it; the server is told when it can be (offline the draft alone keeps it out).
      await patchCandidate(sessionId, answer.id, { decision: 'undecided' }).catch(() => undefined);
      return true;
    },
    [sessionId, canAdd, onRow],
  );

  /** Undo on the walk: steps back one card and reverses its answer. A skip needs the server to come back; offline it stays. */
  const undoLast = useCallback(
    async (find: (id: string) => CandidateDto | undefined) => {
      const { state, answer } = undoWalk(walk);
      if (!answer) return;
      if (await reverse(answer, find(answer.id))) updateWalk(() => state);
    },
    [walk, reverse, updateWalk],
  );

  const requireSession = (): string => {
    if (!sessionId || !canAdd) throw new Error('read-only');
    return sessionId;
  };

  /** Discards the whole Not found group at once: one queueing, one flush, one reseed of the counters. */
  const discardAll = useCallback(
    async (rows: readonly CandidateDto[]) => {
      if (!sessionId || !canAdd || rows.length === 0) return;
      setDiscardingAll(true);
      try {
        await settle(rows, discardCandidates({ libraryId, sessionId, candidates: rows, tray: store }));
      } finally {
        setDiscardingAll(false);
      }
    },
    [libraryId, sessionId, canAdd, store],
  );

  /** "Keep as unverified": the row's crop goes up with the keep, and only with the keep. */
  const keep = useCallback(
    async (c: CandidateDto, cropUri?: string) => {
      setRowBusy((b) => ({ ...b, [c.id]: true }));
      setRowErrors(({ [c.id]: _cleared, ...rest }) => rest);
      try {
        const result = await keepAsUnverified({ libraryId, canEdit: canAdd, sessionId, candidate: c, cropUri });
        if (result.ok && result.queued) {
          setQueued((q) => ({ ...q, [c.id]: true }));
        } else if (!result.ok && result.reason === 'stale') {
          if (sessionId) await loadIntoCards(sessionId).catch(() => {}); // already kept: the fresh snapshot drops the row
        } else if (!result.ok && result.reason === 'failed') {
          setRowErrors((e) => ({ ...e, [c.id]: result.message ?? friendlyError(new Error('failed')) }));
        }
      } finally {
        setRowBusy((b) => ({ ...b, [c.id]: false }));
      }
    },
    [libraryId, canAdd, sessionId],
  );

  const commit = async ({ without = false } = {}) => {
    if (inFlight.current || !canAdd || !sessionId || count === 0 || (unreadPhotos > 0 && !without)) return; // a second tap while the first is running is ignored
    inFlight.current = true;
    setCommitting(true);
    setCommitError(null);
    // The scan stays on the phone while Add is on its way: a code or a photo refused meanwhile waits for the answer.
    unanswered.current?.();
    unanswered.current = null;
    const release = holdScan(sessionId);
    const view = shownScan.current;
    const rowsOfThisScan = cardIds(); // at the tap: after a wait the tray and the cards can be another scan's
    const before = unconfirmed.current?.sessionId === sessionId ? unconfirmed.current : null;
    const retrying = !!before;
    /** An Add that stops before the commit is sent. After a lost answer, it can no longer be said that nothing was added. */
    const stopped = (error: unknown, words: string) => {
      if (retrying && answerLost(error)) unanswered.current = holdScan(sessionId);
      setCommitError(!retrying ? words : answerLost(error) ? ADD_UNCONFIRMED : refusal(error));
      inFlight.current = false;
      setCommitting(false);
      release();
    };
    // Only what was listed at the tap is added: a row can arrive during the awaits below, and nobody has seen it.
    const listed = new Set([...list, ...rescued].map((c) => c.id));
    const counted = [...committable(list, draft), ...picked(list, draft), ...rescued]; // the rows the button's number is
    // The codes the person has decided on: those with a card at the first Add, and on a retry also those left unticked since.
    const saw = new Set(before ? [...before.saw, ...codesLeft(list, counted)] : codesSeen());
    for (const c of counted) tappedToAdd.current.add(c.id);
    let sent = false;
    // What the phone still owes the server goes first. A keep or a discard queued offline would be refused once the commit
    // closes the session, and a discarded row that was accepted on a scanner card would still be added.
    await flushProvisionalOutbox({ libraryId, onStale: () => void loadIntoCards(sessionId).catch(() => {}) }).catch(() => 0);
    await flushDiscardOutbox({ libraryId }).catch(() => 0);
    // Staged pick-one selections resolve first: each chosen edition PATCHes its row, which lands
    // matched and checked, so the one commit below adds exactly what Add N counted. A pick that
    // cannot be saved stops the whole commit: nothing is added then.
    const flushed: string[] = [];
    for (const c of rescued) {
      try {
        const pick = draft.picks[c.id];
        await decideForCommit(sessionId, c.id, pick ? { releaseId: pick } : { decision: 'accepted' });
        flushed.push(c.id);
      } catch (error) {
        stopped(error, `${friendlyError(error)} Nothing was added, and your picks are still checked.`);
        return;
      }
    }
    for (const c of picked(list, draft)) {
      const option = selectedPick(draft, c);
      if (!option) continue;
      setRowBusy((b) => ({ ...b, [c.id]: true }));
      setRowErrors(({ [c.id]: _cleared, ...rest }) => rest);
      try {
        await decideForCommit(sessionId, c.id, { releaseId: option.id });
        flushed.push(c.id);
        setChecked(c.id, true); // the tap chose this edition: it stays in the commit even when owned
      } catch (error) {
        setRowErrors((e) => ({ ...e, [c.id]: friendlyError(error) }));
        setRowBusy((b) => ({ ...b, [c.id]: false }));
        stopped(error, 'A pick could not be saved. Nothing was added, and your picks are still checked.');
        return;
      }
      setRowBusy((b) => ({ ...b, [c.id]: false }));
    }
    // `counted` is as it was at the tap: a change still on its way has not been shown yet.
    const settled: Draft = withCopies({ ...draft, checked: { ...draft.checked, ...Object.fromEntries(flushed.map((id) => [id, true])) } }, counted, recounted.current);
    const fresh = reviewable(Object.values(useCardsStore.getState().byId)).filter((c) => listed.has(c.id));
    const chosen = committable(fresh, settled);
    // The key is tied to the exact request: the same key with different options is refused by the server.
    const body = JSON.stringify(commitBody(settled, chosen.map((c) => c.id)));
    const signature = `${chosen.map((c) => `${c.id}:${c.copies}`).join(',')}|${body}`;
    // After a lost answer a row can have arrived. The server ties the key to the options alone, and only the same key gets the
    // first answer back.
    const same = attempt.current?.signature === signature || (retrying && attempt.current?.body === body);
    if (!attempt.current || !same) attempt.current = { signature, body, key: newIdempotencyKey() };
    const { key } = attempt.current;
    const again = () => commitDraft(sessionId, fresh, settled, key);
    try {
      // Added already, after a lost answer: the earlier request can be the one that landed, with other numbers than this one.
      const result = await commitDraft(sessionId, fresh, settled, key, () => (sent = true)).catch(async (error: unknown) => {
        if (error instanceof ApiError && error.problem.code === 'scan.already_committed') {
          for (const earlier of before?.sends ?? []) {
            const first = await earlier().catch(() => undefined);
            if (first) return first;
          }
        }
        throw error;
      });
      // A retry can get the first Add's answer, whose number can be for other rows: only the scan says which went in. It is
      // read before anything is let go of, and until it is, the Add stays unconfirmed, with its key and rows.
      const after =
        retrying && result.created > 0
          ? await loadSessionSnapshot(sessionId).catch(() => {
              throw new Error('the added scan could not be read'); // whatever the reason: it counts as no answer
            })
          : null;
      unconfirmed.current = null;
      if (result.created === 0) {
        // Nothing went in, so the scan is still open: it stays. A new key, or the server would repeat this answer.
        attempt.current = null;
        const reloaded = await loadIntoCards(sessionId).then(
          () => true,
          () => false,
        );
        const still = new Set(committable(reviewable(Object.values(useCardsStore.getState().byId)), settled).map((c) => c.id));
        // Without the reload the phone cannot say what is still checked.
        setCommitError(reloaded && chosen.every((c) => still.has(c.id)) ? 'Nothing was added, and your picks are still checked.' : 'Nothing was added.');
        return;
      }
      attempt.current = null;
      // The session is closed, and it is taken off the phone now, before any wait (#962): the person can start the next scan
      // during one, and nothing after it may touch that. Its rows go (the ones not added would otherwise return, ticked, in the
      // next Review and fail there), and so do the tray lines the server has in full. Scans still waiting on the phone stay and
      // start the next session.
      const held = store.getState().sessionId;
      if (held === null || held === sessionId) {
        // The cards are shared by the libraries: after a switch during Add they are the other library's, and only these rows go.
        const shown = shownLibraryId();
        if (shown && shown !== libraryId) useCardsStore.getState().closeScan(sessionId, rowsOfThisScan);
        else useCardsStore.getState().endSession(sessionId, rowsOfThisScan);
        closeAdded(sessionId, saw, () => store.getState().closeSession());
      } else {
        useCardsStore.getState().closeScan(sessionId, rowsOfThisScan); // the tray has moved on to another scan already
      }
      walkStore.getState().forget(sessionId); // the scan is added: its walk is over
      // Fewer items than the button's rows ask for: a row is missing, or only copies of one. The session says which.
      let leftOut = 0;
      if (after) leftOut = missing(after.candidates, counted);
      else if (result.created < counted.reduce((n, c) => n + c.copies, 0)) await withinWait(rowsNotAdded(sessionId, counted).then((n) => (leftOut = n)));
      // The library list shows the new items by itself (#448): no pull-to-refresh.
      await invalidateLibraryItems(queryClient, libraryId);
      void syncLibrary(libraryId); // the offline "do I own this" copy learns the new items now, not at the next sync
      const message = addedLine(result.created, leftOut);
      celebrationKey.current += 1;
      setCelebration({ key: celebrationKey.current, message });
      setToast({
        message,
        sessionId,
        libraryId,
        tray: store,
        undoKey: newIdempotencyKey(),
        canUndo: true,
      });
      void haptics.succeed();
    } catch (error) {
      // No answer, or a server that fell over: it may have added them. Sending the same Add again finds out.
      // Kept only while the same Add can still be tapped here. Left meanwhile, nothing would ever let it go again.
      let lost = answerLost(error);
      if (error instanceof ApiError && error.problem.code === 'scan.already_committed') {
        const session = await loadSessionSnapshot(sessionId).catch(() => undefined);
        if (session?.status === 'committed') return sayAdded(sessionId, addedCount(session.candidates), saw, false, missing(session.candidates, counted));
        lost = true; // it cannot be read now: Add asks again
      }
      if (lost && sent) unconfirmed.current = { sessionId, saw, sends: [...(before?.sends ?? []), again] };
      if (shownScan.current === view && lost) unanswered.current = holdScan(sessionId);
      // Once a commit has gone out with no answer, it can no longer be said that nothing was added.
      if (retrying) setCommitError(lost ? ADD_UNCONFIRMED : refusal(error));
      else setCommitError(lost && sent ? ADD_UNCONFIRMED : `${friendlyError(error)} Nothing was added, and your picks are still checked.`);
    } finally {
      release();
      inFlight.current = false;
      setCommitting(false);
    }
  };

  const undo = async () => {
    if (!toast?.canUndo || undoing.current) return;
    // Scans that were waiting on the phone may already have started a new session. Reopening this one would strand them. A scan
    // that came back to the tray is not a new one: this one can wait behind it.
    const tray = toast.tray;
    const { sessionId: current, returned } = tray.getState();
    // Once an Undo may have reached the server it is sent again whatever is on the tray: the same key gets the first answer.
    if (!toast.unsure && current && current !== toast.sessionId && current !== returned) {
      setToast({ ...toast, message: UNDO_NEW_SCAN, canUndo: false });
      return;
    }
    undoing.current = true;
    setCelebration(null); // undone is not a moment to celebrate
    const signedOut = watchSignOut();
    try {
      let restored = false;
      // The commit closed the tray's session: Review has the session and its results back now. That happens the moment the
      // server answers, before any wait, and never over a scan started meanwhile (#962).
      // The cards are shared by the libraries: the rows go back onto them only while the added scan's library is shown.
      const itsLibraryIsShown = () => {
        const shown = shownLibraryId();
        return !signedOut() && (!shown || shown === toast.libraryId);
      };
      const dropLate = () => {
        if (late.current?.sessionId === toast.sessionId) late.current.drop();
      };
      const restore = () => {
        dropLate(); // the reopened scan has them
        if (signedOut()) return false; // nothing of this account is written any more
        const held = tray.getState().sessionId;
        restored = held === null || held === toast.sessionId;
        if (restored) {
          useCardsStore.getState().reopen(toast.sessionId);
          tray.getState().takeBack(toast.sessionId);
          setDraft(emptyDraft());
        } else {
          tray.getState().comeBackLater(toast.sessionId);
        }
        return restored && itsLibraryIsShown();
      };
      const sayUndone = async () => {
        if (signedOut()) return;
        // The taken-back items leave the library list by themselves (#448).
        await invalidateLibraryItems(queryClient, toast.libraryId);
        void syncLibrary(toast.libraryId); // the taken-back items leave the offline "do I own this" copy too
        setToast({ ...toast, message: restored ? 'Undone. What you scanned is back in Review.' : UNDO_COMES_BACK, canUndo: false });
      };
      try {
        await undoCommit(toast.sessionId, toast.undoKey, restore, itsLibraryIsShown);
      } catch (error) {
        // Refused because the items are not as they were: an earlier Undo with the same key can have changed them (#964). Only
        // the scan says whether it did.
        const changed = error instanceof ApiError && error.problem.code === 'scan.undo_items_changed';
        const scan = changed ? await askScan(toast.sessionId) : undefined;
        if (scan === 'open') {
          if (restore()) await loadIntoCards(toast.sessionId, itsLibraryIsShown).catch(() => {});
        } else {
          if (error instanceof ApiError && error.status === 409 && scan !== 'unknown') {
            // It was never undone, so there is nothing to come back.
            if (toast.unsure && tray.getState().sessionId !== toast.sessionId) tray.getState().dropSession(toast.sessionId);
            setToast({ ...toast, message: UNDO_REFUSED, canUndo: false });
          } else {
            // No answer, or a server that fell over: it may be undone. The scan is remembered, so it cannot be lost: it comes back
            // after the current one, and is let go of without a word if the server still calls it added.
            const unsure = scan === 'unknown' || answerLost(error);
            if (unsure) dropLate(); // that scan comes back, with them
            if (unsure && !signedOut()) tray.getState().comeBackLater(toast.sessionId);
            // Once an Undo may have reached the server, the phone cannot say where the items are.
            const message = unsure || toast.unsure ? UNDO_UNCONFIRMED : `${friendlyError(error)} The items are still in your library.`;
            setToast({ ...toast, message, canUndo: true, unsure: toast.unsure || unsure });
          }
          return;
        }
      }
      await sayUndone();
    } finally {
      undoing.current = false;
      if (left.current) offerOver();
    }
  };

  return {
    role,
    canAdd,
    sessionId,
    loading,
    loadError,
    list,
    groups,
    draft,
    inStore,
    count,
    committing,
    unreadPhotos,
    unsentPhotos,
    lost: snapsLost,
    reading,
    commitError,
    toast,
    celebration,
    dismissCelebration,
    rowErrors,
    rowBusy,
    discardingAll,
    queued,
    keep,
    discardAll,
    isChecked: (c: CandidateDto) => isChecked(draft, c),
    /** Sets one row's tick (the walk's Leave it). */
    tick: (c: CandidateDto, checked: boolean) => setChecked(c.id, checked),
    canCheck: (c: CandidateDto) => canAdd && canCommit(c, groupOf(c)),
    toggle: (c: CandidateDto) => setChecked(c.id, !isChecked(draft, c)),
    pickOf: (c: CandidateDto) => selectedPick(draft, c),
    select,
    setAddTo: (locationId: string | null) => update({ addTo: locationId }),
    setStatus: (status: ReviewStatus) => update({ status }),
    override,
    skipped: skippedList,
    /** Rows a decision's answer made the server skip: the walk passes over them. */
    serverGone,
    settling: settling > 0,
    accept,
    reverse,
    walk,
    updateWalk,
    undoLast,
    skip: (c: CandidateDto) =>
      onRow(c.id, async () => {
        await skipCandidate(requireSession(), c.id);
        setSkipped((rows) => [...rows.filter((r) => r.id !== c.id), { ...c, decision: 'rejected', skipReason: null }]);
      }),
    /** Puts a skipped row back into review: it is undecided again and shows in its normal group. */
    putBack: (c: CandidateDto) =>
      onRow(c.id, async () => {
        await patchCandidate(requireSession(), c.id, { decision: 'undecided' });
        setSkipped((rows) => rows.filter((r) => r.id !== c.id));
      }),
    discard: (c: CandidateDto) => onRow(c.id, () => settle([c], discardCandidates({ libraryId, sessionId: requireSession(), candidates: [c], tray: store }))),
    setCopies: (c: CandidateDto, copies: number) => {
      const next = Math.max(1, copies);
      const tap = (taps.current.get(c.id) ?? 0) + 1;
      const newest = () => taps.current.get(c.id) === tap;
      taps.current.set(c.id, tap);
      recounted.current.add(c.id);
      tappedToAdd.current.delete(c.id);
      setAsked((now) => ({ ...now, [c.id]: next }));
      return onRow(c.id, async () => {
        const send = (changing.current.get(c.id) ?? Promise.resolve()).then(async () => {
          if (newest()) await patchCandidate(requireSession(), c.id, { copies: next });
        });
        changing.current.set(c.id, send.catch(() => undefined));
        try {
          await send;
          if (newest()) unask(c.id);
        } catch (error) {
          if (!newest()) return; // a newer tap has taken over
          if (!tappedToAdd.current.has(c.id)) unask(c.id); // back to the last number the server gave
          throw error;
        }
      });
    },
    edit: (c: CandidateDto, edits: Pick<DecideCandidateRequest, 'format' | 'platform' | 'edition'>) => onRow(c.id, () => patchCandidate(requireSession(), c.id, edits)),
    search: (c: CandidateDto, text: string) => onRow(c.id, () => searchCandidate(requireSession(), c.id, text, contextWorkIdsFor(c, list))),
    commit,
    undo,
    dismissToast: () => {
      setToast(null);
      offerOver();
    },
  };
}
