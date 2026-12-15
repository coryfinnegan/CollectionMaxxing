// Where a row was found and how the walk draws it (#833): the photo, the lit box, the band's window and the upright strip.
import type { PicSnap } from '@/features/scan/pipeline/pipelineStore';
import type { StoredSnap } from '@/features/scan/pipeline/snapStore';
import { BAND_HEIGHT, bandView, isTall, placeOf, stripView } from './placement';
import { candidate } from './testData';

const SPINE = { x: 0.4, y: 0.1, width: 0.05, height: 0.8 };
const STILL = { width: 2576, height: 1932 };

const receipt = (extra: Partial<PicSnap> = {}): PicSnap => ({
  snapId: 'snap-1',
  libraryId: 'lib',
  trigger: 'shutter',
  createdAt: 10,
  thumbUri: 'file:///thumb.jpg',
  phase: 'read',
  sent: true,
  segmentId: 'seg-1',
  items: [{ localId: 'local-1', text: 'Dune', title: 'Dune', payload: { localId: 'local-1' } as never, candidateId: 'row-1' }],
  unreadableCount: 0,
  ...extra,
});
const stored = (extra: Partial<StoredSnap> = {}): StoredSnap => ({
  snapId: 'snap-1',
  createdAt: 10,
  stillUri: 'file:///still.jpg',
  ...STILL,
  items: [{ localId: 'local-1', text: 'Dune', box: SPINE, cropUri: 'file:///crop.jpg' }],
  ...extra,
});

describe('placeOf', () => {
  it('finds a phone row through its receipt and lights the phone box', () => {
    const place = placeOf(candidate({ id: 'row-1' }), { snaps: [receipt()], stored: [stored()] });
    expect(place).toEqual({ snapId: 'snap-1', takenAt: 10, still: { uri: 'file:///still.jpg', ...STILL }, box: SPINE, how: 'phone', cropUri: 'file:///crop.jpg' });
  });

  it("finds a server row through its segment and lights the server's box", () => {
    const row = candidate({ id: 'server-row', segmentId: 'seg-1', box: { x: 0.6, y: 0.2, w: 0.04, h: 0.7 } });
    const place = placeOf(row, { snaps: [receipt()], stored: [stored()] });
    expect(place?.how).toBe('server');
    expect(place?.box).toEqual({ x: 0.6, y: 0.2, width: 0.04, height: 0.7 });
  });

  it("marks a box from the PC's reader as soft, and any other box as exact (#924)", () => {
    const box = { x: 0.6, y: 0.2, w: 0.04, h: 0.7 };
    expect(placeOf(candidate({ id: 'a', segmentId: 'seg-1', box, boxSource: 'server' }), { snaps: [receipt()], stored: [stored()] })?.soft).toBe(true);
    expect(placeOf(candidate({ id: 'b', segmentId: 'seg-1', box, boxSource: 'rect' }), { snaps: [receipt()], stored: [stored()] })?.soft).toBeUndefined();
    // The phone's own box wins, and it is exact whatever the card says.
    expect(placeOf(candidate({ id: 'row-1', box, boxSource: 'server' }), { snaps: [receipt()], stored: [stored()] })?.soft).toBeUndefined();
  });

  it('knows the photo but not the place when the server sent no box', () => {
    const place = placeOf(candidate({ segmentId: 'seg-1' }), { snaps: [receipt()], stored: [stored()] });
    expect(place?.how).toBe('unmarked');
    expect(place?.box).toBeUndefined();
    expect(place?.still).toBeDefined();
    expect(place?.phoneRow).toBeUndefined();
  });

  it('marks a phone row with no box as its own, so the line does not blame the server', () => {
    const place = placeOf(candidate({ id: 'row-1' }), { snaps: [receipt()], stored: [stored({ items: [{ localId: 'local-1', text: 'Dune' }] })] });
    expect(place?.how).toBe('unmarked');
    expect(place?.phoneRow).toBe(true);
  });

  it('has no still when the phone cleaned it up, and no place at all for a barcode', () => {
    expect(placeOf(candidate({ id: 'row-1' }), { snaps: [receipt()], stored: [] })?.still).toBeUndefined();
    expect(placeOf(candidate({ source: 'barcode' }), { snaps: [receipt()], stored: [stored()] })).toBeNull();
  });
});

describe('the band', () => {
  const band = { width: 390, height: BAND_HEIGHT };
  /** A landscape shelf of about 30 narrow spines. */
  const WIDE = { width: 2576, height: 1449 };
  const thin = (x: number) => ({ x, y: 0.1, width: 0.028, height: 0.8 });
  const covers = (view: ReturnType<typeof bandView>) => {
    expect(view.image.left).toBeLessThanOrEqual(0);
    expect(view.image.top).toBeLessThanOrEqual(0);
    expect(view.image.left + view.image.width).toBeGreaterThanOrEqual(band.width);
    expect(view.image.top + view.image.height).toBeGreaterThanOrEqual(band.height);
  };
  /** The drawn outline: all four edges inside the band. */
  const outlined = (view: ReturnType<typeof bandView>) => {
    const b = view.box!;
    expect(b.left).toBeGreaterThanOrEqual(4);
    expect(b.top).toBeGreaterThanOrEqual(4);
    expect(b.left + b.width).toBeLessThanOrEqual(band.width - 4);
    expect(b.top + b.height).toBeLessThanOrEqual(band.height - 4);
  };

  it('A spine on a wide shelf photo is at least 48 pt wide in the band', () => {
    const view = bandView(WIDE, thin(0.48), band);
    expect(view.box!.width).toBeGreaterThanOrEqual(48);
    // No more than about three neighbors each side: the spine takes at least a seventh of the band.
    expect(view.box!.width).toBeGreaterThanOrEqual(band.width / 7 - 0.01); // rounded to the hundredth
    // Centered on the spine.
    expect(view.box!.left + view.box!.width / 2).toBeCloseTo(band.width / 2, 0);
  });

  it('The photo always fills the band: no bars beside or above it', () => {
    covers(bandView(WIDE, thin(0.48), band));
    covers(bandView(STILL, SPINE, band));
    covers(bandView({ width: 1932, height: 2576 }, { x: 0.46, y: 0.25, width: 0.08, height: 0.5 }, band));
    covers(bandView(STILL, { x: 0.2, y: 0.5, width: 0.6, height: 0.1 }, band));
  });

  it('A spine taller than the band is cropped, and its outline still shows all four edges inside the band', () => {
    const view = bandView(WIDE, thin(0.48), band);
    // The spine itself runs past the band (it is cropped) ...
    expect(view.image.height * 0.8).toBeGreaterThan(band.height);
    // ... and the outline is drawn round the part that shows.
    outlined(view);
    outlined(bandView({ width: 1932, height: 2576 }, { x: 0.46, y: 0.25, width: 0.08, height: 0.5 }, band));
  });

  it("A box at the photo's edge keeps its whole outline", () => {
    for (const box of [thin(0), thin(1 - 0.028), { x: 0, y: 0, width: 0.05, height: 0.15 }]) {
      const view = bandView(WIDE, box, band);
      outlined(view);
      expect(view.box!.width).toBeGreaterThanOrEqual(48);
    }
  });

  it('A flat stack or a cover is not zoomed past 60% of the band', () => {
    const flat = bandView(STILL, { x: 0.3, y: 0.5, width: 0.3, height: 0.08 }, band);
    expect(flat.box!.width).toBeLessThanOrEqual(band.width * 0.6 + 0.01);
    outlined(flat);
    const cover = bandView(STILL, { x: 0.35, y: 0.25, width: 0.3, height: 0.5 }, band);
    expect(cover.box!.width).toBeLessThanOrEqual(band.width * 0.6 + 0.01);
  });

  it('A flat stack or a cover is not zoomed past 60% of the band, even where the photo is narrower than the band', () => {
    // A tall, narrow photo in a narrow band: the 48 pt floor alone would make the box 80% of the band.
    const narrow = { width: 60, height: BAND_HEIGHT };
    const view = bandView({ width: 100, height: 1000 }, { x: 0.45, y: 0.5, width: 0.1, height: 0.05 }, narrow);
    expect(view.box!.width).toBeLessThanOrEqual(narrow.width * 0.6 + 0.01);
  });

  describe('a box or a still with no usable size', () => {
    const finite = (view: ReturnType<typeof bandView>) => {
      for (const n of [view.image.left, view.image.top, view.image.width, view.image.height, ...(view.box ? [view.box.left, view.box.top, view.box.width, view.box.height] : [])]) {
        expect(Number.isFinite(n)).toBe(true);
      }
    };

    it('floors a box of no width at 1 px, so the zoom stays finite', () => {
      const view = bandView(STILL, { x: 0.5, y: 0.2, width: 0, height: 0.5 }, band);
      finite(view);
      expect(view.image.width).toBeLessThanOrEqual(STILL.width * 60);
      outlined(view);
    });

    it('floors a box of no height at 1 px', () => {
      const view = bandView(STILL, { x: 0.3, y: 0.5, width: 0.1, height: 0 }, band);
      finite(view);
      outlined(view);
    });

    it('shows the whole photo filling the band while the still has no usable size', () => {
      for (const size of [{ width: 0, height: 0 }, { width: Number.NaN, height: 100 }, { width: 100, height: Number.POSITIVE_INFINITY }]) {
        const view = bandView(size, SPINE, band);
        finite(view);
        expect(view.box).toBeUndefined();
        expect(view.image).toEqual({ left: 0, top: 0, width: band.width, height: band.height });
      }
    });
  });

  it('outlines a box as wide as the photo inside the band', () => {
    outlined(bandView(STILL, { x: 0, y: 0.4, width: 1, height: 0.1 }, band));
  });

  it('fills the band with the photo, center cropped, when the place is not known: no bars', () => {
    const view = bandView(STILL, undefined, band);
    expect(view.box).toBeUndefined();
    expect(view.image.left).toBeLessThanOrEqual(0);
    expect(view.image.top).toBeLessThanOrEqual(0);
    expect(view.image.left + view.image.width).toBeGreaterThanOrEqual(band.width - 0.01);
    expect(view.image.top + view.image.height).toBeGreaterThanOrEqual(band.height - 0.01);
    // Centered: what overflows is the same on both sides.
    expect(view.image.left + view.image.width / 2).toBeCloseTo(band.width / 2, 0);
    expect(view.image.top + view.image.height / 2).toBeCloseTo(band.height / 2, 0);
    // The photo keeps its shape.
    expect(view.image.width / view.image.height).toBeCloseTo(STILL.width / STILL.height, 1);
  });
});

describe('the strip', () => {
  const max = { width: 358, height: 96 };

  it('draws a tall spine upright, as wide as the card', () => {
    expect(isTall(SPINE, STILL)).toBe(true);
    const view = stripView(STILL, SPINE, max)!;
    expect(view.turned).toBe(true);
    expect(view.outer.width).toBeCloseTo(max.width, 0);
    // Turned, the clip is as tall as the strip is wide.
    expect(view.clip.height).toBeCloseTo(view.outer.width, 0);
  });

  it('does not turn a flat stack', () => {
    const flat = { x: 0.2, y: 0.5, width: 0.4, height: 0.08 };
    expect(isTall(flat, STILL)).toBe(false);
    const view = stripView(STILL, flat, max)!;
    expect(view.turned).toBe(false);
    expect(view.outer.width).toBeLessThanOrEqual(max.width);
    expect(view.outer.height).toBeLessThanOrEqual(max.height);
  });
});
