// Result cards: the session's candidates by id, merged from the barcode responses, the event stream and the
// polling fallback. The same candidate arriving twice (response + stream) is one card.
import { create } from 'zustand';
import type { CandidateDto } from '@/api/generated/models';

export type CardEvent = 'owned' | 'new' | 'added' | 'not_found';

/** Whether the candidate was added to the library by a T0 auto-add that still stands (#341). */
export const isAutoCommitted = (c: Pick<CandidateDto, 'createdItemId'>): boolean => c.createdItemId != null;

/** What the phone should say about a candidate once it is no longer pending; undefined for no sound at all. */
export function announcementFor(
  c: Pick<CandidateDto, 'resolution' | 'alreadyOwnedCount' | 'createdItemId'>,
): CardEvent | undefined {
  if (isAutoCommitted(c)) return 'added';
  if (c.resolution === 'not_found') return 'not_found';
  if (c.resolution === 'matched' || c.resolution === 'ambiguous') return c.alreadyOwnedCount > 0 ? 'owned' : 'new';
  return undefined;
}

/** Where a copy of a candidate sits in the order of its changes. `seq` stays put when a candidate is updated, so `changeSeq` leads. */
const changeOrder = (c: Partial<Pick<CandidateDto, 'seq' | 'changeSeq'>>): number | undefined => c.changeSeq ?? c.seq;

type CardsState = {
  byId: Record<string, CandidateDto>;
  /** When each card first appeared (1, 2, 3...), so an update never moves a card to the front. */
  order: Record<string, number>;
  /** Candidates already announced with a haptic, so a repeat or a reconnect stays quiet. */
  announced: Record<string, true>;
  /**
   * Cards the phone drew itself from a local feature-print match (CAM-3e2), by id (`local:<snapId>:<localId>`). They are not the
   * server's candidates: Review, commit and every action read `byId` only, so nothing can add one. The server's candidate for the same
   * `localId` replaces its local card the moment it arrives.
   */
  local: Record<string, CandidateDto>;
  /**
   * Rows the server skipped (a repeat, a fragment, "the server read this shelf differently"...). The one rule for every way such a
   * row arrives (an `identify` or `:read-shelf` answer, the event stream, a snapshot, in any order, any number of times): the row has
   * no card (Review does not list it as a row to add) and is kept here, so its receipt line stays settled and Review's Skipped section
   * shows it with its reason and Put back. A later non-rejected copy (Put back) takes it out again.
   */
  skipped: Record<string, CandidateDto>;
  /**
   * Covers the PC is reading (#935), by snap: the ids the phone gave their items. A row for one of them that arrives while its snap is
   * here waits in `holding` instead of showing, so a wrong card never flashes up and then changes. A row already shown is never hidden.
   */
  held: Record<string, readonly string[]>;
  /** The rows waiting behind `held`, by id. Like a skipped row they have no card: Review, commit and every action read `byId`. */
  holding: Record<string, CandidateDto>;
  /**
   * The scans closed on this phone (added), by session, with the rows each had here (#962). An answer asked for before the close can
   * land after it: every row arrives through `merge` or `skip`, and neither takes one of a closed scan. Undo reopens the scan.
   */
  closed: Record<string, readonly string[]>;
  /** Closes one scan and takes away only these rows: another scan's cards are on the phone. */
  closeScan(sessionId: string, ids: readonly string[]): void;
  reopen(sessionId: string): void;
  hold(snapId: string, localIds: readonly string[]): void;
  /** The wait is over: the snap's rows join the cards. Returns the ones that deserve a haptic now, as `merge` does. */
  release(snapId: string): { id: string; event: CardEvent }[];
  /** The scan is over (or the library switched): the snap's waiting rows are forgotten, never shown. */
  drop(snapId: string): void;
  /**
   * Moves server-skipped rows out of the cards into `skipped`. A row with no card and not already skipped is ignored unless
   * `needCard` is false (an `identify` answer, which is where a snap's rows first arrive). An older copy never overwrites a newer one.
   */
  skip(rows: readonly CandidateDto[], options?: { needCard?: boolean; sessionId?: string }): void;
  /** Merges candidates. Returns the ones that deserve a haptic now (first time they leave pending). */
  merge(incoming: Partial<CandidateDto>[], options?: { announce?: boolean; sessionId?: string }): { id: string; event: CardEvent }[];
  setDecision(id: string, candidate: CandidateDto): void;
  showLocal(card: CandidateDto): void;
  /** Takes away the local cards of one snap, or of one item of it. */
  dropLocal(snapId: string, localId?: string): void;
  remove(id: string): void;
  /**
   * The session was committed and is closed: its candidates leave, so the next scan starts clean (a leftover row would show up
   * ticked in the next Review and fail its commit). The phone's own cards stay: they belong to pictures not sent yet.
   */
  endSession(sessionId?: string, ids?: readonly string[]): void;
  reset(): void;
};

/** The rows an answer may still put on the phone: none of a closed scan. */
function stillOpen<T extends Partial<CandidateDto>>(closed: CardsState['closed'], rows: readonly T[], sessionId: string | undefined): T[] {
  if (sessionId && closed[sessionId]) return [];
  const gone = new Set(Object.values(closed).flat());
  return rows.filter((row) => !gone.has(row.id!));
}

export const useCardsStore = create<CardsState>((set, get) => ({
  byId: {},
  order: {},
  announced: {},
  local: {},
  skipped: {},
  held: {},
  holding: {},
  closed: {},
  closeScan(sessionId, ids) {
    const without = (rows: Record<string, CandidateDto>) => Object.fromEntries(Object.entries(rows).filter(([id]) => !ids.includes(id)));
    const { byId, skipped, holding, closed } = get();
    set({ byId: without(byId), skipped: without(skipped), holding: without(holding), closed: { ...closed, [sessionId]: ids } });
  },
  reopen(sessionId) {
    if (!get().closed[sessionId]) return;
    const { [sessionId]: _open, ...closed } = get().closed;
    set({ closed });
  },
  hold(snapId, localIds) {
    set({ held: { ...get().held, [snapId]: localIds } });
  },
  release(snapId) {
    const { [snapId]: ids, ...held } = get().held;
    if (!ids) return [];
    const waiting = Object.values(get().holding).filter((c) => ids.includes(c.localId ?? ''));
    const holding = Object.fromEntries(Object.entries(get().holding).filter(([, c]) => !ids.includes(c.localId ?? '')));
    set({ held, holding });
    return get().merge(waiting);
  },
  drop(snapId) {
    const { [snapId]: ids, ...held } = get().held;
    if (!ids) return;
    const holding = Object.fromEntries(Object.entries(get().holding).filter(([, c]) => !ids.includes(c.localId ?? '')));
    set({ held, holding });
  },
  skip(rows, { needCard = true, sessionId } = {}) {
    const byId = { ...get().byId };
    const skipped = { ...get().skipped };
    const holding = { ...get().holding };
    let changed = false;
    const gone = new Set<string>(); // the phone's own cards of the rows the server skipped go with them
    for (const row of stillOpen(get().closed, rows, sessionId)) {
      const known = byId[row.id] ?? holding[row.id] ?? skipped[row.id];
      if (!known && needCard) continue; // nothing of it is shown: it never was, or the person removed it
      const incomingOrder = changeOrder(row);
      if (known && incomingOrder !== undefined && incomingOrder < (changeOrder(known) ?? 0)) continue; // a replayed older copy
      delete byId[row.id];
      delete holding[row.id];
      skipped[row.id] = { ...skipped[row.id], ...row };
      if (row.localId ?? known?.localId) gone.add((row.localId ?? known?.localId)!);
      changed = true;
    }
    if (!changed) return;
    const local = Object.fromEntries(Object.entries(get().local).filter(([, card]) => !gone.has(card.localId ?? '')));
    set({ byId, skipped, holding, local });
  },
  merge(incoming, { announce = true, sessionId } = {}) {
    const byId = { ...get().byId };
    const skipped = { ...get().skipped };
    const order = { ...get().order };
    const announced = { ...get().announced };
    const holding = { ...get().holding };
    const waits = new Set(Object.values(get().held).flat());
    const fresh: { id: string; event: CardEvent }[] = [];
    const ascending = stillOpen(get().closed, incoming, sessionId).sort((a, b) => (changeOrder(a) ?? 0) - (changeOrder(b) ?? 0));
    for (const part of ascending) {
      if (!part.id) continue;
      const current = byId[part.id];
      const wasSkipped = skipped[part.id];
      if (wasSkipped) {
        // Skipped: only a newer copy that is not rejected (Put back) brings it back; a replayed older copy stays out.
        const later = changeOrder(part);
        if (part.decision === 'rejected' || (later !== undefined && later < (changeOrder(wasSkipped) ?? 0))) continue;
        delete skipped[part.id];
      }
      // An older copy of a candidate (a replayed event) never overwrites a newer one.
      const incomingOrder = changeOrder(part);
      if (current && incomingOrder !== undefined && incomingOrder < (changeOrder(current) ?? 0)) continue;
      const waiting = holding[part.id];
      if (!current && waits.has(part.localId ?? waiting?.localId ?? '')) {
        if (!waiting || incomingOrder === undefined || incomingOrder >= (changeOrder(waiting) ?? 0))
          holding[part.id] = { ...waiting, ...part } as CandidateDto;
        continue;
      }
      const merged = { ...current, ...part } as CandidateDto;
      byId[part.id] = merged;
      order[part.id] ??= Object.keys(order).length + 1;
      const event = announcementFor(merged);
      if (event && !announced[part.id]) {
        announced[part.id] = true;
        if (announce) fresh.push({ id: part.id, event });
      }
    }
    // The server has answered for these items: its card replaces the phone's own.
    const answered = new Set(ascending.map((part) => byId[part.id!]?.localId).filter((id): id is string => !!id));
    const local = Object.fromEntries(Object.entries(get().local).filter(([, card]) => !answered.has(card.localId ?? '')));
    set({ byId, order, announced, local, skipped, holding });
    return fresh;
  },
  showLocal(card) {
    const order = { ...get().order };
    order[card.id] ??= Object.keys(order).length + 1;
    set({ local: { ...get().local, [card.id]: card }, order });
  },
  dropLocal(snapId, localId) {
    const prefix = localId === undefined ? `${LOCAL_PREFIX}${snapId}:` : `${LOCAL_PREFIX}${snapId}:${localId}`;
    const local = Object.fromEntries(Object.entries(get().local).filter(([id]) => !id.startsWith(prefix)));
    if (Object.keys(local).length !== Object.keys(get().local).length) set({ local });
  },
  setDecision: (id, candidate) => set({ byId: { ...get().byId, [id]: candidate } }),
  remove(id) {
    const { [id]: _removed, ...rest } = get().byId;
    const { [id]: _waiting, ...holding } = get().holding;
    set({ byId: rest, holding });
  },
  endSession: (sessionId, ids = []) => {
    const { closed } = get();
    // Only the rows named are remembered as this scan's: the store is shared by every library, so others can be in it.
    set({ byId: {}, skipped: {}, held: {}, holding: {}, ...(sessionId ? { closed: { ...closed, [sessionId]: ids } } : {}) });
  },
  reset: () => set({ byId: {}, order: {}, announced: {}, local: {}, skipped: {}, held: {}, holding: {}, closed: {} }),
}));

export const LOCAL_PREFIX = 'local:';

/** A card the phone drew from a local match; it is shown, never acted on. */
export const isLocalCard = (c: Pick<CandidateDto, 'id'>) => c.id.startsWith(LOCAL_PREFIX);

type Shown = { byId: Record<string, CandidateDto>; local: Record<string, CandidateDto> };
/** The cards to show: the server's candidates and, until the server answers, the phone's own. */
export const shownCards = (s: Shown): Record<string, CandidateDto> => ({ ...s.local, ...s.byId });
export const withLocalCards = (s: Shown): CandidateDto[] => Object.values(shownCards(s));

/** Newest first, by when the card first appeared. */
export const sortedCards = (byId: Record<string, CandidateDto>, order: Record<string, number>): CandidateDto[] =>
  Object.values(byId).sort((a, b) => (order[b.id] ?? 0) - (order[a.id] ?? 0));

export const processingCount = (cards: CandidateDto[]) => cards.filter((c) => c.resolution === 'pending').length;
