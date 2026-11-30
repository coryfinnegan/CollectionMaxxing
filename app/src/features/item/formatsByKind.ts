// Which release formats a work of each kind comes in.
// MIRRORS the server's rule, `ReleaseFormats.Fits` in src/CollectionMaxxing.Domain/Catalog/ReleaseFormats.cs:
// change one, change the other. The server refuses a format that does not fit (`item.format_does_not_fit`); this keeps
// the app from offering one. `Other` and `Unknown` fit nothing.
import type { ReleaseFormat, WorkKind } from '@/api/generated/models';
import { formats } from '@/features/library/labels';

const BOOK_FORMATS: ReleaseFormat[] = ['hardcover', 'paperback', 'mass_market', 'board_book', 'spiral_bound'];
const VIDEO_FORMATS: ReleaseFormat[] = ['vhs', 'betamax', 'laserdisc', 'dvd', 'bluray', 'uhd_bluray'];
const GAME_FORMATS: ReleaseFormat[] = ['game_cartridge', 'game_disc', 'game_card'];

const FAMILY: Record<WorkKind, ReleaseFormat[]> = {
  book: BOOK_FORMATS,
  film: VIDEO_FORMATS,
  tv: VIDEO_FORMATS,
  game: GAME_FORMATS,
  other: [],
};

/** Whether a work of this kind comes in this format. */
export const formatFitsKind = (format: ReleaseFormat, kind: WorkKind): boolean => FAMILY[kind].includes(format);

/** The formats that fit a kind, in the order the format list gives them. */
export const formatsForKind = (kind: WorkKind): ReleaseFormat[] => formats.filter((f) => formatFitsKind(f, kind));

/**
 * The same filter for a scanned row, which carries no kind: the family of its current format, a game when it has a
 * platform, and every real format when nothing says (a read the catalog could not place).
 */
export function formatsLikeRelease(release: { format: ReleaseFormat; platform: string | null }): ReleaseFormat[] {
  const family = [BOOK_FORMATS, VIDEO_FORMATS, GAME_FORMATS].find((f) => f.includes(release.format));
  if (family) return formats.filter((f) => family.includes(f));
  if (release.platform) return formats.filter((f) => GAME_FORMATS.includes(f));
  return formats.filter((f) => [...BOOK_FORMATS, ...VIDEO_FORMATS, ...GAME_FORMATS].includes(f));
}
