import { reviewable } from './grouping';
import { SKIP_REASON_COPY, skipReasonLabel, skippedRows, skippedTitleOf } from './skipped';
import { candidate, release } from './testData';

describe('skipped rows', () => {
  it('lists the rejected rows that did not become items, in scan order, each with its reason', () => {
    const second = candidate({ decision: 'rejected', skipReason: 'unfound_spine', visibleText: 'Marlow Atlas' });
    const first = candidate({ decision: 'rejected', skipReason: 'repeat' });
    first.seq = second.seq - 1;
    const rows = skippedRows([second, candidate(), candidate({ decision: 'rejected', createdItemId: 'item-1' }), first]);
    expect(rows.map((r) => r.candidate.id)).toEqual([first.id, second.id]);
    expect(rows.map((r) => r.reason)).toEqual(['repeat', 'unfound_spine']);
  });

  it('gives a row the person skipped no server reason', () => {
    const [row] = skippedRows([candidate({ decision: 'rejected', skipReason: null })]);
    expect(row?.reason).toBeNull();
  });

  it('leaves out a server read that a phone row stands in for: it is no card of its own, so Put back would make a second one', () => {
    const folded = candidate({ decision: 'rejected', skipReason: 'repeat', source: 'picture_server_model' });
    const phoneRepeat = candidate({ decision: 'rejected', skipReason: 'repeat', source: 'picture_text' });
    const serverSkipOfAnotherKind = candidate({ decision: 'rejected', skipReason: 'place', source: 'picture_server_model' });
    const rows = skippedRows([folded, phoneRepeat, serverSkipOfAnotherKind]);
    expect(rows.map((r) => r.candidate.id).sort()).toEqual([phoneRepeat.id, serverSkipOfAnotherKind.id].sort());
  });

  it('shows a server read the person skipped themselves (no server reason)', () => {
    const own = candidate({ decision: 'rejected', skipReason: null, source: 'picture_server_model' });
    expect(skippedRows([own]).map((r) => r.candidate.id)).toEqual([own.id]);
  });

  it('leaves review as it was: a skipped row is still not reviewable', () => {
    const skipped = candidate({ decision: 'rejected', skipReason: 'place' });
    expect(reviewable([skipped, candidate()])).toHaveLength(1);
  });

  it('says why in plain words', () => {
    expect(SKIP_REASON_COPY.repeat).toBe('Read twice');
    expect(SKIP_REASON_COPY.place).toBe("Couldn't tell where it sat");
    expect(SKIP_REASON_COPY.fragment).toBe('Only part of a title');
    expect(SKIP_REASON_COPY.unfound_spine).toBe('Nothing in the catalog matched');
    expect(SKIP_REASON_COPY.owned).toBe('Already in your library');
    expect(SKIP_REASON_COPY.wishlist).toBe('On your wishlist');
    expect(SKIP_REASON_COPY.server_did_not_see).toBe('The server read this shelf differently');
    expect(SKIP_REASON_COPY.person).toBe('You skipped it');
  });

  it('names a row by what was read: its release, then its read text, then its code', () => {
    expect(skippedTitleOf(candidate({ release: release(1, 'Orchard Songs'), visibleText: 'ORCHARD SONGS' }))).toBe('Orchard Songs');
    expect(skippedTitleOf(candidate({ visibleText: ' Marlow Atlas ' }))).toBe('Marlow Atlas');
    expect(skippedTitleOf(candidate({ rawCode: '123' }))).toBe('Code 123');
    expect(skippedTitleOf(candidate({ rawCode: null }))).toBe('Unknown item');
  });
});

it.each([
  ['single_cover', 'The server read this cover differently'],
  ['loose_item', 'The server read this photo differently'],
  ['shelf_segment', 'The server read this shelf differently'],
  [undefined, 'The server read this shelf differently'],
] as const)('names what the server read differently (%s)', (shotKind, line) => {
  expect(skipReasonLabel('server_did_not_see', shotKind)).toBe(line);
});
