// A shelf spine that prints two different product codes (one of them a misread) sends both, and no single code (#861). A spine with one
// code sends that code only, as before. The server's table says which of two codes names a game.
import { DEFAULT_RECOGNITION_SETTINGS } from './defaults';
import { line, RecordingVision, STILL, testIds, type Scene } from './fakes';
import { VisionPipelineEngine } from './VisionPipelineEngine';

const rectangles = [
  { x: 0.08, y: 0.05, width: 0.09, height: 0.7 },
  { x: 0.48, y: 0.05, width: 0.09, height: 0.7 },
];

async function readShelf(spineTexts: string[]) {
  const scene: Scene = {
    text: [...spineTexts.map((t, i) => line(t, 0.1 + i * 0.01, 0.1 + i * 0.2, 0.04, 0.15)), line('EMMA', 0.5, 0.1, 0.05, 0.6)],
    rectangles,
  };
  const vision = new RecordingVision({ [STILL.uri]: scene });
  const engine = new VisionPipelineEngine({ vision, settings: () => DEFAULT_RECOGNITION_SETTINGS, newId: testIds });
  return (await engine.read(STILL, () => {}, { shotKind: 'shelf_segment' })).items;
}

describe('a shelf spine that prints product codes', () => {
  it('carries both codes, and no single code, when it prints two different ones', async () => {
    const [spine, other] = await readShelf(['GRAN TURISMO 3', 'SLUS-20034', 'SLUS-20035']);

    expect(spine.productCodes).toEqual(['SLUS-20034', 'SLUS-20035']);
    expect(spine).not.toHaveProperty('productCode');
    expect(other).not.toHaveProperty('productCodes');
  });

  it('carries the one code it prints as a single code, with no list', async () => {
    const [spine] = await readShelf(['GRAN TURISMO 3', 'SLUS-20034']);

    expect(spine.productCode).toBe('SLUS-20034');
    expect(spine).not.toHaveProperty('productCodes');
  });
});
