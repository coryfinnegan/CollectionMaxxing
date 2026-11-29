// The shapes the recognition engines share. Nothing here carries picture data: only text and fields.
import type { ItemCompleteness, ReleaseFormat, WorkKind } from '@/api/generated/models';
import type { ModelConfidence, Rect, TextLine } from '@/native/cm-vision';
import type { ShotKind } from '../shotkind/shotKind';
import type { CueKind } from './coverKind';

/** A still the camera took. `uri` stays on the phone and is only ever handed to the native module. */
export interface Still {
  uri: string;
  width: number;
  height: number;
}

/** What one item looks like after either engine has read it. The model is a hint: nothing here says "confirmed". */
export interface ReadItem {
  localId: string;
  /** The model's visibleText hint plus the Vision lines that matched it. */
  text: string;
  title: string;
  creator?: string;
  kind: WorkKind;
  format?: ReleaseFormat;
  platform?: string;
  edition?: string;
  completeness?: ItemCompleteness;
  /** A game's product code printed on its label (`SNS-8C-USA`, `SLUS-00594`), as read from Vision's text. The server names the game from it. */
  productCode?: string;
  /** Two or more different codes the cover printed, when the read cannot tell which was misread (never beside `productCode`). The server keeps the one its table names a game for. */
  productCodes?: string[];
  /** A shelf spine's distinct lines in the spine's order (at most 12, the server's cap), so the server can ask another line of it. A single-cover shot's read and a model-only read have none; a cover lying among a shelf shot's spines has its lines, as the PC's eval rebuild gives them. */
  lines?: string[];
  /** Normalized 0..1 on the still, origin top-left. Absent when no Vision text matched. */
  box?: Rect;
  /** The piece is too wide to mark one place (guardPieces.ts): it keeps its `box` here, so every step that combines reads sees the geometry it always did, but the box is neither sent nor stored nor outlined. */
  boxless?: true;
  order: number;
  confidence: ModelConfidence;
  /**
   * Set on a shelf shot's item that only the picture model read: at a place where the Vision pipeline found nothing, or beside a Vision item that read
   * the place as something else (`addableItems`). The model can read a title that happens to exist, so the server matches such an item but keeps it for
   * review (tier T2 at most) instead of adding it; it is also how the server tells the two engines' reads of one place apart, so that it shows the one
   * that grounds better. An item Vision read, or that the model read the same way Vision did, is never unconfirmed; neither is any item of a single
   * cover or of a model-only read.
   */
  unconfirmed?: boolean;
}

export type EngineName = 'apple_model' | 'vision_pipeline' | 'fm_text';
export type FellBackFrom = 'unavailable' | 'declined' | 'timeout' | 'contextExceeded';

export interface SnapTimings {
  totalMs: number;
  /** Time in the language model; absent for the Vision text engine. */
  modelMs?: number;
  /** Time in Vision text and rectangle reads. */
  visionMs: number;
}

/** What the Vision text engine saw and how it split it, kept for the eval record. The scanner never sends it anywhere. */
export interface OcrReading {
  /** The cleaned lines the engine split, as it split them (box normalized 0..1, origin top-left). */
  lines: TextLine[];
  /** For each piece the engine made, the indexes of its lines in `lines`. */
  pieces: number[][];
}

export interface SnapReading {
  items: ReadItem[];
  /** The Vision text engine's lines and pieces; only its own reading has them. */
  ocr?: OcrReading;
  /**
   * What the cover cue saw on a single-item shot, as one short line of text (`describeCue`, coverCue.ts): the rectangles found and why each was
   * left out, the format, kind and product code it gave, and whether it came in time. For the eval record only; the scanner ignores it.
   */
  coverCue?: string;
  /**
   * The kind the shelf's own print says it is a shelf of (`shelfKind`): a film shelf prints a disc or tape format, a running time or the
   * aspect its picture is in, a game shelf a console's name, a book shelf a bestseller line. It needs two spines (pieces of the split) that
   * print it, since one spine can be read as several lines. It belongs to the snap, never to a read. The server lets it speak only when no
   * read of the snap names that kind; then it lists releases of that kind first where they score level, and takes a kind it denies off a
   * read, which changes how that read scores. Absent on a single-item shot (its own print speaks for its one item) and on a shelf whose
   * print says nothing, says two things, or says one thing on one spine.
   */
  printKind?: CueKind;
  /** Items that were there but could not be read; the scanner shows its "Get closer" chip when above 0. */
  unreadableCount: number;
  /**
   * The model ran out of time and these are the items it had finished. The reading stands as an ordinary one (the scanner ignores this); the eval
   * runner reports it so the PC counts the read as a timeout. Absent when the model finished in time.
   */
  timedOut?: true;
  /** How many covers Vision found lying side by side on the shot (multiCover.ts); absent when none. */
  coverCount?: number;
  engine: EngineName;
  fellBackFrom?: FellBackFrom;
  timings: SnapTimings;
}

/** What the reader knows about the shot beyond the still itself. */
export interface ReadOptions {
  /** What the framing said this shot was; absent on re-reads of snaps stored before classification. */
  shotKind?: ShotKind;
  /**
   * A shelf shot is read by the Vision pipeline first, and the picture model adds the items it found where Vision found nothing.
   * `false` reads with the model alone; the eval runner does, because it reads and scores the Vision pipeline as its own engine.
   */
  combine?: boolean;
  /** The shape the picture model is asked to write; the selector sets it from what Vision read. `full` when absent. */
  modelSchema?: 'spine' | 'full';
}

export interface RecognitionEngine {
  readonly name: EngineName;
  isAvailable(): Promise<boolean>;
  read(still: Still, onItem: (item: ReadItem) => void, options?: ReadOptions): Promise<SnapReading>;
}

/** Cuts a region (normalized, origin top-left) out of a still and returns the new still. Only the halves of a wide shot use it. */
export interface StillCropper {
  crop(still: Still, region: Rect): Promise<Still>;
}

/** Thrown by the model engines when the model gave no usable reading; the selector reads that snap with the next tier down. */
export class ModelUnusableError extends Error {
  constructor(readonly reason: FellBackFrom) {
    super(`The on-device model gave no reading (${reason}).`);
    this.name = 'ModelUnusableError';
  }
}
