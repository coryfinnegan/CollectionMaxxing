import { DEFAULT_LOCAL_TUNING as T } from './defaults';
import { line } from './fakes';
import { guardPieces } from './guardPieces';
import { shelfTitleOf } from './shelfTitle';
import { piece, type Piece } from './splitting';

/** One spine: a tall line (its lettering is `width` high, so a spine's piece is as wide as that). */
const spine = (text: string, x: number, width = 0.05, y = 0.1, height = 0.6): Piece => piece([line(text, x, y, width, height)]);

/** A shelf of six spines 0.1 apart, none touching the next. */
const shelf = (): Piece[] => Array.from({ length: 6 }, (_, i) => spine(`Book ${i}`, 0.05 + i * 0.1));

describe('guarding the shelf pieces', () => {
  it('makes one piece of a logo and its title on one spine, titled by the title', () => {
    const pieces = shelf();
    const title = spine('Fievel Goes West', 0.4);
    const logo = piece([line('Universal', 0.405, 0.75, 0.03, 0.1)]);
    const out = guardPieces([...pieces.slice(0, 4), title, logo, pieces[5]], T);
    expect(out).toHaveLength(6);
    const merged = out.find((p) => p.lines.length === 2);
    expect(merged).toBeDefined();
    expect(shelfTitleOf(merged!.lines, T)?.text).toBe('Fievel Goes West');
  });

  it('merges the two upside-down reads of one spine, which overlap fully', () => {
    const upright = spine('Jaws', 0.4);
    const upsideDown = piece([line('swaJ', 0.402, 0.12, 0.05, 0.58)]);
    const out = guardPieces([...shelf().slice(0, 4), upright, upsideDown], T);
    expect(out).toHaveLength(5);
    expect(out[4].lines).toHaveLength(2);
  });

  it('keeps two spines side by side that overlap by 0.3 (the measured wrong merge)', () => {
    const pieces = [spine('A', 0.1), spine('B', 0.165), spine('C', 0.23), spine('D', 0.265), spine('E', 0.33), spine('F', 0.395)];
    expect(guardPieces(pieces, T)).toHaveLength(6);
  });

  it('does not fuse a chain of five overlapping pieces: no piece is wider than 1.5 times the median', () => {
    const chain = Array.from({ length: 5 }, (_, i) => spine(`Chain ${i}`, 0.3 + i * 0.024));
    const out = guardPieces([...shelf().slice(0, 3), ...chain], T);
    expect(out.length).toBeGreaterThan(3 + 1);
    for (const p of out) expect(p.box.width).toBeLessThanOrEqual(0.05 * T.guardWidthCap + 1e-9);
  });

  it('merges a tall fragment of one spine that sits closer than half the shelf pitch', () => {
    const out = guardPieces([...shelf(), spine('Fragment', 0.43, 0.02, 0.1, 0.3)], T);
    expect(out).toHaveLength(6);
  });

  it('keeps the card of a wide leftover piece over several spines but sends it with no box', () => {
    const wide = piece([line('Hold On', 0.1, 0.35, 0.2, 0.03), line('Hold On', 0.35, 0.4, 0.2, 0.03)]);
    const out = guardPieces([...shelf(), wide], T);
    expect(out).toHaveLength(7);
    const kept = out.find((p) => p.lines.length === 2);
    expect(kept?.boxless).toBe(true);
    expect(out.filter((p) => p.boxless)).toHaveLength(1);
  });

  it('leaves a pile band of the same width alone, box and all', () => {
    const band = { ...piece([line('Tape Title', 0.1, 0.35, 0.45, 0.03)]), title: 'Tape Title' };
    const out = guardPieces([...shelf(), band], T);
    expect(out).toHaveLength(7);
    expect(out.some((p) => p.boxless)).toBe(false);
    expect(out).toContain(band);
  });

  it('leaves a wide piece whose widest line is about its own width alone', () => {
    const wide = piece([line('One long title across', 0.1, 0.35, 0.45, 0.03), line('another', 0.3, 0.45, 0.2, 0.03)]);
    const out = guardPieces([...shelf(), wide], T);
    expect(out.some((p) => p.boxless)).toBe(false);
  });

  it('re-splits a wide piece whose tall lines form columns', () => {
    const wide = piece([line('One', 0.1, 0.2, 0.04, 0.3), line('Two', 0.2, 0.2, 0.04, 0.3), line('Three', 0.3, 0.2, 0.04, 0.3), line('small', 0.2, 0.55, 0.1, 0.03)]);
    const out = guardPieces([...shelf(), wide], T);
    expect(out).toHaveLength(6 + 3);
    expect(out.some((p) => p.boxless)).toBe(false);
    expect(out.flatMap((p) => p.lines)).toHaveLength(6 + 4);
  });

  it('skips a pile band with a title when merging', () => {
    const band = { ...piece([line('Stack title', 0.4, 0.75, 0.03, 0.1)]), title: 'Stack title' };
    const out = guardPieces([...shelf().slice(0, 4), spine('Over', 0.4), band], T);
    expect(out).toHaveLength(6);
  });

  it('comes out unchanged for a photo of two game boxes', () => {
    const boxes = [piece([line('Mario', 0.05, 0.1, 0.4, 0.7)]), piece([line('Zelda', 0.5, 0.1, 0.4, 0.7)])];
    const out = guardPieces(boxes, T);
    out.forEach((p, i) => expect(p).toBe(boxes[i]));
    expect(out).toHaveLength(2);
  });

  it('comes out unchanged, in the same order, with fewer than 3 tall pieces', () => {
    const pieces = [spine('A', 0.4), piece([line('Flat', 0.1, 0.1, 0.5, 0.03)]), spine('B', 0.42), piece([line('Flat 2', 0.1, 0.8, 0.8, 0.03)])];
    const out = guardPieces(pieces, T);
    expect(out).toHaveLength(4);
    out.forEach((p, i) => expect(p).toBe(pieces[i]));
  });

  it('comes out unchanged when the tall pieces are wider than 0.15 in the median', () => {
    const pieces = [0.02, 0.25, 0.5, 0.75].map((x, i) => spine(`Wide ${i}`, x, 0.2));
    const out = guardPieces(pieces, T);
    expect(out).toHaveLength(4);
    out.forEach((p, i) => expect(p).toBe(pieces[i]));
  });

  it('keeps two spines whose titles are apart though stray lines widen their pieces into each other (the Werewolf and Halloween II tapes)', () => {
    const wide = Array.from({ length: 4 }, (_, i) => spine(`Book ${i}`, 0.55 + i * 0.1, 0.08));
    const first = piece([line('An American Werewolf in London', 0.3, 0.1, 0.05, 0.6), line('J. Landis', 0.35, 0.72, 0.04, 0.08)]);
    const second = spine('Halloween II', 0.36, 0.05);
    expect(first.box.x + first.box.width).toBeGreaterThan(second.box.x + 0.02); // the pieces overlap, the titles do not
    const out = guardPieces([first, second, ...wide], T);
    expect(out).toHaveLength(6);
  });

  it('merges pieces whose titles overlap by 0.37 of the narrower, and keeps two whose titles overlap by 0.33 (the 0.35 threshold)', () => {
    const logoAt = (share: number) => piece([line('Studio Logo', 0.45 - share * 0.03, 0.75, 0.03, 0.02)]);
    const base = [...shelf().slice(0, 4), spine('Title', 0.4)];
    expect(guardPieces([...base, logoAt(0.37)], T)).toHaveLength(5);
    expect(guardPieces([...base, logoAt(0.33)], T)).toHaveLength(6);
  });

  it('does not merge a flat piece by the pitch rule, which is for two tall pieces', () => {
    const flat = piece([line('Studio Logo', 0.452, 0.75, 0.02, 0.01)]);
    const out = guardPieces([...shelf().slice(0, 4), spine('Title', 0.4), flat], T);
    expect(out).toHaveLength(6);
  });

  it('comes out unchanged when the median tall width is over 0.15 even if tall pieces overlap and the width cap would allow a merge', () => {
    const pieces = [spine('A', 0.05, 0.2), spine('B', 0.1, 0.2), spine('C', 0.6, 0.2)];
    const out = guardPieces(pieces, T);
    expect(out).toHaveLength(3);
    out.forEach((p, i) => expect(p).toBe(pieces[i]));
  });

  it('does nothing to spines laid out along y: a rotated photo has no tall pieces', () => {
    const pieces = Array.from({ length: 6 }, (_, i) => piece([line(`Row ${i}`, 0.1, 0.05 + i * 0.1, 0.6, 0.05)]));
    const out = guardPieces(pieces, T);
    expect(out).toHaveLength(6);
    out.forEach((p, i) => expect(p).toBe(pieces[i]));
  });
});
