// Guardrails on the shelf's pieces, after the split (#884): a spine's own pieces are merged, and a piece too wide to be a spine lights nothing.
// Pure, and a no-op unless the photo is a shelf of spines: at least `guardMinTall` tall pieces whose median width is at most
// `guardMaxMedianWidth` of the photo, so game boxes and covers (wide, few) are never touched. "Across" is x, the axis upright spines are laid
// out along; a photo whose spines lie along y (rotated) has no tall pieces, so nothing is done to it. A piece's width is its lettering's
// height (a spine's lines read sideways), which is why a spine is about as wide as one line of print is tall.
import type { Rect, TextLine } from '@/native/cm-vision';
import type { LocalTuning } from './defaults';
import { bottom, centerX, centerY, right, union } from './geometry';
import { shelfTitleOf } from './shelfTitle';
import { columnsOf, piece, type Piece } from './splitting';

const isTallPiece = (p: Piece) => p.box.height > p.box.width;

const median = (values: number[]): number => [...values].sort((a, b) => a - b)[Math.floor(values.length / 2)];

/** Whether a line is tall (read sideways down a spine), the rule `splitting.ts` columns by. */
const isTallLine = (l: TextLine) => bottom(l.box) - l.box.y > l.box.width;

interface Shelf {
  /** The median width of the tall pieces. */
  width: number;
  /** The median distance between the centers of neighbouring tall pieces, across. */
  pitch: number;
  /** The vertical stretch the tall pieces stand in. */
  top: number;
  low: number;
}

/** What the photo's tall pieces say about the shelf, or nothing when it is not a shelf of spines (the guard then changes nothing). */
function shelfOf(pieces: Piece[], tuning: LocalTuning): Shelf | undefined {
  const tall = pieces.filter(isTallPiece);
  if (tall.length < tuning.guardMinTall) return undefined;
  const width = median(tall.map((p) => p.box.width));
  if (width > tuning.guardMaxMedianWidth) return undefined;
  const centers = tall.map((p) => centerX(p.box)).sort((a, b) => a - b);
  const pitch = median(centers.slice(1).map((c, i) => c - centers[i]));
  return { width, pitch, top: Math.min(...tall.map((p) => p.box.y)), low: Math.max(...tall.map((p) => bottom(p.box))) };
}

/**
 * A piece in the spines' row that is too wide for one spine, and is not a pile band (a band carries its title, and its widest line runs
 * about its full width): re-split by its tall lines when they form at least `guardMinColumns` columns of at least `guardMinColumnWidth`,
 * else it keeps its card but is marked boxless, so no outline is drawn and no server card borrows a spine's box from it. The lines that
 * are not in those columns go to the nearest column across.
 */
function guardWide(p: Piece, shelf: Shelf, tuning: LocalTuning): Piece[] {
  const wide = p.box.width > shelf.width * tuning.guardWideFactor || p.box.width > tuning.guardWideShare;
  const inRow = centerY(p.box) >= shelf.top && centerY(p.box) <= shelf.low;
  const widest = Math.max(...p.lines.map((l) => l.box.width));
  if (p.title !== undefined || p.boxless || !wide || !inRow || widest > p.box.width * tuning.guardWideLine) return [p];
  const columns = columnsOf(p.lines.filter(isTallLine), tuning).filter((c) => c.box.width >= tuning.guardMinColumnWidth);
  if (columns.length < tuning.guardMinColumns) return [{ ...p, boxless: true }];
  const groups: TextLine[][] = columns.map((c) => [...c.lines]);
  const distance = (box: Rect, x: number) => (x < box.x ? box.x - x : x > right(box) ? x - right(box) : 0);
  for (const l of p.lines.filter((l) => !columns.some((c) => c.lines.includes(l)))) {
    const x = centerX(l.box);
    const home = columns.reduce((best, c) => (distance(c.box, x) < distance(best.box, x) ? c : best));
    groups[columns.indexOf(home)].push(l);
  }
  return groups.map((lines) => piece(lines));
}

/** The vertical gap between two boxes (0 when they overlap). */
const gapBetween = (a: Rect, b: Rect) => Math.max(0, Math.max(a.y, b.y) - Math.min(bottom(a), bottom(b)));

/**
 * Where a piece's title sits: the box of the line `shelfTitleOf` titles it by (the piece's own box when it has no title line). A piece's
 * box is the union of all its lines, so a stray line (an author, a sticker, a read of the next spine) widens it into its neighbor; two
 * pieces are one spine's only when their titles are in one place.
 */
function titleBoxOf(p: Piece, tuning: LocalTuning): Rect {
  return shelfTitleOf(p.lines, tuning)?.line.box ?? p.box;
}

/**
 * Whether two pieces are one spine's: in one band (piece boxes), and either their title boxes overlap across (rule 2) or both are tall
 * pieces whose title centers are closer than the pitch (rule 3).
 */
function sameSpine(a: Piece, b: Piece, shelf: Shelf, tuning: LocalTuning): boolean {
  if (gapBetween(a.box, b.box) > Math.max(a.box.height, b.box.height) * tuning.guardBand) return false;
  const [at, bt] = [titleBoxOf(a, tuning), titleBoxOf(b, tuning)];
  const across = Math.min(right(at), right(bt)) - Math.max(at.x, bt.x);
  if (across >= Math.min(at.width, bt.width) * tuning.guardOverlap) return true;
  return isTallPiece(a) && isTallPiece(b) && Math.abs(centerX(at) - centerX(bt)) < shelf.pitch * tuning.guardPitch;
}

/** Merges the closest pair of one spine's pieces, again and again, while the merged piece stays within `guardWidthCap` median widths. */
function mergeSpines(pieces: Piece[], shelf: Shelf, tuning: LocalTuning): Piece[] {
  const out = [...pieces];
  for (;;) {
    let best: [number, number] | undefined;
    let bestDistance = Infinity;
    for (let i = 0; i < out.length; i++) {
      for (let j = i + 1; j < out.length; j++) {
        const [a, b] = [out[i], out[j]];
        if (a.title !== undefined || b.title !== undefined || a.boxless || b.boxless) continue;
        if (union([a.box, b.box]).width > shelf.width * tuning.guardWidthCap || !sameSpine(a, b, shelf, tuning)) continue;
        const distance = Math.abs(centerX(titleBoxOf(a, tuning)) - centerX(titleBoxOf(b, tuning)));
        if (distance < bestDistance) [best, bestDistance] = [[i, j], distance];
      }
    }
    if (!best) return out;
    const [i, j] = best;
    out.splice(i, 1, piece([...out[i].lines, ...out[j].lines], union([out[i].box, out[j].box])));
    out.splice(j, 1);
  }
}

/**
 * The shelf's pieces with the splitter's slips mended: a wide leftover piece is re-split or sent with no box, then pieces of one spine
 * (overlapping, or tall and closer than half the pitch) are merged under a width cap. The same pieces, in the same order, when the photo
 * is not a shelf of spines. A merged piece has no title of its own: the engine titles it with `shelfTitleOf`, as every shelf piece.
 */
export function guardPieces(pieces: Piece[], tuning: LocalTuning): Piece[] {
  const shelf = shelfOf(pieces, tuning);
  if (!shelf) return pieces;
  return mergeSpines(
    pieces.flatMap((p) => guardWide(p, shelf, tuning)),
    shelf,
    tuning,
  );
}
