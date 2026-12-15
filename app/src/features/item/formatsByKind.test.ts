import type { ReleaseFormat, WorkKind } from '@/api/generated/models';
import { formats } from '@/features/library/labels';
import { formatFitsKind, formatsForKind } from './formatsByKind';

const BOOK: ReleaseFormat[] = ['hardcover', 'paperback', 'mass_market', 'board_book', 'spiral_bound'];
const VIDEO: ReleaseFormat[] = ['vhs', 'betamax', 'laserdisc', 'dvd', 'bluray', 'uhd_bluray'];
const GAME: ReleaseFormat[] = ['game_cartridge', 'game_disc', 'game_card'];

// The server's rule (ReleaseFormats.Fits in the Domain project), format by format, for every kind.
const EXPECTED: Record<WorkKind, ReleaseFormat[]> = { book: BOOK, film: VIDEO, tv: VIDEO, game: GAME, other: [] };

describe('formatsForKind mirrors the server rule', () => {
  for (const kind of Object.keys(EXPECTED) as WorkKind[]) {
    for (const format of formats) {
      const fits = EXPECTED[kind].includes(format);
      it(`${format} ${fits ? 'fits' : 'does not fit'} a ${kind}`, () => {
        expect(formatFitsKind(format, kind)).toBe(fits);
        expect(formatsForKind(kind).includes(format)).toBe(fits);
      });
    }
  }

  it('lists a kind in the order of the format list', () => {
    expect(formatsForKind('film')).toEqual(VIDEO);
    expect(formatsForKind('other')).toEqual([]);
  });
});
