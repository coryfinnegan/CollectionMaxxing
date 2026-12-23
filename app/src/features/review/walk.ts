// Review one at a time (#833), as pure functions: which rows need the person, the order they are walked in (photo by photo,
// left to right along the shelf), and the walk's own state (the order fixed so far, the answers given, the card on screen).
import type { CandidateDto } from '@/api/generated/models';
import type { Rect } from '@/native/cm-vision';
import { defaultChecked, groupOf } from './grouping';
import { isAsked, type Draft } from './plan';
import type { Place } from './placement';

/**
 * A row the person has to look at: Pick one, Not found, and a Ready row that is not ticked by itself (an unconfirmed read, which
 * includes every server row). A ready row the person ticked themselves no longer needs them.
 */
export function needsYou(c: CandidateDto, draft: Draft): boolean {
  const group = groupOf(c);
  if (group === 'pick' || group === 'notFound') return true;
  if (isAsked(draft, c) && draft.checked[c.id] === undefined) return group === 'ready' || group === 'owned';
  return group === 'ready' && !defaultChecked(c, group) && draft.checked[c.id] !== true;
}

/** A Ready row that matched by itself: it is added with the rest unless the person says otherwise. */
export function confident(c: CandidateDto, draft: Draft): boolean {
  return groupOf(c) === 'ready' && !needsYou(c, draft);
}

const centerX = (b: Rect) => b.x + b.width / 2;

/** How much two boxes overlap sideways, as a share of the narrower one. */
const sideOverlap = (a: Rect, b: Rect): number => {
  const overlap = Math.min(a.x + a.width, b.x + b.width) - Math.max(a.x, b.x);
  return overlap / Math.max(1e-9, Math.min(a.width, b.width));
};

/** How much two boxes overlap up and down, as a share of the shorter one. */
const heightOverlap = (a: Rect, b: Rect): number => {
  const overlap = Math.min(a.y + a.height, b.y + b.height) - Math.max(a.y, b.y);
  return overlap / Math.max(1e-9, Math.min(a.height, b.height));
};

/** The gap between two boxes up and down (0 when they overlap). */
const heightGap = (a: Rect, b: Rect): number => Math.max(0, Math.max(a.y, b.y) - Math.min(a.y + a.height, b.y + b.height));

/** Groups indexes that a rule joins, two at a time and transitively, so the groups never depend on the input's order. */
function groupsOf(count: number, joined: (i: number, j: number) => boolean): number[] {
  const parent = Array.from({ length: count }, (_, i) => i);
  const root = (i: number): number => (parent[i] === i ? i : (parent[i] = root(parent[i]!)));
  for (let i = 0; i < count; i++) for (let j = i + 1; j < count; j++) if (joined(i, j)) parent[root(i)] = root(j);
  return parent.map((_, i) => root(i));
}

export interface ShelfKey {
  /** Which shelf, counted from the top (0-based). */
  shelf: number;
  /** Where its column sits on the shelf, from the left (0-based). */
  column: number;
  /** Its top, for reading a stack top to bottom. */
  top: number;
  /** Its place on its shelf from the left, counting each book (1-based). */
  position: number;
}

/**
 * Where each box sits on the photo's shelves. Boxes whose heights overlap by more than half the shorter one stand on one shelf;
 * shelves go top to bottom. On a shelf, boxes that overlap sideways by more than half the narrower one and touch up and down (a gap
 * under the smaller one's height) are a stack, read top to bottom, in the row by its leftmost center. Everything else goes left to
 * right by its center. Each box gets a key, so the order is one consistent sort whatever order the boxes come in.
 */
export function shelfKeys(boxes: readonly Rect[]): ShelfKey[] {
  const shelfOf = groupsOf(boxes.length, (i, j) => heightOverlap(boxes[i]!, boxes[j]!) > 0.5);
  const stackOf = groupsOf(
    boxes.length,
    (i, j) =>
      shelfOf[i] === shelfOf[j] &&
      sideOverlap(boxes[i]!, boxes[j]!) > 0.5 &&
      heightGap(boxes[i]!, boxes[j]!) < Math.min(boxes[i]!.height, boxes[j]!.height),
  );
  const meanOf = (ids: number[], at: (b: Rect) => number) => ids.reduce((sum, i) => sum + at(boxes[i]!), 0) / ids.length;
  const members = (groups: number[], g: number) => groups.flatMap((x, i) => (x === g ? [i] : []));
  const shelves = [...new Set(shelfOf)].sort((a, b) => meanOf(members(shelfOf, a), (b2) => b2.y + b2.height / 2) - meanOf(members(shelfOf, b), (b2) => b2.y + b2.height / 2) || a - b);
  const stackX = (g: number) => Math.min(...members(stackOf, g).map((i) => centerX(boxes[i]!)));
  const keys: ShelfKey[] = boxes.map((b, i) => ({ shelf: shelves.indexOf(shelfOf[i]!), column: 0, top: b.y, position: 0 }));
  for (const shelf of shelves) {
    const onShelf = members(shelfOf, shelf);
    const stacks = [...new Set(onShelf.map((i) => stackOf[i]!))].sort((a, b) => stackX(a) - stackX(b) || a - b);
    for (const i of onShelf) keys[i]!.column = stacks.indexOf(stackOf[i]!);
    const ordered = [...onShelf].sort((a, b) => keys[a]!.column - keys[b]!.column || keys[a]!.top - keys[b]!.top || a - b);
    ordered.forEach((i, n) => (keys[i]!.position = n + 1));
  }
  return keys;
}

/** Shelf order: shelf by shelf from the top, each left to right, a stack top to bottom (see `shelfKeys`). */
export function shelfOrder<T>(entries: readonly { item: T; box: Rect }[]): T[] {
  const keys = shelfKeys(entries.map((e) => e.box));
  return entries
    .map((e, i) => ({ item: e.item, key: keys[i]! }))
    .sort((a, b) => a.key.shelf - b.key.shelf || a.key.position - b.key.position)
    .map((e) => e.item);
}

/**
 * The order rows are walked in: photos newest first (the one taken last comes first, #874); inside a photo the rows with a box in
 * shelf order, then the photo's rows with no box in the server's order (`seq`); rows from no photo last, in the server's order.
 * (A row carries no time of its own, so a row from no photo cannot be placed by time.)
 */
export function orderRows(rows: readonly CandidateDto[], places: Readonly<Record<string, Place | null | undefined>>): CandidateDto[] {
  const bySeq = (a: CandidateDto, b: CandidateDto) => a.seq - b.seq;
  const photos = new Map<string, { takenAt: number; rows: CandidateDto[] }>();
  const loose: CandidateDto[] = [];
  for (const c of rows) {
    const place = places[c.id];
    if (!place) {
      loose.push(c);
      continue;
    }
    const photo = photos.get(place.snapId) ?? { takenAt: place.takenAt, rows: [] };
    photo.rows.push(c);
    photos.set(place.snapId, photo);
  }
  const ordered = [...photos.values()]
    .sort((a, b) => b.takenAt - a.takenAt)
    .flatMap((photo) => {
      const boxed = photo.rows.filter((c) => places[c.id]?.box);
      const unboxed = photo.rows.filter((c) => !places[c.id]?.box).sort(bySeq);
      return [...shelfOrder(boxed.map((c) => ({ item: c, box: places[c.id]!.box! }))), ...unboxed];
    });
  return [...ordered, ...loose.sort(bySeq)];
}

/** Which photo a card came from and when it was taken: kept in the walk, because a row's receipt goes once its answer is in. */
export type Seen = Pick<Place, 'snapId' | 'takenAt'>;

/** The calendar day of a time, in the phone's time zone. */
const dayOf = (t: number): string => {
  const d = new Date(t);
  return `${d.getFullYear()}-${d.getMonth()}-${d.getDate()}`;
};

/**
 * "From 22 Nov", on the card where the walk comes to a photo from before today: the first card of that photo, and the first card
 * back on it after a newer photo split it (the card before it is from another photo). The date is in the phone's own format and
 * time zone; the year is added when the photo is from another year. Null on every other card.
 */
export function captionFor(id: string, order: readonly string[], places: Readonly<Record<string, Seen | null | undefined>>, now: number): string | null {
  const place = places[id];
  // A time before 2001 is no real time (a placeholder), so it has no date to name.
  if (!place || place.takenAt < 1e12 || dayOf(place.takenAt) === dayOf(now)) return null;
  const at = order.indexOf(id);
  if (at < 0) return null;
  const before = at > 0 ? places[order[at - 1]!] : undefined;
  if (before && before.snapId === place.snapId) return null;
  const taken = new Date(place.takenAt);
  const sameYear = taken.getFullYear() === new Date(now).getFullYear();
  return `From ${taken.toLocaleDateString(undefined, { day: 'numeric', month: 'short', ...(sameYear ? {} : { year: 'numeric' }) })}`;
}

/** The rows that need the person, in walking order. */
export function walkQueue(list: readonly CandidateDto[], draft: Draft, places: Readonly<Record<string, Place | null | undefined>>): CandidateDto[] {
  return orderRows(
    list.filter((c) => needsYou(c, draft)),
    places,
  );
}

/** One answer on a card. `prevChecked` is the row's explicit tick before the answer (absent: it followed its default). */
export interface Answer {
  id: string;
  kind: 'accepted' | 'skipped' | 'left';
  /** The edition chosen on a pick-one card. */
  releaseId?: string;
  prevChecked?: boolean;
}

/** A walk: the rows in the order they joined, the answers, and the card on screen. */
export interface WalkState {
  order: string[];
  stack: Answer[];
  /** The card on screen, kept across Fix it, a trip to the camera and a restart. Null: the first unanswered row. */
  place: string | null;
  /** The person reached the end: rows that join later wait behind "N more to check". */
  ended: boolean;
  /** Rows a decision brought back (#941): kept with the walk, so they stay unticked after Review is opened again. */
  ask?: string[];
  /** The photo each card was taken from, noted while the card was known, so the caption stays on the right card after an answer or a restart. */
  seen?: Record<string, Seen>;
}

export const emptyWalk = (): WalkState => ({ order: [], stack: [], place: null, ended: false });

/**
 * Adds rows that need the person and are not in the walk yet. `ids` is the walk's queue in the order the walk wants (newest photo
 * first). The answered cards and the card on screen keep their place, and the cards not yet seen keep their order among themselves;
 * a new row goes where the queue puts it among those, right after the row before it in the queue. So a new photo's cards come next,
 * and a late row never moves a card the person has answered or is looking at.
 */
export function joinWalk(state: WalkState, ids: readonly string[]): WalkState {
  const known = new Set(state.order);
  const fresh = new Set(ids.filter((id) => !known.has(id)));
  if (fresh.size === 0) return state;
  const answered = new Set(state.stack.map((a) => a.id));
  const kept = (id: string) => answered.has(id) || id === state.place;
  const unseen = state.order.filter((id) => !kept(id));
  let after = -1;
  for (const id of ids) {
    if (fresh.has(id)) unseen.splice(++after, 0, id);
    else {
      const at = unseen.indexOf(id);
      if (at >= 0) after = at;
    }
  }
  return { ...state, order: [...state.order.filter(kept), ...unseen] };
}

/** Notes the photo of every card in the walk that is known and not noted yet (the same state back when there is nothing new). */
export function rememberPhotos(state: WalkState, places: Readonly<Record<string, Place | null | undefined>>): WalkState {
  let seen = state.seen;
  for (const id of state.order) {
    const place = places[id];
    if (place && !seen?.[id]) seen = { ...seen, [id]: { snapId: place.snapId, takenAt: place.takenAt } };
  }
  return seen === state.seen ? state : { ...state, seen };
}

export function answerWalk(state: WalkState, answer: Answer): WalkState {
  return { ...state, stack: [...state.stack.filter((a) => a.id !== answer.id), answer], place: null };
}

/** Steps back one card: the last answer comes off and its card is the one on screen again. */
export function undoWalk(state: WalkState): { state: WalkState; answer: Answer | undefined } {
  const answer = state.stack[state.stack.length - 1];
  if (!answer) return { state, answer };
  return { state: { ...state, stack: state.stack.slice(0, -1), place: answer.id, ended: false }, answer };
}

/**
 * The card on screen: the kept place while it is unanswered and the row still exists (a card the server skipped, or one Fix it
 * matched, stays put), else the first unanswered row that still needs the person.
 */
export function currentOf(state: WalkState, stillNeeds: (id: string) => boolean, exists: (id: string) => boolean): string | null {
  const answered = new Set(state.stack.map((a) => a.id));
  if (state.place && !answered.has(state.place) && exists(state.place) && state.order.includes(state.place)) return state.place;
  return state.order.find((id) => !answered.has(id) && stillNeeds(id)) ?? null;
}

/** The rows still ahead, the one on screen included. */
export function aheadOf(state: WalkState, stillNeeds: (id: string) => boolean, current: string | null): string[] {
  const answered = new Set(state.stack.map((a) => a.id));
  return state.order.filter((id) => !answered.has(id) && (stillNeeds(id) || id === current));
}

/** "4 of 12": the answered cards plus the ones ahead. */
export function progressOf(state: WalkState, stillNeeds: (id: string) => boolean, current: string | null): { index: number; total: number } {
  const answered = state.stack.filter((a) => state.order.includes(a.id)).length;
  return { index: answered + 1, total: answered + aheadOf(state, stillNeeds, current).length };
}

export const progressLabel = ({ index, total }: { index: number; total: number }): string | null => (total > 1 ? `${index} of ${total}` : null);

/** "4th": the item's place on the shelf, for VoiceOver. */
export function ordinal(n: number): string {
  const tens = n % 100;
  if (tens >= 11 && tens <= 13) return `${n}th`;
  const suffix = ({ 1: 'st', 2: 'nd', 3: 'rd' } as Record<number, string>)[n % 10] ?? 'th';
  return `${n}${suffix}`;
}

/** Where a row sits on its own shelf among every exact-boxed row of the same photo, counted from the left (1-based), or null without a box. */
export function shelfPosition(c: CandidateDto, list: readonly CandidateDto[], places: Readonly<Record<string, Place | null | undefined>>): number | null {
  const place = places[c.id];
  if (!place?.box || place.soft) return null;
  // Soft boxes (the PC reader's guess) neither get an ordinal nor count toward the exact ones'.
  const peers = list.filter((other) => places[other.id]?.snapId === place.snapId && places[other.id]?.box && !places[other.id]?.soft);
  const index = peers.findIndex((other) => other.id === c.id);
  if (index < 0) return null;
  return shelfKeys(peers.map((other) => places[other.id]!.box!))[index]!.position;
}

/** The line while a photo is still being read: "Still reading 1 photo. Its finds join as they arrive." */
export const stillReadingLine = (photos: number): string | null =>
  photos <= 0 ? null : photos === 1 ? 'Still reading 1 photo. Its finds join as they arrive.' : `Still reading ${photos} photos. Their finds join as they arrive.`;

/** On the end screen when rows joined after it: "2 more to check". */
export const moreToCheckLabel = (n: number): string => `${n} more to check`;
