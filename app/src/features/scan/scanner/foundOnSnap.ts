// What a shelf snap found, as plain data (#872): the rows of this snap that are standing (not skipped), their boxes, and how sure the
// count is. Read-only: it counts what the stores already hold. The count is the number of cards Review will show for the photo.
import type { CandidateDto } from '@/api/generated/models';
import type { Rect } from '@/native/cm-vision';
import type { FoundPhase } from '../cards/copy';
import type { PicSnap } from '../pipeline/pipelineStore';

export interface FoundRow {
  key: string;
  box?: Rect;
  /** The box is the PC reader's guess (`boxSource` is `server`): outlined softly (#924). */
  soft?: true;
}

const isSkipped = (rows: readonly CandidateDto[], candidateId: string | undefined, localId: string) =>
  rows.some((s) => (!!candidateId && s.id === candidateId) || (!!s.localId && s.localId === localId));

/**
 * The phone's rows (one per item it read) and the server's rows added from this snap (a card whose segment is the snap's), leaving out
 * every row that is skipped or rejected. A phone row whose card the server made counts once.
 */
export function foundRows(snap: PicSnap, cards: readonly CandidateDto[], skipped: readonly CandidateDto[]): FoundRow[] {
  const rows: FoundRow[] = [];
  const claimed = new Set<string>();
  for (const item of snap.items) {
    const card = cards.find((c) => c.id === item.candidateId) ?? cards.find((c) => !!c.localId && c.localId === item.localId);
    if (card) claimed.add(card.id);
    if (card?.decision === 'rejected' || isSkipped(skipped, item.candidateId, item.localId)) continue;
    const b = item.payload.box;
    const box = b && b.x != null && b.y != null && b.width != null && b.height != null ? { x: b.x, y: b.y, width: b.width, height: b.height } : undefined;
    rows.push({ key: item.localId, ...(box ? { box } : {}) });
  }
  if (snap.segmentId) {
    for (const c of cards) {
      if (claimed.has(c.id) || c.segmentId !== snap.segmentId || c.decision === 'rejected') continue;
      rows.push({ key: c.id, ...(c.box ? { box: { x: c.box.x, y: c.box.y, width: c.box.w, height: c.box.h } } : {}), ...(c.box && c.boxSource === 'server' ? { soft: true as const } : {}) });
    }
  }
  return rows;
}

/**
 * `reading` while the phone reads; `about` once its rows are in but the server's own read of this photo is still to come (or on its way);
 * `final` once that has landed, or will not come (no reader, or the upload gave up).
 */
export function foundPhase(snap: PicSnap, shelfReader: boolean): FoundPhase {
  if (snap.phase === 'reading') return 'reading';
  const serverPending = shelfReader && (!snap.sent || !!snap.shelfUpload);
  return serverPending ? 'about' : 'final';
}
