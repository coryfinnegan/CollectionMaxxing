import { recordDecision, snapshotGate } from './rowDecisions';

const rows = [{ id: 'a' }, { id: 'b' }];
const ids = (kept: { id: string }[] | null) => kept?.map((r) => r.id);

describe('what of a fetched session may still be applied', () => {
  it('leaves out rows decided since the fetch started, and rows still being sent', () => {
    const begin = snapshotGate();
    const sending = recordDecision('a');
    const apply = begin();
    recordDecision('b')();
    sending();

    expect(ids(apply(rows))).toEqual([]);
    expect(ids(begin()(rows))).toEqual(['a', 'b']);
  });

  it('keeps a row out while any decision on it is still being sent', () => {
    const begin = snapshotGate();
    const first = recordDecision('a');
    recordDecision('a'); // never answered
    first();

    expect(ids(begin()(rows))).toEqual(['b']);
  });

  it('ignores a fetch older than one already applied', () => {
    const begin = snapshotGate();
    const older = begin();
    const newer = begin();

    expect(newer([])).toEqual([]);
    expect(older([])).toBeNull();
  });
});
