// A shelf shot is read by the Vision pipeline alone (#933): the picture model's answers vary from run to run on the same shelf and its kinds sent
// films to books. Only a single cover or a loose item is read by the model (EngineSelector.test.ts). The PC's reader adds to a shelf afterwards.
import type { Rect } from '@/native/cm-vision';
import { picItemOf } from '../pipeline/payload';
import { createPipelineStore } from '../pipeline/pipelineStore';
import { MemoryKeyValueStore } from '../tray/trayStore';
import type { ShotKind } from '../shotkind/shotKind';
import { DEFAULT_RECOGNITION_SETTINGS as S } from './defaults';
import { EngineSelector } from './EngineSelector';
import { line, modelItem, okRead, RecordingVision, STILL, testIds, type Scene } from './fakes';
import { VisionPipelineEngine } from './VisionPipelineEngine';
import type { ReadItem } from './types';

const spine = (name: string, x: number) => line(name, x, 0.1, 0.05, 0.6);
const column = (x: number): Rect => ({ x: x - 0.02, y: 0.05, width: 0.09, height: 0.7 });
const titles = (items: ReadItem[]) => items.map((i) => i.title);
const off = { available: false, vision: false, guidedGeneration: false, contextSize: null, reason: 'appleIntelligenceOff' };

/** The model would read two of the three spines, and as films; Vision splits all three. */
const shelf: Scene = {
  read: okRead([modelItem('Dune', 'Dune', 0, { kind: 'vhs' }), modelItem('Emma', 'Emma', 1, { kind: 'vhs' })]),
  text: [spine('Dune', 0.1), spine('Emma', 0.4), spine('Neuromancer', 0.7)],
  rectangles: [column(0.1), column(0.4), column(0.7)],
};

function selectorFor(scene: Scene, caps?: object) {
  const vision = new RecordingVision({ [STILL.uri]: scene }, caps ? { capabilities: caps as never } : undefined);
  return { vision, selector: new EngineSelector({ vision, settings: () => S, newId: testIds }) };
}

afterEach(() => jest.restoreAllMocks());

/** Every shot that is not one item: a shelf, a shot with no framing (a snap stored before classification, an import) or a barcode's picture. */
const SHELF_SHOTS: [string, ShotKind | undefined][] = [
  ['a shelf shot', 'shelf_segment'],
  ['a shot the framing could not say', 'unknown'],
  ['a barcode in view', 'barcode'],
  ['no shot kind at all', undefined],
];

describe('a shelf shot', () => {
  it.each(SHELF_SHOTS)('is never read by the picture model: %s', async (_name, shotKind) => {
    const { vision, selector } = selectorFor(shelf);
    const streamed: ReadItem[] = [];
    const reading = await selector.read(STILL, (i) => streamed.push(i), { shotKind });
    expect(vision.readCalls).toEqual([]);
    expect(vision.extractCalls).toEqual([]);
    expect(reading.engine).toBe('vision_pipeline');
    expect(titles(streamed)).toEqual(['Dune', 'Emma', 'Neuromancer']);
    expect(titles(reading.items)).toEqual(['Dune', 'Emma', 'Neuromancer']);
    expect(reading.items.map((i) => i.kind)).toEqual(['other', 'other', 'other']);
    expect(reading.items.every((i) => i.unconfirmed === undefined)).toBe(true);
  });

  it.each([
    ['with the model ready', undefined],
    ['with Apple Intelligence off', off],
    ['on a phone whose model cannot see pictures', { available: true, vision: false, guidedGeneration: true, contextSize: 4096 }],
  ])('does not count as the model failing %s: there is no fellBackFrom', async (_name, caps) => {
    const reading = await selectorFor(shelf, caps).selector.read(STILL, () => {}, { shotKind: 'shelf_segment' });
    expect(reading.engine).toBe('vision_pipeline');
    expect(reading.fellBackFrom).toBeUndefined();
  });

  it('reads the pictures once, with the Vision pipeline', async () => {
    const { vision, selector } = selectorFor(shelf);
    const detect = jest.spyOn(vision, 'detectRectangles');
    await selector.read(STILL, () => {}, { shotKind: 'shelf_segment' });
    expect(detect).toHaveBeenCalledTimes(2); // one read of the pipeline: the splitter's search and the wide one for covers (multiCover.ts)
  });

  it('does not let a failing item callback fail the snap, or lose an item', async () => {
    const streamed: string[] = [];
    const reading = await selectorFor(shelf).selector.read(
      STILL,
      (item) => {
        streamed.push(item.title);
        throw new Error('the store failed');
      },
      { shotKind: 'shelf_segment' },
    );
    expect(streamed).toEqual(['Dune', 'Emma', 'Neuromancer']);
    expect(reading.items).toHaveLength(3);
  });

  it('fails the snap when Vision cannot read it, without trying the model', async () => {
    const { vision, selector } = selectorFor(shelf);
    jest.spyOn(VisionPipelineEngine.prototype, 'read').mockRejectedValue(new Error('vision broke'));
    await expect(selector.read(STILL, () => {}, { shotKind: 'shelf_segment' })).rejects.toThrow('vision broke');
    expect(vision.readCalls).toEqual([]);
  });
});

describe('a game\'s product code on a shelf (ADR-031)', () => {
  // PlayStation spines print the disc's code under the title. The code is read from the spine's own lines, so a neighbor's never lands here.
  const codeOn = (code: string, x: number) => line(code, x + 0.01, 0.72, 0.04, 0.03);
  const games: Scene = {
    text: [spine('GRAN TURISMO 3', 0.1), codeOn('SLUS-20034', 0.1), spine('Emma', 0.4)],
    rectangles: [column(0.1), column(0.4)],
  };
  const readShelf = (scene: Scene, shotKind?: ShotKind, onItem: (item: ReadItem) => void = () => {}) => selectorFor(scene).selector.read(STILL, onItem, { shotKind });

  it('puts the code on the item of the spine that prints it, and on no other', async () => {
    const reading = await readShelf(games, 'shelf_segment');
    expect(reading.items.map((i) => [i.title, i.productCode])).toEqual([
      ['GRAN TURISMO 3', 'SLUS-20034'],
      ['Emma', undefined],
    ]);
  });

  it('leaves the kind Vision gave the spine, for the server to settle: it makes any read with a known code a game', async () => {
    expect((await readShelf(games, 'shelf_segment')).items[0].kind).toBe('other');
  });

  it('puts no code on a piece that prints two different ones', async () => {
    const scene: Scene = { text: [spine('GRAN TURISMO 3', 0.1), codeOn('SLUS-20034', 0.1), codeOn('SLUS-20035', 0.1)], rectangles: [column(0.1)] };
    expect((await readShelf(scene, 'shelf_segment')).items.map((i) => i.productCode)).toEqual([undefined]);
  });

  it('updates the row in place with the code: the pipeline store sends it', async () => {
    const store = createPipelineStore({ storage: new MemoryKeyValueStore() });
    store.getState().addSnap({ snapId: 'snap-1', libraryId: 'library-1', trigger: 'auto', createdAt: 1, thumbUri: 'thumb', phase: 'reading', sent: false, items: [], unreadableCount: 0 });
    await readShelf(games, 'shelf_segment', (item) => store.getState().upsertItem('snap-1', picItemOf(item)));
    expect(store.getState().snaps[0].items.map((i) => [i.title, i.payload.productCode])).toEqual([['GRAN TURISMO 3', 'SLUS-20034'], ['Emma', undefined]]);
  });

  it('reads the code the same when the framing is not known (a snap stored before classification)', async () => {
    expect((await readShelf(games)).items.map((i) => i.productCode)).toEqual(['SLUS-20034', undefined]);
  });

  it('leaves a single cover\'s code to the cover cue, which keeps it off books and films: the engine alone puts none there', async () => {
    const vision = new RecordingVision({ [STILL.uri]: games });
    const reading = await new VisionPipelineEngine({ vision, settings: () => S, newId: testIds }).read(STILL, () => {}, { shotKind: 'single_cover' });
    expect(reading.items.map((i) => i.productCode)).toEqual([undefined]);
  });
});

describe('a single cover or a loose item', () => {
  it.each(['single_cover', 'loose_item'] as const)('is still read by the picture model: %s', async (shotKind) => {
    const { vision, selector } = selectorFor({ ...shelf, rectangles: [{ x: 0.2, y: 0.1, width: 0.6, height: 0.6 }] }); // a DVD-shaped case, so one look is enough
    const detect = jest.spyOn(vision, 'detectRectangles');
    const streamed: ReadItem[] = [];
    const reading = await selector.read(STILL, (i) => streamed.push(i), { shotKind });
    expect(detect).toHaveBeenCalledTimes(1); // the look at the case's shape (coverFormat); the pipeline does not read
    expect(reading.engine).toBe('apple_model');
    expect(titles(streamed)).toEqual(['Dune', 'Emma']);
    expect(titles(reading.items)).toEqual(['Dune', 'Emma']); // the model's items alone, no Neuromancer
  });
});

describe('what the scanner reads with (#935)', () => {
  it.each(['single_cover', 'loose_item', 'shelf_segment'] as const)('is the printed text alone, never the picture model: %s', async (shotKind) => {
    const { vision, selector } = selectorFor(shelf);
    const reading = await selector.scan(STILL, () => {}, { shotKind });
    expect(vision.readCalls).toEqual([]);
    expect(reading.engine).toBe('vision_pipeline');
    expect(reading.fellBackFrom).toBeUndefined();
  });
});
