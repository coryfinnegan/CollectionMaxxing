// Picks the engine for each snap. A shelf shot is read by the Vision pipeline alone (#933). A single cover or loose item is read by
// the Apple model when it can see pictures; by Vision text for that one snap when the picture read declines, runs out of time or room,
// or the model cannot see pictures at all. The next snap tries the model again. The OCR-text extraction tier (FmTextEngine) is
// eval-only: the eval runner measures it, but the scanner never reads with it. A single cover read by either engine is checked against
// the case's shape and logos and the cover's printed text (CoverCueEngine.ts), which the engines often get wrong.
import type { ModelCapabilities, ModelUnavailableReason, VisionEngine } from '@/native/cm-vision';
import { isSingleItemShot } from '../shotkind/shotKind';
import { AppleModelEngine } from './AppleModelEngine';
import { withCoverCue } from './CoverCueEngine';
import { FmTextEngine } from './FmTextEngine';
import { VisionPipelineEngine } from './VisionPipelineEngine';
import type { CoverFormatTuning } from './defaults';
import type { ModelEngineDeps } from './modelReading';
import { type EngineName, type FellBackFrom, ModelUnusableError, type ReadItem, type ReadOptions, type RecognitionEngine, type SnapReading, type Still } from './types';

export type AppleIntelligenceState = 'on' | ModelUnavailableReason | 'unknown';

export interface RecognitionState {
  /** The engine the next single cover will try first. A shelf shot is always read by the Vision pipeline. */
  engine: EngineName;
  appleIntelligence: AppleIntelligenceState;
}

export interface SelectorDeps extends ModelEngineDeps {
  /** What a cover's case says about its format, and how long to wait for it; `DEFAULT_COVER_FORMAT_TUNING` unless given. */
  coverFormatTuning?: CoverFormatTuning;
}

const seesPictures = (caps: ModelCapabilities) => caps.available && caps.vision;
const extractsText = (caps: ModelCapabilities) => caps.available && caps.guidedGeneration;

/** A failing store must not fail a shelf snap, or lose the items after it. */
const guarded = (onItem: (item: ReadItem) => void) => (item: ReadItem) => {
  try {
    onItem(item);
  } catch {
    // the item is still in the reading
  }
};

export class EngineSelector {
  private readonly apple: RecognitionEngine;
  private readonly text: RecognitionEngine; // eval-only, see `tiers`
  private readonly pipeline: RecognitionEngine;

  /**
   * The two lower tiers as this selector reads with them. Only the pipeline reads for the scanner; fmText is here so the eval keeps measuring it, cover cue and all. The eval runner reads each tier on its own, and reads these, so
   * what it measures is what the scanner does.
   */
  readonly tiers: { fmText: RecognitionEngine; pipeline: RecognitionEngine };

  constructor(private readonly deps: SelectorDeps) {
    const cued = (engine: RecognitionEngine) => withCoverCue(engine, deps);
    this.apple = cued(new AppleModelEngine(deps));
    this.text = cued(new FmTextEngine(deps));
    this.pipeline = cued(new VisionPipelineEngine(deps));
    this.tiers = { fmText: this.text, pipeline: this.pipeline };
  }

  private get vision(): VisionEngine {
    return this.deps.vision;
  }

  private async capabilities(): Promise<ModelCapabilities | undefined> {
    try {
      return await this.vision.modelCapabilities();
    } catch {
      return undefined;
    }
  }

  /** For Settings → Recognition. */
  async state(): Promise<RecognitionState> {
    const caps = await this.capabilities();
    if (caps && seesPictures(caps)) return { engine: 'apple_model', appleIntelligence: 'on' };
    // A model that reads text but not pictures is on, but the scanner reads with Vision (the text tier is eval-only).
    if (caps && extractsText(caps)) return { engine: 'vision_pipeline', appleIntelligence: 'on' };
    return { engine: 'vision_pipeline', appleIntelligence: caps ? (caps.reason ?? 'notSupported') : 'unknown' };
  }

  /**
   * A shelf shot (anything that is not a single cover or a loose item) is read by the Vision pipeline alone: the picture model's answers
   * vary from run to run on the same shelf, and the kinds it named sent films to books (#933). That is how a shelf is read, not the model
   * failing, so the reading has no fellBackFrom. A single cover or loose item is read by the model, with Vision when it cannot.
   */
  async read(still: Still, onItem: (item: ReadItem) => void, options: ReadOptions = {}): Promise<SnapReading> {
    if (!isSingleItemShot(options.shotKind)) return this.pipeline.read(still, guarded(onItem), options);
    const caps = await this.capabilities();
    if (!caps || !seesPictures(caps)) return this.fallBack(still, onItem, 'unavailable', options);
    // A single cover is corrected by what its case and its text say (the engines are wrapped).
    const read = await this.readModel(still, onItem, options);
    return typeof read === 'string' ? this.fallBack(still, onItem, read, options) : read;
  }

  /**
   * The picture read. The text tier is never tried after it: when the picture read fails, the reason resolves, and the cover is read by
   * Vision with that reason as the snap's fellBackFrom.
   */
  private async readModel(still: Still, onItem: (item: ReadItem) => void, options: ReadOptions): Promise<SnapReading | FellBackFrom> {
    try {
      return await this.apple.read(still, onItem, options);
    } catch (error) {
      return error instanceof ModelUnusableError ? error.reason : 'unavailable';
    }
  }

  private async fallBack(still: Still, onItem: (item: ReadItem) => void, reason: FellBackFrom, options: ReadOptions): Promise<SnapReading> {
    const reading = await this.pipeline.read(still, onItem, options);
    return { ...reading, fellBackFrom: reason };
  }
}
