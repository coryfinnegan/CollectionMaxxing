// Test pieces shared by the eval runner and screen tests: the real Vision text engine over a fake vision module,
// a fake file system that records every download and delete, a config store whose server answer the test can change,
// a fake app state to send the app to the background and back, and an outbox in memory that survives a relaunch.
import { evalApi } from './api';
import { createEvalRunner, DownloadError, type AppStateSource, type EvalRunner } from './runner';
import { RecognitionConfigStore } from '@/features/scan/recognition/config';
import { DEFAULT_RECOGNITION_CONFIG, type RecognitionConfig } from '@/features/scan/recognition/defaults';
import { EngineSelector } from '@/features/scan/recognition/EngineSelector';
import { line, modelItem, okRead, RecordingVision, testIds, type Scene } from '@/features/scan/recognition/fakes';
import type { RecognizeTextOptions, TextLine } from '@/native/cm-vision';
import type { Resizer } from '@/features/scan/autosnap/snapPhoto';
import { setPictureFiles, trackPicture } from '@/features/scan/pictureFiles';
import { MemoryKeyValueStore } from '@/features/scan/tray/trayStore';
import { evalsMock, goldenPhotos, holdRun } from '@/mocks/evals';

export const uriOf = (id: string) => `file:///cache/cm-evals/${id}.jpg`;
/** Where a test resizer that scales a golden photo puts the scaled picture. The kit has a scene for it too. */
export const scaledUriOf = (id: string) => uriOf(id).replace('.jpg', '-scaled.jpg');

/** What the fake vision module sees for a golden photo: two lines of text (and items for the model, which the runner never asks). */
export const sceneFor = (id: string, overrides: Partial<Scene> = {}): Scene => ({
  read: okRead([modelItem(`Title of ${id}`, `Title of ${id}`, 0), modelItem(`Other of ${id}`, `Other of ${id}`, 1)]),
  extract: okRead([modelItem(`Title of ${id}`, `Title of ${id}`, 0), modelItem(`Other of ${id}`, `Other of ${id}`, 1)]),
  text: [line(`Title of ${id}`, 0.1, 0.1, 0.1, 0.5), line(`Other of ${id}`, 0.5, 0.1, 0.1, 0.5)],
  ...overrides,
});

export interface KitOptions {
  photos?: number;
  /** Puts every photo in the single set; by default the first half are shelves. */
  singles?: boolean;
  /** The app's TestFlight build number; none for web. */
  buildNumber?: string;
  /** Per photo id: replace parts of its scene. */
  scenes?: Record<string, Partial<Scene>>;
  /** Server config versions: the n-th refresh gets the n-th version (the last one repeats). */
  versions?: string[];
  /** Makes the download of this photo fail for good: the PC answers 404 about it. */
  failDownload?: string[];
  /** The next downloads fail like this, one entry each, before any photo downloads: 'network' for no answer at all, or the HTTP status the PC answered. */
  downloadFailures?: ('network' | number)[];
  /** How big the golden photo is on the PC; 3000 x 4000 when left out. */
  size?: { width: number; height: number };
  /** Replaces the resizer, which keeps the picture as it is (the scanner's own scales to 2576 px, which the tests that care ask for). */
  resize?: Resizer;
  /** Called each time the runner asks the engine to read a photo, to pause or stop in the middle of a run. */
  onRead?: (uri: string) => void | Promise<void>;
  /**
   * Answers a text read before the fake vision engine does: return the lines for a request shape of its own, or undefined to let the engine replay the
   * scene's (which says each line's pass). Throw to fail the read. Called for every text read, so it can also move a fake clock.
   */
  text?: (imageUri: string, options: RecognizeTextOptions | undefined) => TextLine[] | undefined;
  /** Wraps the runner's Vision text engine, to fail it, answer for it or move a fake clock. */
  pipeline?: (real: EngineSelector['tiers']['pipeline']) => EngineSelector['tiers']['pipeline'];
  /** The runner's clock; the real one when left out. */
  now?: () => number;
  /** Called each time a photo is sent to the PC, before the request goes out: hold the promise to keep the send pending, reject it to fail the send. */
  onSend?: (photoId: string) => void | Promise<void>;
  /** The PC already holds a run with these photos stored (as if an earlier session had read them). */
  held?: string[];
  /** Called each time the runner waits (a send that failed, or the PC scoring), with how long it asked to wait: hold the promise to keep it waiting. */
  onSleep?: (ms: number) => void | Promise<void>;
}

export function makeKit(options: KitOptions = {}) {
  evalsMock.access = 'enabled';
  evalsMock.photos = goldenPhotos(options.photos ?? 4);
  if (options.singles) evalsMock.photos = evalsMock.photos.map((p) => ({ ...p, set: 'single' as const }));
  // the runner reads shelf photos before single ones, each set in id order
  const ids = [...evalsMock.photos].sort((a, b) => (a.set === b.set ? a.id.localeCompare(b.id) : a.set.localeCompare(b.set))).map((p) => p.id);
  if (options.held) holdRun(options.held);

  // The scenes are for the golden photo and for the picture a test resizer makes of it: what the engines read is whichever the runner hands them.
  const scenes = Object.fromEntries(ids.flatMap((id) => [uriOf(id), scaledUriOf(id)].map((uri) => [uri, sceneFor(id, options.scenes?.[id])])));
  class Vision extends RecordingVision {
    /** Every picture a text read and a rectangle search were asked for, in order: which picture each tier really read. */
    readonly textCalls: { imageUri: string; options?: RecognizeTextOptions }[] = [];
    readonly rectangleCalls: string[] = [];

    override async recognizeText(...args: Parameters<RecordingVision['recognizeText']>) {
      this.textCalls.push({ imageUri: args[0], options: args[1] });
      return options.text?.(args[0], args[1]) ?? super.recognizeText(...args);
    }

    override async detectRectangles(...args: Parameters<RecordingVision['detectRectangles']>) {
      this.rectangleCalls.push(args[0]);
      return super.detectRectangles(...args);
    }
  }
  const vision = new Vision(scenes);
  // The phone's app bundle says the build number through the native device status.
  if (options.buildNumber) vision.setDeviceStatus({ thermalState: 'nominal', osVersion: '26.0', buildNumber: options.buildNumber });

  const deleted: string[] = [];
  const downloaded: string[] = [];
  const downloadFailures = [...(options.downloadFailures ?? [])];
  setPictureFiles({
    storage: new MemoryKeyValueStore(),
    remove: async (uri) => {
      deleted.push(uri);
    },
  });
  const files = {
    async download(id: string) {
      const failure = downloadFailures.shift();
      if (failure === 'network') throw new Error('Network request failed');
      if (failure) throw new DownloadError(`The PC answered ${failure}.`, failure);
      if (options.failDownload?.includes(id)) throw new DownloadError('The PC answered 404.', 404);
      downloaded.push(id);
      return trackPicture(uriOf(id));
    },
    async sizeOf() {
      return options.size ?? { width: 3000, height: 4000 };
    },
  };
  const keepAsIs: Resizer = async (photo) => ({ uri: photo.uri, width: photo.width, height: photo.height });

  const versions = options.versions ?? ['v1'];
  let refreshes = 0;
  const configFor = (version: string): RecognitionConfig => ({
    ...DEFAULT_RECOGNITION_CONFIG,
    version,
    prompt: { template: `Prompt for ${version}.`, outputRules: `Rules for ${version}.` },
    engine: { modelTimeoutMs: 1234 + versions.indexOf(version), maxItemsPerSnap: 17 },
  });
  const store = new RecognitionConfigStore({
    storage: new MemoryKeyValueStore(),
    fetcher: async () => {
      const version = versions[Math.min(refreshes, versions.length - 1)];
      refreshes += 1;
      return { status: 'ok', etag: version, body: configFor(version) };
    },
  });
  /** The config version the engines saw each time they asked for their settings. */
  const settingsRead: string[] = [];
  const settings = () => {
    const current = store.current();
    settingsRead.push(current.version);
    return current;
  };
  const realSelector = new EngineSelector({ vision, settings, newId: testIds });
  /** How often the phone was told to stay awake and to let go, and whether it is being held awake right now. */
  const awake = { on: 0, off: 0, held: false };

  /** The app in front or not: `go('background')` and `go('active')` are the owner leaving and coming back. */
  const listeners = new Set<(state: string) => void>();
  const app = {
    state: 'active' as string,
    go(next: 'active' | 'background' | 'inactive') {
      this.state = next;
      listeners.forEach((l) => l(next));
    },
  };
  const appState: AppStateSource = {
    current: () => app.state,
    subscribe: (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
  };

  /** The readings the PC has not taken: shared by every runner this kit makes, so a relaunch finds what the app left. */
  const outbox = new MemoryKeyValueStore();
  /** Every wait the runner asked for, in milliseconds. A wait ends at once. */
  const sleeps: number[] = [];
  const created: EvalRunner[] = [];

  const real = realSelector.tiers.pipeline;
  const wrapped = options.pipeline ? options.pipeline(real) : real;
  /** Every picture the runner asked the engine to read, in order. */
  const reads: { imageUri: string; shotKind?: string }[] = [];
  let running = 0;
  let mostAtOnce = 0;
  const pipeline: typeof real = {
    name: wrapped.name,
    isAvailable: () => wrapped.isAvailable(),
    async read(still, onItem, readOptions) {
      reads.push({ imageUri: still.uri, shotKind: readOptions?.shotKind });
      running += 1;
      mostAtOnce = Math.max(mostAtOnce, running);
      try {
        await options.onRead?.(still.uri);
        return await wrapped.read(still, onItem, readOptions);
      } finally {
        running -= 1;
      }
    },
  };

  const build = (): EvalRunner => {
    const runner = createEvalRunner({
      api: {
        ...evalApi,
        sendPhoto: async (photoId, results) => {
          await options.onSend?.(photoId);
          return evalApi.sendPhoto(photoId, results);
        },
      },
      files,
      resize: options.resize ?? keepAsIs,
      now: options.now,
      // as on the phone (device.ts): the pipeline is the scanner's own
      pipeline,
      config: store,
      vision,
      device: { model: 'iPhone16,1', appVersion: '1.2.3' },
      keepAwake: {
        on: async () => {
          awake.on += 1;
          awake.held = true;
        },
        off: async () => {
          awake.off += 1;
          awake.held = false;
        },
      },
      outbox,
      appState,
      sleep: async (ms) => {
        sleeps.push(ms);
        await options.onSleep?.(ms);
      },
    });
    created.push(runner);
    return runner;
  };

  const runner = build();
  return {
    runner,
    vision,
    reads,
    settingsRead,
    mostReadsAtOnce: () => mostAtOnce,
    store,
    ids,
    deleted,
    downloaded,
    awake,
    configFor,
    app,
    sleeps,
    outbox,
    /** The app killed and opened again: a new runner over the same PC, the same outbox and the same phone. */
    relaunch() {
      created.forEach((r) => r.dispose());
      return build();
    },
  };
}

