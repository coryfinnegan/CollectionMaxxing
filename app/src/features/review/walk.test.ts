// The walk's rules (#833): which rows need the person, the shelf order, and the walk's own state.
import type { CandidateDto } from '@/api/generated/models';
import { emptyDraft } from './plan';
import type { Place } from './placement';
import { candidate, release } from './testData';
import {
  answerWalk,
  captionFor,
  confident,
  currentOf,
  emptyWalk,
  joinWalk,
  needsYou,
  ordinal,
  orderRows,
  progressLabel,
  progressOf,
  rememberPhotos,
  shelfOrder,
  shelfPosition,
  stillReadingLine,
  undoWalk,
  walkQueue,
} from './walk';

const unconfirmed = { unconfirmed: true } as never;
const matched = () => candidate({ release: release(1, 'Dune') });
const serverRead = () => candidate({ release: release(2, 'Emma'), inferred: unconfirmed });
const pick = () => candidate({ resolution: 'ambiguous', release: release(3, 'Alien'), alternatives: [release(3, 'Alien'), release(4, 'Aliens')] as never });
const lost = () => candidate({ resolution: 'not_found' });
const owned = () => candidate({ release: release(5, 'Heat'), alreadyOwnedCount: 1 });
const pending = () => candidate({ resolution: 'pending' });

const box = (x: number, y = 0.1, width = 0.05, height = 0.8) => ({ x, y, width, height });
const DAY = 24 * 60 * 60 * 1000;
const NOW = new Date(2026, 10, 29, 12).getTime();
const at = (snapId: string, takenAt: number, b?: ReturnType<typeof box>): Place => ({ snapId, takenAt, how: b ? 'phone' : 'unmarked', ...(b ? { box: b } : {}) });

describe('the rows that need you', () => {
  it('walks only the rows that need you: pick one, not found and unconfirmed reads', () => {
    const rows = [matched(), serverRead(), pick(), lost(), owned(), pending()];
    const draft = emptyDraft();
    expect(rows.filter((c) => needsYou(c, draft)).map((c) => c.id)).toEqual([rows[1]!.id, rows[2]!.id, rows[3]!.id]);
    expect(rows.filter((c) => confident(c, draft)).map((c) => c.id)).toEqual([rows[0]!.id]);
  });

  it('opens on the end when everything matched: a 30-book shelf with 25 confident rows is 5 cards', () => {
    const rows = [...Array.from({ length: 25 }, matched), ...Array.from({ length: 5 }, serverRead)];
    expect(walkQueue(rows, emptyDraft(), {})).toHaveLength(5);
    expect(walkQueue(rows.slice(0, 25), emptyDraft(), {})).toEqual([]);
  });

  it('lets an unconfirmed read the person ticked themselves go', () => {
    const row = serverRead();
    expect(needsYou(row, { ...emptyDraft(), checked: { [row.id]: true } })).toBe(false);
  });
});

describe('shelf order', () => {
  it('orders rows left to right by the center of their box', () => {
    expect(shelfOrder([{ item: 'c', box: box(0.7) }, { item: 'a', box: box(0.1) }, { item: 'b', box: box(0.4) }])).toEqual(['a', 'b', 'c']);
  });

  it('reads a stack top to bottom', () => {
    const stack = [
      { item: 'low', box: { x: 0.3, y: 0.6, width: 0.3, height: 0.1 } },
      { item: 'top', box: { x: 0.32, y: 0.4, width: 0.28, height: 0.1 } },
      { item: 'left', box: box(0.1) },
      { item: 'right', box: box(0.8) },
    ];
    expect(shelfOrder(stack)).toEqual(['left', 'top', 'low', 'right']);
  });

  it('walks a photo of two shelves shelf by shelf, top to bottom, each left to right', () => {
    const top = (x: number) => ({ x, y: 0.05, width: 0.08, height: 0.4 });
    const low = (x: number) => ({ x, y: 0.55, width: 0.08, height: 0.4 });
    const entries = [
      { item: 'a', box: top(0.1) },
      { item: 'd', box: low(0.1) },
      { item: 'b', box: top(0.4) },
      { item: 'e', box: low(0.4) },
      { item: 'c', box: top(0.7) },
      { item: 'f', box: low(0.7) },
    ];
    expect(shelfOrder(entries)).toEqual(['a', 'b', 'c', 'd', 'e', 'f']);
    // The same answer whatever order the boxes come in.
    expect(shelfOrder([...entries].reverse())).toEqual(['a', 'b', 'c', 'd', 'e', 'f']);
  });

  it('reads a flat stack beside upright spines top to bottom, in its place in the row', () => {
    const entries = [
      { item: 'spine-left', box: { x: 0.1, y: 0.1, width: 0.05, height: 0.8 } },
      { item: 'flat-low', box: { x: 0.3, y: 0.8, width: 0.3, height: 0.1 } },
      { item: 'flat-high', box: { x: 0.31, y: 0.7, width: 0.29, height: 0.1 } },
      { item: 'spine-right', box: { x: 0.7, y: 0.1, width: 0.05, height: 0.8 } },
    ];
    expect(shelfOrder(entries)).toEqual(['spine-left', 'flat-high', 'flat-low', 'spine-right']);
  });

  it('keeps a row left to right under books lying across its top, which come first', () => {
    const spine = (x: number) => ({ x, y: 0.3, width: 0.05, height: 0.65 });
    const entries = [
      { item: 'row-3', box: spine(0.5) },
      { item: 'lying', box: { x: 0.1, y: 0.18, width: 0.35, height: 0.1 } },
      { item: 'row-1', box: spine(0.1) },
      { item: 'row-2', box: spine(0.3) },
    ];
    expect(shelfOrder(entries)).toEqual(['lying', 'row-1', 'row-2', 'row-3']);
  });

  it("gives a soft box no ordinal and does not count it toward an exact card's (#924)", () => {
    const [a, b, c] = [serverRead(), serverRead(), serverRead()];
    const places = {
      [a!.id]: at('s', 1, { x: 0.5, y: 0.05, width: 0.08, height: 0.4 }),
      [b!.id]: { ...at('s', 1, { x: 0.1, y: 0.05, width: 0.08, height: 0.4 }), soft: true as const },
      [c!.id]: at('s', 1, { x: 0.3, y: 0.05, width: 0.08, height: 0.4 }),
    };
    expect(shelfPosition(b!, [a!, b!, c!], places)).toBeNull();
    expect(shelfPosition(c!, [a!, b!, c!], places)).toBe(1);
    expect(shelfPosition(a!, [a!, b!, c!], places)).toBe(2);
  });

  it('counts a row its place from the left on its own shelf', () => {
    const [a, b, c] = [serverRead(), serverRead(), serverRead()];
    const places = {
      [a!.id]: at('s', 1, { x: 0.5, y: 0.05, width: 0.08, height: 0.4 }),
      [b!.id]: at('s', 1, { x: 0.1, y: 0.05, width: 0.08, height: 0.4 }),
      [c!.id]: at('s', 1, { x: 0.3, y: 0.55, width: 0.08, height: 0.4 }),
    };
    expect(shelfPosition(c!, [a!, b!, c!], places)).toBe(1);
    expect(shelfPosition(a!, [a!, b!, c!], places)).toBe(2);
  });

  it('puts rows with no place after the placed rows of the same photo, then rows from no photo', () => {
    const [a, b, c, d, e] = [serverRead(), serverRead(), serverRead(), serverRead(), serverRead()];
    const places = {
      [a!.id]: at('later', 2, box(0.2)),
      [b!.id]: at('first', 1),
      [c!.id]: at('first', 1, box(0.6)),
      [d!.id]: at('first', 1, box(0.1)),
    };
    // The photo taken last comes first (#874).
    expect(orderRows([a!, b!, c!, d!, e!], places).map((r) => r.id)).toEqual([a!.id, d!.id, c!.id, b!.id, e!.id]);
  });

  it('walks the newer of two photos a week apart first, each photo in shelf order', () => {
    const week = 7 * DAY;
    const [oldA, oldB, newA, newB] = [serverRead(), serverRead(), serverRead(), serverRead()];
    const places = {
      [oldA!.id]: at('old', NOW - week, box(0.1)),
      [oldB!.id]: at('old', NOW - week, box(0.5)),
      [newA!.id]: at('new', NOW, box(0.6)),
      [newB!.id]: at('new', NOW, box(0.2)),
    };
    const ids = walkQueue([oldA!, oldB!, newA!, newB!], emptyDraft(), places).map((r) => r.id);
    expect(ids).toEqual([newB!.id, newA!.id, oldA!.id, oldB!.id]);
  });

  it('names a row its place on the shelf for VoiceOver', () => {
    const [a, b, c] = [serverRead(), serverRead(), serverRead()];
    const places = { [a!.id]: at('s', 1, box(0.5)), [b!.id]: at('s', 1, box(0.1)), [c!.id]: at('s', 1, box(0.3)) };
    expect(shelfPosition(a!, [a!, b!, c!], places)).toBe(3);
    expect(ordinal(3)).toBe('3rd');
    expect(ordinal(4)).toBe('4th');
    expect(ordinal(11)).toBe('11th');
    expect(ordinal(22)).toBe('22nd');
  });
});

describe('the walk', () => {
  const always = () => true;
  const exists = () => true;

  it('adds a late row at the end, never before the card on screen', () => {
    let walk = joinWalk(emptyWalk(), ['a', 'b']);
    walk = answerWalk(walk, { id: 'a', kind: 'accepted' });
    walk = joinWalk(walk, ['b', 'z']);
    expect(walk.order).toEqual(['a', 'b', 'z']);
    expect(currentOf(walk, always, exists)).toBe('b');
    expect(progressOf(walk, always, 'b')).toEqual({ index: 2, total: 3 });
  });

  it('puts a new photo in front of the cards not yet seen, never before the answered ones or the card on screen', () => {
    let walk = joinWalk(emptyWalk(), ['o1', 'o2', 'o3']);
    walk = answerWalk(walk, { id: 'o1', kind: 'accepted' });
    walk = { ...walk, place: 'o2' };
    walk = joinWalk(walk, ['n1', 'n2', 'o1', 'o2', 'o3']);
    expect(walk.order).toEqual(['o1', 'o2', 'n1', 'n2', 'o3']);
    expect(currentOf(walk, always, exists)).toBe('o2');
    expect(progressOf(walk, always, 'o2')).toEqual({ index: 2, total: 5 });
    // After o2 is answered the new photo is next, and the count is the same cards in the same order.
    walk = answerWalk(walk, { id: 'o2', kind: 'skipped' });
    expect(currentOf(walk, always, exists)).toBe('n1');
    expect(progressOf(walk, always, 'n1')).toEqual({ index: 3, total: 5 });
  });

  it('puts a late row of the newest photo among the cards not yet seen, leaving the answered ones and the one on screen where they are', () => {
    let walk = joinWalk(emptyWalk(), ['n1', 'n2', 'o1']);
    walk = answerWalk(walk, { id: 'n1', kind: 'accepted' });
    walk = { ...walk, place: 'n2' };
    const before = walk.order.slice(0, 2);
    walk = joinWalk(walk, ['n1', 'n2', 'n3', 'o1']);
    expect(walk.order.slice(0, 2)).toEqual(before);
    expect(walk.order).toEqual(['n1', 'n2', 'n3', 'o1']);
    expect(currentOf(walk, always, exists)).toBe('n2');
  });

  it('brings back the last card and its answer on Undo', () => {
    const walk = answerWalk(answerWalk(joinWalk(emptyWalk(), ['a', 'b', 'c']), { id: 'a', kind: 'accepted' }), { id: 'b', kind: 'skipped' });
    const { state, answer } = undoWalk(walk);
    expect(answer).toEqual({ id: 'b', kind: 'skipped' });
    expect(currentOf(state, always, exists)).toBe('b');
    expect(progressOf(state, always, 'b')).toEqual({ index: 2, total: 3 });
  });

  it('keeps the card on screen when the server skips it, and drops an unseen one quietly', () => {
    const walk = { ...joinWalk(emptyWalk(), ['a', 'b', 'c']), place: 'a' };
    const needs = (id: string) => id !== 'a' && id !== 'b'; // the server skipped a (on screen) and b (not shown yet)
    expect(currentOf(walk, needs, exists)).toBe('a');
    expect(progressOf(walk, needs, 'a')).toEqual({ index: 1, total: 2 });
    const next = answerWalk(walk, { id: 'a', kind: 'skipped' });
    expect(currentOf(next, needs, exists)).toBe('c');
  });

  it('counts no progress for one card', () => {
    expect(progressLabel({ index: 1, total: 1 })).toBeNull();
    expect(progressLabel({ index: 4, total: 12 })).toBe('4 of 12');
  });

  it('says how many photos are still being read', () => {
    expect(stillReadingLine(0)).toBeNull();
    expect(stillReadingLine(1)).toBe('Still reading 1 photo. Its finds join as they arrive.');
    expect(stillReadingLine(2)).toBe('Still reading 2 photos. Their finds join as they arrive.');
  });
});

describe('where an older photo begins (#874)', () => {
  const [oldA, oldB, newA] = [serverRead(), serverRead(), serverRead()];
  const places = {
    [newA!.id]: at('new', NOW - 60 * 60 * 1000, box(0.1)),
    [oldA!.id]: at('old', NOW - 7 * DAY, box(0.1)),
    [oldB!.id]: at('old', NOW - 7 * DAY, box(0.5)),
  };
  const order = [newA!.id, oldA!.id, oldB!.id];

  it('names the date on the first card of a photo older than 12 hours, and on no other card', () => {
    expect(captionFor(newA!.id, order, places, NOW)).toBeNull();
    expect(captionFor(oldA!.id, order, places, NOW)).toMatch(/^From .*22/);
    expect(captionFor(oldA!.id, order, places, NOW)).toMatch(/Nov/);
    expect(captionFor(oldB!.id, order, places, NOW)).toBeNull();
  });

  it('goes by the calendar day: a 07:00 photo seen at 20:00 the same day has no caption, last night at 23:50 seen at 00:10 has', () => {
    const morning = { m: at('s', new Date(2026, 10, 29, 7, 0).getTime()) };
    expect(captionFor('m', ['m'], morning, new Date(2026, 10, 29, 20, 0).getTime())).toBeNull();
    const lastNight = { n: at('s', new Date(2026, 10, 28, 23, 50).getTime()) };
    expect(captionFor('n', ['n'], lastNight, new Date(2026, 10, 29, 0, 10).getTime())).toMatch(/^From .*28/);
  });

  it('names the year only for a photo from another year', () => {
    const lastYear = { y: at('s', new Date(2025, 11, 30, 12).getTime()) };
    expect(captionFor('y', ['y'], lastYear, NOW)).toMatch(/2025/);
    expect(captionFor(oldA!.id, order, places, NOW)).not.toMatch(/2026/);
  });

  it('says nothing for a photo from today, or for a row with no photo', () => {
    const recent = { [newA!.id]: at('new', NOW - 11 * 60 * 60 * 1000, box(0.1)) };
    expect(captionFor(newA!.id, [newA!.id], recent, NOW)).toBeNull();
    expect(captionFor('loose', ['loose'], {}, NOW)).toBeNull();
    expect(captionFor('seeded', ['seeded'], { seeded: at('placeholder', 1) }, NOW)).toBeNull();
  });

  it('notes the photo of each card while it is known, so the caption survives the row losing its receipt', () => {
    const walk = joinWalk(emptyWalk(), order);
    const noted = rememberPhotos(walk, places);
    expect(noted.seen?.[oldA!.id]).toEqual({ snapId: 'old', takenAt: NOW - 7 * DAY });
    expect(rememberPhotos(noted, places)).toBe(noted);
    expect(captionFor(oldA!.id, order, { ...noted.seen }, NOW)).toMatch(/^From /);
    expect(captionFor(oldB!.id, order, { ...noted.seen }, NOW)).toBeNull();
  });

  it('puts the caption on the first card back on an older photo that a newer one split', () => {
    const split = ['o1', 'o2', 'n1', 'o3'];
    const where = { o1: at('old', NOW - 7 * DAY), o2: at('old', NOW - 7 * DAY), o3: at('old', NOW - 7 * DAY), n1: at('new', NOW) };
    expect(split.map((id) => captionFor(id, split, where, NOW) !== null)).toEqual([true, false, false, true]);
  });

  it('keeps the caption on the same card when the walk is undone back across the boundary', () => {
    // The first card of the old photo is the first of it in the walk's order, answered or not.
    expect(captionFor(oldA!.id, order, places, NOW)).not.toBeNull();
    expect(captionFor(oldB!.id, order, places, NOW)).toBeNull();
  });
});

describe('a row that replaces a rejected card (#940)', () => {
  const flagged = (extra: Partial<CandidateDto> = {}) => candidate({ id: 'f', replacesRejected: true, ...extra });

  it('needs the person, also when they own it', () => {
    expect(needsYou(flagged(), emptyDraft())).toBe(true);
    expect(needsYou(flagged({ alreadyOwnedCount: 1 }), emptyDraft())).toBe(true);
  });

  it('no longer needs them once they ticked it themselves', () => {
    expect(needsYou(flagged(), { ...emptyDraft(), checked: { f: true } })).toBe(false);
  });
});
