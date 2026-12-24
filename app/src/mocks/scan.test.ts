// The mock takes barcodes as the server does (SubmitBarcodes), so the app's tests cannot pass on anything the server does not do.
import { createScanSession, scanBarcodes } from '@/api/generated/scanning/scanning';
import { MOCK_LIBRARY_ID } from './data';
import { scanMock } from './scan';

const code = (value: string, copies = 1) => ({ value, symbology: 'ean-13', copies });

async function start(): Promise<string> {
  const response = await createScanSession(MOCK_LIBRARY_ID, {});
  if (response.status !== 201) throw new Error('no session');
  return response.data.id;
}

async function send(id: string, key: string, codes: ReturnType<typeof code>[]) {
  const response = await scanBarcodes(id, { codes }, { headers: { 'Idempotency-Key': key } });
  if (response.status !== 200) throw new Error('refused');
  return response.data.candidates.map((c) => [c.rawCode, c.copies]);
}

beforeEach(() => scanMock.reset());

describe('the mock barcode endpoint', () => {
  it('adds up the copies of a code that is in one batch twice', async () => {
    const id = await start();

    expect(await send(id, 'k1', [code('111'), code('111', 2)])).toEqual([['111', 3]]);
  });

  it('never changes the copies of a code the scan already has', async () => {
    const id = await start();
    await send(id, 'k1', [code('111')]);

    expect(await send(id, 'k2', [code('111', 2)])).toEqual([['111', 1]]);
  });
});
