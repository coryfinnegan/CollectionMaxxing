// The shelf's guard in the engine (#884): a wide leftover piece keeps its card but goes out with no box, and the eval record still holds it.
import { DEFAULT_RECOGNITION_SETTINGS } from './defaults';
import { line, RecordingVision, STILL, testIds, type Scene } from './fakes';
import { normalize } from './lines';
import reads from './shelfReads.json';
import { VisionPipelineEngine } from './VisionPipelineEngine';

const spines = Array.from({ length: 6 }, (_, i) => line(`Book ${i}`, 0.05 + i * 0.1, 0.1, 0.05, 0.6));
// Two flat strips in the gaps between spines: the splitter makes one leftover piece of them, 0.3 wide.
const strips = [line('Hold', 0.115, 0.3, 0.03, 0.01), line('Hold', 0.415, 0.3, 0.03, 0.01)];

async function read(text: Scene['text']) {
  const vision = new RecordingVision({ [STILL.uri]: { text, rectangles: [] } });
  const engine = new VisionPipelineEngine({ vision, settings: () => DEFAULT_RECOGNITION_SETTINGS, newId: testIds });
  return engine.read(STILL, () => {}, { shotKind: 'shelf_segment' });
}

describe('a shelf photo read through the guard', () => {
  it('sends a wide leftover piece with no box, and still reads it as an item', async () => {
    const { items } = await read([...spines, ...strips]);
    expect(items).toHaveLength(7);
    const wide = items.filter((i) => i.boxless);
    expect(wide).toHaveLength(1);
    expect(wide[0].text).toBe('Hold Hold');
    expect(wide[0].box).toBeDefined(); // the geometry stays for the combine step; payload.ts leaves it out of the request
    expect(items.filter((i) => !i.boxless)).toHaveLength(6);
  });

  it('records every piece for the eval run, boxed or not', async () => {
    const { ocr } = await read([...spines, ...strips]);
    expect(ocr?.pieces).toHaveLength(7);
    expect(ocr?.pieces.every((p) => p.length > 0 && p.every((i) => i >= 0))).toBe(true);
  });
});

describe('real shelf photos through the guard (#884)', () => {
  type Photo = { truth: { title: string; alsoTitled?: string[] }[]; lines: { text: string; x: number; y: number; width: number; height: number }[] };
  const photos = reads as Record<string, Photo>;
  const has = (text: string, wanted: string) => ` ${normalize(text)} `.includes(` ${normalize(wanted)} `);

  async function readPhoto(photo: Photo, guard: boolean) {
    const text = photo.lines.map((l) => line(l.text, l.x, l.y, l.width, l.height, /^[\x20-\x7E]+$/.test(l.text) ? 0.9 : 0.5));
    const vision = new RecordingVision({ [STILL.uri]: { text, rectangles: [] } });
    const local = guard ? DEFAULT_RECOGNITION_SETTINGS.local : { ...DEFAULT_RECOGNITION_SETTINGS.local, guardMinTall: Infinity };
    const engine = new VisionPipelineEngine({ vision, settings: () => ({ ...DEFAULT_RECOGNITION_SETTINGS, local }), newId: testIds });
    const { items } = await engine.read(STILL, () => {}, { shotKind: 'shelf_segment' });
    const found = photo.truth.filter((t) => [t.title, ...(t.alsoTitled ?? [])].some((v) => items.some((i) => has(i.title, v)))).length;
    return { items: items.length, found, boxless: items.filter((i) => i.boxless).length, read: items };
  }

  it.each(Object.keys(photos))('%s: finds no fewer truth titles, reads no more items, and loses no item', async (id) => {
    const [off, on] = [await readPhoto(photos[id], false), await readPhoto(photos[id], true)];
    expect(on.found).toBeGreaterThanOrEqual(off.found);
    expect(on.items).toBeLessThanOrEqual(off.items);
    expect(off.boxless).toBe(0);
  });

  it('keeps two tapes apart whose pieces overlap only because stray lines widen them (An American Werewolf in London, Halloween II)', async () => {
    const { read } = await readPhoto(photos['vhs-dvd-shelf-02'], true);
    expect(read.some((i) => i.text.includes('HALLE') && i.text.includes('SNEOR'))).toBe(false);
    expect(read.some((i) => i.text.includes('HALLE'))).toBe(true);
    expect(read.some((i) => i.text.includes('SNEOR'))).toBe(true);
  });

  it.each([
    ['accept-shelf-01', 'Staub', 'MODERN RECIPES'],
    ['shelf-01', 'CARISSA', 'WINGS'],
  ])('%s: still merges the title and its subtitle of one book (%s, %s) into one item', async (id, title, subtitle) => {
    const { read } = await readPhoto(photos[id], true);
    expect(read.some((i) => i.text.includes(title) && i.text.includes(subtitle))).toBe(true);
  });

  it('sends the wide pieces of a real shelf with no box (accept-shelf-04 has three)', async () => {
    expect((await readPhoto(photos['accept-shelf-04'], true)).boxless).toBe(3);
  });
});
