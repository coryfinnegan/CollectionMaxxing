// Covers on the PC (#935): the phone reads the print, the server's reader reads the picture, and the phone's card is held back
// while the answer is on its way, so a wrong card never shows and then changes. These drive a real SnapPipeline against the mock
// server, with the phone's file pieces faked.
import { waitFor } from '@testing-library/react-native';
import { HttpResponse, http } from 'msw';
import type { CandidateDto } from '@/api/generated/models';
import { logger } from '@/lib/auth/log';
import { MOCK_LIBRARY_ID } from '@/mocks/data';
import { identifyMock } from '@/mocks/identify';
import { shelfMock } from '@/mocks/read-shelf';
import { scanMock } from '@/mocks/scan';
import { server } from '@/mocks/server';
import { patchCandidate } from '@/features/review/api';
import { useCardsStore } from '../cards/cardsStore';
import { createDiscardOutbox, setDiscardOutbox } from '../session/discards';
import { mergeSnapshotIntoCards } from '../session/sessionApi';
import { MemoryKeyValueStore } from '../tray/trayStore';
import { pictureCounts, pictureLines } from './lines';
import { RecordingVision, STILL } from '../recognition/fakes';
import { RecognitionConfigStore } from '../recognition/config';
import { DEFAULT_RECOGNITION_CONFIG } from '../recognition/defaults';
import { setRecognition } from '../recognition/device';
import { EngineSelector } from '../recognition/EngineSelector';
import { clearPipelineData } from './clearPipelineData';
import { createDevicePipelineDeps } from './device';
import { createPipelineStore } from './pipelineStore';
import { COVER_HARD_WAIT_MS, COVER_WAIT_MS, recheckShelfUploads, resumeShelfUploads, SHELF_TIMEOUT_MS, stopShelfUploads, WORDLESS_MAX_TRIES } from './shelfUpgrade';
import { SnapPipeline } from './SnapPipeline';
import { FakeShelfFiles, makeKit, readItem, readingOf, resetKit } from './testKit';

const phoneRead = readItem('Dune');
const jaws = readItem('Jaws');

const gate = () => {
  let release: () => void = () => undefined;
  const hold = new Promise<void>((resolve) => (release = resolve));
  return { hold, release };
};

const kitStores: object[] = [];

function coverKit(options: { coverEnabled?: boolean; waitMs?: number; storage?: MemoryKeyValueStore } = {}) {
  const kit = makeKit(options.storage ? { store: createPipelineStore({ storage: options.storage }) } : {});
  const store = kit.deps.store;
  const files = new FakeShelfFiles(kit.fs);
  files.coverEnabled = options.coverEnabled ?? true;
  if (options.waitMs !== undefined) files.shelf.waitMs = options.waitMs;
  kit.deps.shelf = files.shelf;
  let clock = 1_000_000;
  const deps = { ...kit.deps, now: () => clock };
  const pipeline = new SnapPipeline(deps);
  const notices: (string | null)[] = [];
  pipeline.setNoticeHandler((message) => notices.push(message));
  kitStores.push(store);
  return {
    ...kit,
    deps,
    store,
    files,
    pipeline,
    notices,
    advance: (ms: number) => {
      clock += ms;
    },
  };
}
type Kit = ReturnType<typeof coverKit>;

const coverShot = (kit: Kit) => kit.snapEvent('shutter', 'single_cover');
const cards = () => Object.values(useCardsStore.getState().byId);
const titles = () => cards().map((c) => c.visibleText);
const skipped = () => Object.values(useCardsStore.getState().skipped);
const lines = (kit: Kit) => pictureLines(kit.store.getState().snaps, [...cards(), ...skipped()], kit.tray.getState().online);
const statuses = (kit: Kit) => lines(kit).map((l) => l.status);
const settled = (kit: Kit) => waitFor(() => expect(kit.store.getState().snaps.every((s) => !s.shelfUpload)).toBe(true));
const sent = () => waitFor(() => expect(shelfMock.requests.length).toBeGreaterThan(0));

/** Every title that was ever on a card, so a card that showed and went is caught. */
function watchCards() {
  const seen = new Set<string>();
  const stop = useCardsStore.subscribe((s) => Object.values(s.byId).forEach((c) => seen.add(c.visibleText ?? '')));
  return { seen, stop };
}

const serverRow = (title: string, seq = 90): CandidateDto =>
  ({
    id: `5e5e5e5e-0000-4000-8000-${String(seq).padStart(12, '0')}`,
    seq,
    changeSeq: 100 + seq,
    source: 'picture_server_model',
    visibleText: title,
    localId: null,
    box: null,
    boxSource: null,
    resolution: 'not_found',
    release: null,
    inferred: { title },
    alternatives: null,
    decision: 'undecided',
    copies: 1,
    alreadyOwnedCount: 0,
    ownedAt: [],
    createdItemId: null,
    userEdited: false,
    needsArt: false,
    needsCoverVerify: false,
  }) as unknown as CandidateDto;

/** The server's answer when it read a different release: its row, then the phone's row skipped. */
const answerWithAnother = (kit: Kit, title: string) => {
  const session = scanMock.sessions.get(kit.tray.getState().sessionId!)!;
  const phone = session.candidates.at(-1)!;
  Object.assign(phone, { decision: 'rejected', skipReason: 'server_did_not_see', changeSeq: ++session.seq });
  shelfMock.rows = [serverRow(title), { ...phone }];
};

const offlineOnce = () =>
  server.use(http.post(/:read-shelf$/, () => HttpResponse.error(), { once: true }));

beforeEach(() => {
  jest.spyOn(logger, 'warn').mockImplementation(() => undefined);
  scanMock.reset();
  identifyMock.reset();
  shelfMock.reset();
  useCardsStore.getState().reset();
  setDiscardOutbox(createDiscardOutbox({ storage: new MemoryKeyValueStore() }));
});
afterEach(() => {
  for (const store of kitStores.splice(0)) stopShelfUploads(store);
  resetKit();
  scanMock.reset();
  jest.restoreAllMocks();
});

describe('what is sent', () => {
  it('sends a cover to the PC at 1024 px, after identify has the phone’s print read with no fallback', async () => {
    const kit = coverKit();
    kit.reader.script(readingOf([phoneRead], { engine: 'vision_pipeline' }));
    await kit.pipeline.onSnap(await coverShot(kit));

    await settled(kit);
    expect(identifyMock.requests[0]!.body).toMatchObject({ engine: 'vision_pipeline', shotKind: 'single_cover' });
    expect(identifyMock.requests[0]!.body.fellBackFrom).toBeUndefined();
    expect(shelfMock.requests).toHaveLength(1);
    expect(Math.max(kit.files.shrinks[0]!.width, kit.files.shrinks[0]!.height)).toBe(1024);
  });

  it('sends no cover to a server that does not read covers, and shows the phone’s card at once', async () => {
    const kit = coverKit({ coverEnabled: false });
    kit.reader.script(readingOf([phoneRead]));
    await kit.pipeline.onSnap(await coverShot(kit));

    expect(titles()).toEqual(['Dune']);
    expect(shelfMock.requests).toHaveLength(0);
  });

  it('reads Review’s cover shot as one item and does not send it to the reader', async () => {
    const kit = coverKit();
    kit.reader.script(readingOf([phoneRead]));
    await kit.pipeline.onSnap(await coverShot(kit));
    await settled(kit);
    const row = cards()[0]!;
    shelfMock.requests = [];
    kit.reader.script(readingOf([jaws]));

    await kit.pipeline.onSnap(await kit.snapEvent('shutter', 'shelf_segment'), { bound: { candidateId: row.id, onDone: () => undefined } });

    expect(kit.reader.options.at(-1)).toEqual({ shotKind: 'single_cover' });
    expect(identifyMock.requests.at(-1)!.body).toMatchObject({ shotKind: 'single_cover', kind: 'cover' });
    await new Promise((resolve) => setTimeout(resolve, 50)); // an upload would have started by now
    await new Promise((resolve) => setTimeout(resolve, 50)); // an upload would have started by now
    expect(shelfMock.requests).toHaveLength(0);
  });

  it('asks the reader even when the scanner has closed for Review before identify answered', async () => {
    const kit = coverKit();
    const { hold, release } = gate();
    identifyMock.hold = hold;
    kit.reader.script(readingOf([phoneRead]));
    const done = kit.pipeline.onSnap(await coverShot(kit));
    await waitFor(() => expect(identifyMock.requests).toHaveLength(1));
    kit.pipeline.stop();
    release();
    await done;

    await sent();
  });
});

describe('the card while the PC reads', () => {
  it('shows nothing but a reading line until the PC answers, then only the PC’s card', async () => {
    const kit = coverKit();
    const { hold, release } = gate();
    shelfMock.hold = hold;
    const watch = watchCards();
    kit.reader.script(readingOf([phoneRead]));
    await kit.pipeline.onSnap(await coverShot(kit));
    await sent();

    expect(cards()).toHaveLength(0);
    expect(statuses(kit)).toEqual(['identifying']);
    expect(pictureCounts(lines(kit))).toEqual({ items: 1, processing: 1 });
    answerWithAnother(kit, 'Blade Runner');
    release();

    await settled(kit);
    watch.stop();
    expect(titles()).toEqual(['Blade Runner']);
    expect([...watch.seen]).toEqual(['Blade Runner']);
    expect(skipped().map((c) => c.visibleText)).toEqual(['Dune']);
  });

  it('keeps the row held when it arrives by the event stream or a snapshot', async () => {
    const kit = coverKit();
    const { hold, release } = gate();
    shelfMock.hold = hold;
    kit.reader.script(readingOf([phoneRead]));
    await kit.pipeline.onSnap(await coverShot(kit));
    await sent();

    mergeSnapshotIntoCards(scanMock.sessions.get(kit.tray.getState().sessionId!)!.candidates);
    expect(cards()).toHaveLength(0);
    release();
    await settled(kit);
    expect(titles()).toEqual(['Dune']);
  });

  it('shows the phone’s card when the PC reads the same release', async () => {
    const kit = coverKit();
    kit.reader.script(readingOf([phoneRead]));
    await kit.pipeline.onSnap(await coverShot(kit));

    await settled(kit);
    expect(titles()).toEqual(['Dune']);
    expect(statuses(kit)).toEqual(['done']);
  });

  it('shows the phone’s card after the wait, and a later answer settles it', async () => {
    const kit = coverKit({ waitMs: 30 });
    const { hold, release } = gate();
    shelfMock.hold = hold;
    kit.reader.script(readingOf([phoneRead]));
    await kit.pipeline.onSnap(await coverShot(kit));

    await waitFor(() => expect(titles()).toEqual(['Dune']));
    answerWithAnother(kit, 'Blade Runner');
    release();
    await settled(kit);
    expect(titles()).toEqual(['Blade Runner']);
    expect(skipped().map((c) => c.visibleText)).toEqual(['Dune']);
  });

  it('leaves a card the person acted on before the PC answered', async () => {
    const kit = coverKit({ waitMs: 10 });
    const { hold, release } = gate();
    shelfMock.hold = hold;
    kit.reader.script(readingOf([phoneRead]));
    await kit.pipeline.onSnap(await coverShot(kit));
    await waitFor(() => expect(cards()).toHaveLength(1));
    const updated = await patchCandidate(kit.tray.getState().sessionId!, cards()[0]!.id, { decision: 'accepted' });
    useCardsStore.getState().setDecision(updated.id, updated);
    answerWithAnother(kit, 'Blade Runner');
    release();

    await settled(kit);
    expect(titles().sort()).toEqual(['Blade Runner', 'Dune']);
  });

  it.each([
    ['unreachable', () => offlineOnce()],
    ['refusing', () => void (shelfMock.refusals = [{ status: 404 }])],
  ])('shows the phone’s card at once when the PC is %s', async (_name, fail) => {
    const kit = coverKit({ waitMs: 60_000 });
    fail();
    kit.reader.script(readingOf([phoneRead]));
    await kit.pipeline.onSnap(await coverShot(kit));

    await waitFor(() => expect(titles()).toEqual(['Dune']));
  });

  it('holds the card again for a cover sent once the connection is back', async () => {
    const kit = coverKit({ waitMs: 60_000 });
    identifyMock.failWith = 503;
    kit.reader.script(readingOf([phoneRead]));
    await kit.pipeline.onSnap(await coverShot(kit));
    expect(cards()).toHaveLength(0);
    expect(statuses(kit)).toEqual(['queued']);

    identifyMock.failWith = null as never;
    const { hold, release } = gate();
    shelfMock.hold = hold;
    await kit.pipeline.flush();
    await sent();
    expect(cards()).toHaveLength(0);
    release();
    await settled(kit);
    expect(titles()).toEqual(['Dune']);
  });

  it('shows nothing of a scan that was discarded while the PC was reading', async () => {
    const kit = coverKit({ waitMs: 20 });
    const { hold, release } = gate();
    shelfMock.hold = hold;
    kit.reader.script(readingOf([phoneRead]));
    await kit.pipeline.onSnap(await coverShot(kit));
    await sent();

    kit.tray.getState().clear();
    useCardsStore.getState().reset();
    release();
    await settled(kit);
    await new Promise((resolve) => setTimeout(resolve, 40));
    expect(cards()).toHaveLength(0);
  });

  it('shows nothing of the old library after a switch while the PC was reading', async () => {
    const kit = coverKit({ waitMs: 20 });
    const { hold, release } = gate();
    shelfMock.hold = hold;
    kit.reader.script(readingOf([phoneRead]));
    await kit.pipeline.onSnap(await coverShot(kit));
    await sent();

    stopShelfUploads(kit.store);
    useCardsStore.getState().reset();
    release();
    await new Promise((resolve) => setTimeout(resolve, 40));
    expect(cards()).toHaveLength(0);
  });
});

describe('more than one', () => {
  it('reads two covers in a row, each held until its own answer', async () => {
    const kit = coverKit();
    const { hold, release } = gate();
    shelfMock.hold = hold;
    kit.reader.script(readingOf([phoneRead]), readingOf([jaws]));
    await kit.pipeline.onSnap(await coverShot(kit));
    await kit.pipeline.onSnap(await coverShot(kit));
    expect(cards()).toHaveLength(0);
    release();

    await settled(kit);
    expect(shelfMock.requests).toHaveLength(2);
    expect(titles().sort()).toEqual(['Dune', 'Jaws']);
  });

  it('sends a cover before shelves that are still waiting, without stopping the one in flight', async () => {
    const kit = coverKit();
    kit.files.enabled = true;
    const { hold, release } = gate();
    shelfMock.hold = hold;
    kit.reader.script(readingOf([readItem('One')]), readingOf([readItem('Two')]), readingOf([jaws]));
    await kit.pipeline.onSnap(await kit.snapEvent('shutter', 'shelf_segment'));
    await sent();
    await kit.pipeline.onSnap(await kit.snapEvent('shutter', 'shelf_segment'));
    await kit.pipeline.onSnap(await coverShot(kit));
    expect(shelfMock.requests).toHaveLength(1);
    release();

    await settled(kit);
    const [first, second, third] = kit.store.getState().snaps.map((s) => s.snapId);
    expect(shelfMock.requests.map((r) => r.snapId)).toEqual([first, third, second]);
  });

  it('sends and holds a cover again after the app was killed and reopened', async () => {
    const storage = new MemoryKeyValueStore();
    const first = coverKit({ storage, waitMs: 60_000 });
    shelfMock.hold = new Promise(() => undefined);
    first.reader.script(readingOf([phoneRead]));
    await first.pipeline.onSnap(await coverShot(first));
    await sent();
    const saved = new MemoryKeyValueStore();
    saved.set('scan-pipeline-v1', storage.getString('scan-pipeline-v1')!);
    const session = first.tray.getState().sessionId!;
    const snapshot = scanMock.sessions.get(session)!.candidates;
    const stills = first.snaps;
    stopShelfUploads(first.store);
    useCardsStore.getState().reset();
    shelfMock.requests = [];
    const { hold, release } = gate();
    shelfMock.hold = hold;

    const store = createPipelineStore({ storage: saved });
    resumeShelfUploads({ ...first.deps, store, snaps: stills });
    kitStores.push(store);
    mergeSnapshotIntoCards(snapshot);
    await sent();
    expect(cards()).toHaveLength(0);
    release();

    await waitFor(() => expect(titles()).toEqual(['Dune']));
  });
});

describe('a cover with no print on it', () => {
  const nothing = () => readingOf([], { engine: 'vision_pipeline' });

  it('goes to the PC with an empty list, and its answer becomes the card and the receipt line', async () => {
    const kit = coverKit();
    shelfMock.rows = [serverRow('Akira')];
    kit.reader.script(nothing());
    await kit.pipeline.onSnap(await coverShot(kit));

    await settled(kit);
    expect(identifyMock.requests[0]!.body.items).toEqual([]);
    expect(titles()).toEqual(['Akira']);
    expect(lines(kit).map((l) => [l.title, l.status])).toEqual([['Akira', 'done']]);
    expect(kit.notices.filter(Boolean)).toEqual([]);
  });

  it('says it could not be read only once the PC found nothing either', async () => {
    const kit = coverKit();
    const { hold, release } = gate();
    shelfMock.hold = hold;
    kit.reader.script(nothing());
    await kit.pipeline.onSnap(await coverShot(kit));
    await sent();
    expect(kit.notices.filter(Boolean)).toEqual([]);
    expect(statuses(kit)).toEqual(['identifying']);
    release();

    await waitFor(() => expect(kit.store.getState().lost).toEqual([{ libraryId: MOCK_LIBRARY_ID, kind: 'unread' }]));
    expect(kit.store.getState().snaps).toHaveLength(0);
  });

  it('waits for the connection instead of saying nothing was found', async () => {
    const kit = coverKit();
    offlineOnce();
    kit.reader.script(nothing());
    await kit.pipeline.onSnap(await coverShot(kit));
    await waitFor(() => expect(kit.store.getState().snaps[0]?.shelfUpload).toBe(true));

    expect(kit.notices.filter(Boolean)).toEqual([]);
  });

  it('is said straight away when the server reads no covers', async () => {
    const kit = coverKit({ coverEnabled: false });
    kit.reader.script(nothing());
    await kit.pipeline.onSnap(await coverShot(kit));

    expect(kit.notices.at(-1)).toBe("Couldn't read that. Move a little closer.");
    expect(identifyMock.requests).toHaveLength(0);
  });

  it('sends an imported picture with no print as one cover, and says it is not empty', async () => {
    const kit = coverKit();
    shelfMock.rows = [serverRow('Akira')];
    kit.reader.script(nothing());

    await expect(kit.pipeline.onSnap(await kit.snapEvent('import', 'unknown'))).resolves.toBe(true);

    await settled(kit);
    expect(identifyMock.requests[0]!.body.shotKind).toBe('single_cover');
    expect(titles()).toEqual(['Akira']);
  });

  it('keeps a waiting wordless cover when another picture’s line is removed', async () => {
    const kit = coverKit();
    shelfMock.hold = new Promise(() => undefined);
    kit.reader.script(nothing(), readingOf([jaws]));
    await kit.pipeline.onSnap(await coverShot(kit));
    await kit.pipeline.onSnap(await coverShot(kit));
    const second = kit.store.getState().snaps[1]!;

    kit.pipeline.removeItem(second.snapId, jaws.localId);

    expect(kit.store.getState().snaps).toHaveLength(1);
  });
});

const nothingRead = () => readingOf([], { engine: 'vision_pipeline' });
const busy = (times: number) => (shelfMock.refusals = Array.from({ length: times }, () => ({ status: 503, retryAfter: 1 })));
const unread = { libraryId: MOCK_LIBRARY_ID, kind: 'unread' };
const failed = { libraryId: MOCK_LIBRARY_ID, kind: 'failed' };

describe('a wordless cover never vanishes without a word', () => {
  it('stays queued through a library switch and is sent on the way back', async () => {
    const kit = coverKit();
    shelfMock.hold = new Promise(() => undefined);
    kit.reader.script(nothingRead());
    await kit.pipeline.onSnap(await coverShot(kit));
    await sent();

    stopShelfUploads(kit.store);
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(kit.store.getState().snaps).toMatchObject([{ shelfUpload: true, items: [] }]);

    shelfMock.hold = null;
    shelfMock.rows = [serverRow('Akira')];
    resumeShelfUploads(kit.deps);
    await settled(kit);
    expect(titles()).toEqual(['Akira']);
  });

  it('is cleared by signing out', async () => {
    const kit = coverKit();
    shelfMock.hold = new Promise(() => undefined);
    kit.reader.script(nothingRead());
    await kit.pipeline.onSnap(await coverShot(kit));
    await sent();

    await clearPipelineData();
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(kit.store.getState()).toMatchObject({ snaps: [], lost: [] });
  });

  it('is recorded when nothing is found with no scanner open, and the record survives another launch', async () => {
    const storage = new MemoryKeyValueStore();
    const kit = coverKit({ storage });
    offlineOnce();
    kit.reader.script(nothingRead());
    await kit.pipeline.onSnap(await coverShot(kit));
    await waitFor(() => expect(kit.store.getState().snaps[0]?.shelfUpload).toBe(true));
    const saved = new MemoryKeyValueStore();
    saved.set('scan-pipeline-v1', storage.getString('scan-pipeline-v1')!);
    stopShelfUploads(kit.store);

    const store = createPipelineStore({ storage: saved });
    kitStores.push(store);
    resumeShelfUploads({ ...kit.deps, store });

    await waitFor(() => expect(store.getState().lost).toEqual([unread]));
    expect(createPipelineStore({ storage: saved }).getState().lost).toEqual([unread]);
    store.getState().dismissLost(MOCK_LIBRARY_ID);
    expect(createPipelineStore({ storage: saved }).getState().lost).toEqual([]);
  });

  it('is kept and asked again when the PC is busy, and says it was busy only when that runs out', async () => {
    const kit = coverKit();
    busy(WORDLESS_MAX_TRIES);
    kit.reader.script(nothingRead());
    await kit.pipeline.onSnap(await coverShot(kit));

    for (let tries = 1; tries <= WORDLESS_MAX_TRIES; tries += 1) {
      await waitFor(() => expect(shelfMock.requests).toHaveLength(tries));
      await new Promise((resolve) => setTimeout(resolve, 15));
      if (tries < WORDLESS_MAX_TRIES) expect(kit.store.getState().snaps[0]?.shelfUpload).toBe(true);
      kit.advance(10 * 60_000);
      await kit.pipeline.flush();
    }

    await waitFor(() => expect(kit.store.getState().lost).toEqual([{ libraryId: MOCK_LIBRARY_ID, kind: 'busy' }]));
    expect(kit.notices.filter(Boolean)).toEqual([]);
  });

  it('does not make other pictures wait out its longer back-off', async () => {
    const kit = coverKit();
    busy(3);
    kit.reader.script(nothingRead(), readingOf([jaws]));
    await kit.pipeline.onSnap(await coverShot(kit));
    for (let tries = 1; tries < 3; tries += 1) {
      await waitFor(() => expect(shelfMock.requests).toHaveLength(tries));
      await new Promise((resolve) => setTimeout(resolve, 15));
      kit.advance(2_000);
      await kit.pipeline.flush();
    }
    await waitFor(() => expect(shelfMock.requests).toHaveLength(3));
    await new Promise((resolve) => setTimeout(resolve, 15));

    await kit.pipeline.onSnap(await coverShot(kit));

    await waitFor(() => expect(titles()).toEqual(['Jaws']));
    expect(kit.store.getState().snaps[0]?.shelfUpload).toBe(true);
  });

  it('is recorded when the server stops reading covers before it is sent', async () => {
    const kit = coverKit();
    identifyMock.failWith = 503;
    kit.reader.script(nothingRead());
    await kit.pipeline.onSnap(await coverShot(kit));
    const asked = identifyMock.requests.length;

    identifyMock.failWith = null as never;
    kit.files.coverEnabled = false;
    await kit.pipeline.flush();

    expect(identifyMock.requests).toHaveLength(asked);
    expect(kit.store.getState().snaps).toEqual([]);
    expect(kit.store.getState().lost).toEqual([failed]);
  });

  it('is not sent for Review’s cover shot, which the server takes no picture of', async () => {
    const kit = coverKit();
    kit.reader.script(readingOf([phoneRead]), nothingRead());
    await kit.pipeline.onSnap(await coverShot(kit));
    await settled(kit);

    await kit.pipeline.onSnap(await coverShot(kit), { bound: { candidateId: cards()[0]!.id, onDone: () => undefined } });

    expect(identifyMock.requests).toHaveLength(1);
    expect(kit.notices.at(-1)).toBe("Couldn't read that. Move a little closer.");
  });
});

describe('how long a card is held', () => {
  const HOLD = 61_234;

  it('is 8 seconds, and never more than 20 from the snap', () => {
    expect(COVER_WAIT_MS).toBe(8_000);
    expect(COVER_HARD_WAIT_MS).toBe(20_000);
  });

  it('starts over when the upload is queued and when it starts', async () => {
    const kit = coverKit();
    const timers = jest.spyOn(global, 'setTimeout');
    shelfMock.hold = new Promise(() => undefined);
    kit.reader.script(readingOf([phoneRead]));
    await kit.pipeline.onSnap(await coverShot(kit));
    await sent();

    expect(timers.mock.calls.filter((c) => c[1] === COVER_WAIT_MS)).toHaveLength(3); // identify, queued, upload
  });

  it('ends 20 seconds after the snap however late the upload starts', async () => {
    const kit = coverKit({ waitMs: HOLD });
    const { hold, release } = gate();
    identifyMock.hold = hold;
    shelfMock.hold = new Promise(() => undefined);
    kit.reader.script(readingOf([phoneRead]));
    const done = kit.pipeline.onSnap(await coverShot(kit));
    await waitFor(() => expect(identifyMock.requests).toHaveLength(1));
    kit.advance(COVER_HARD_WAIT_MS - 40);
    release();
    await done;

    await waitFor(() => expect(titles()).toEqual(['Dune']));
  });

  it('forgets the hold of a discarded scan and of a stopped queue', async () => {
    const discard = (kit: Kit) => {
      kit.tray.getState().clear();
      recheckShelfUploads(kit.store);
    };
    for (const end of [discard, (kit: Kit) => stopShelfUploads(kit.store)]) {
      const kit = coverKit({ waitMs: HOLD });
      shelfMock.hold = new Promise(() => undefined);
      shelfMock.requests = [];
      kit.reader.script(readingOf([phoneRead]));
      await kit.pipeline.onSnap(await coverShot(kit));
      await sent();
      expect(Object.keys(useCardsStore.getState().held)).toHaveLength(1);

      end(kit);

      await waitFor(() => expect(useCardsStore.getState().held).toEqual({}));
      expect(useCardsStore.getState().holding).toEqual({});
      expect(cards()).toEqual([]);
      stopShelfUploads(kit.store);
      useCardsStore.getState().reset();
      resetKit();
    }
  });
});

describe('the scanner closing before identify answers', () => {
  it('draws the card all the same, so it shows when the PC agrees', async () => {
    const kit = coverKit();
    const { hold, release } = gate();
    identifyMock.hold = hold;
    kit.reader.script(readingOf([phoneRead]));
    const done = kit.pipeline.onSnap(await coverShot(kit));
    await waitFor(() => expect(identifyMock.requests).toHaveLength(1));
    kit.pipeline.stop();
    release();
    await done;

    await waitFor(() => expect(titles()).toEqual(['Dune']));
  });
});

describe('the phone’s own match from before', () => {
  it('leaves with the row the server skips', async () => {
    useCardsStore.getState().showLocal({ id: 'local:s:a', localId: 'a', visibleText: 'Dune' } as CandidateDto);
    useCardsStore.getState().hold('s', ['a']);
    useCardsStore.getState().merge([{ id: 'x', localId: 'a', changeSeq: 1 }]);
    useCardsStore.getState().skip([{ id: 'x', localId: 'a', changeSeq: 2, decision: 'rejected' } as CandidateDto]);
    expect(useCardsStore.getState().local).toEqual({});
  });
});

describe('what the phone itself reads with', () => {
  afterEach(() => setRecognition(undefined));

  it('is the printed text on a cover, never the picture model', async () => {
    const vision = new RecordingVision({ [STILL.uri]: { text: [] } }, { capabilities: { available: true, vision: true, guidedGeneration: true, contextSize: 4096 } });
    const store = new RecognitionConfigStore({ storage: new MemoryKeyValueStore(), fetcher: async () => ({ status: 'notModified' }) });
    setRecognition({ store, selector: new EngineSelector({ vision, settings: () => store.current() }) });

    const reading = await createDevicePipelineDeps(MOCK_LIBRARY_ID).recognition.read(STILL, () => {}, { shotKind: 'single_cover' });

    expect(reading.engine).toBe('vision_pipeline');
    expect(vision.readCalls).toEqual([]);
  });

  it.each([
    ['a server from before covers', { shelfReader: true }, false],
    ['a server that reads covers', { shelfReader: true, coverReader: true }, true],
  ])('asks %s for covers only if it says it can', async (_name, flags, reads) => {
    const store = new RecognitionConfigStore({
      storage: new MemoryKeyValueStore(),
      fetcher: async () => ({ status: 'ok', body: { ...DEFAULT_RECOGNITION_CONFIG, ...flags } }),
    });
    await store.refresh();
    expect(store.coverReader()).toBe(reads);
  });
});

describe('a shelf photo the phone read nothing on', () => {
  const shelfShot = (kit: Kit) => kit.snapEvent('shutter', 'shelf_segment');

  it('is sent to identify with no items, then to the reader as a shelf', async () => {
    const kit = coverKit();
    shelfMock.rows = [serverRow('Akira'), serverRow('Jaws', 91)];
    kit.reader.script(nothingRead());

    await kit.pipeline.onSnap(await shelfShot(kit));
    await waitFor(() => expect(titles()).toEqual(['Akira', 'Jaws']));

    expect(identifyMock.requests[0]!.body).toMatchObject({ items: [], shotKind: 'shelf_segment' });
    expect(Math.max(kit.files.shrinks[0]!.width, kit.files.shrinks[0]!.height)).toBeGreaterThan(1024); // the shelf size, not the cover's
    expect(kit.store.getState().snaps[0]!.items).toHaveLength(2);
    expect(kit.notices.filter(Boolean)).toEqual([]);
  });

  it('says it could not be read only once the server found nothing either', async () => {
    const kit = coverKit();
    kit.reader.script(nothingRead());

    await kit.pipeline.onSnap(await shelfShot(kit));

    await waitFor(() => expect(kit.store.getState().lost).toEqual([unread]));
    expect(shelfMock.requests).toHaveLength(1);
  });

  it('is kept through a library switch', async () => {
    const kit = coverKit();
    shelfMock.hold = new Promise(() => undefined);
    kit.reader.script(nothingRead());
    await kit.pipeline.onSnap(await shelfShot(kit));
    await sent();

    stopShelfUploads(kit.store);
    await new Promise((resolve) => setTimeout(resolve, 30));

    expect(kit.store.getState().snaps).toMatchObject([{ shelfUpload: true, items: [] }]);
  });

  it('is not sent to a server that does not take it, and says so at once', async () => {
    const kit = coverKit({ coverEnabled: false });
    kit.reader.script(nothingRead());

    await kit.pipeline.onSnap(await shelfShot(kit));

    expect(identifyMock.requests).toHaveLength(0);
    expect(kit.notices.at(-1)).toBe("Couldn't read that. Move a little closer.");
  });
});

describe('a photo auto-snap took that the phone read nothing on', () => {
  const auto = (kit: Kit, shotKind: 'single_cover' | 'shelf_segment') => kit.snapEvent('auto', shotKind);

  it('is not sent when it is framed as a shelf, which often only means the gate fired', async () => {
    const kit = coverKit();
    kit.reader.script(nothingRead());

    await kit.pipeline.onSnap(await auto(kit, 'shelf_segment'));

    expect(identifyMock.requests).toHaveLength(0);
    expect(kit.store.getState()).toMatchObject({ snaps: [], lost: [] });
    expect(kit.notices.filter(Boolean)).toEqual([]);
  });

  it('is sent when it is a cover, and says nothing when the server finds nothing', async () => {
    const kit = coverKit();
    kit.reader.script(nothingRead());

    await kit.pipeline.onSnap(await auto(kit, 'single_cover'));
    await waitFor(() => expect(kit.store.getState().snaps).toEqual([]));

    expect(shelfMock.requests).toHaveLength(1);
    expect(kit.store.getState().lost).toEqual([]);
    expect(kit.notices.filter(Boolean)).toEqual([]);
  });

  it('says nothing when the server stops reading covers before it is sent', async () => {
    const kit = coverKit();
    identifyMock.failWith = 503;
    kit.reader.script(nothingRead());
    await kit.pipeline.onSnap(await auto(kit, 'single_cover'));

    identifyMock.failWith = null as never;
    kit.files.coverEnabled = false;
    await kit.pipeline.flush();

    expect(kit.store.getState()).toMatchObject({ snaps: [], lost: [] });
  });
});

describe('what is said about a server that could not read a photo', () => {
  it.each([
    ['whose reader is off', [{ status: 409, code: 'scan.reader_off' }]],
    ['that answers 500', Array.from({ length: WORDLESS_MAX_TRIES }, () => ({ status: 500, retryAfter: 1 }))],
  ])('does not blame the aim (a server %s)', async (_name, refusals) => {
    const kit = coverKit();
    shelfMock.refusals = [...refusals];
    kit.reader.script(nothingRead());
    await kit.pipeline.onSnap(await coverShot(kit));

    for (let tries = 1; tries <= refusals.length; tries += 1) {
      await waitFor(() => expect(shelfMock.requests).toHaveLength(tries));
      await new Promise((resolve) => setTimeout(resolve, 15));
      kit.advance(10 * 60_000);
      await kit.pipeline.flush();
    }

    await waitFor(() => expect(kit.store.getState().lost).toEqual([failed]));
  });

  it('calls a read that never answered busy', async () => {
    const kit = coverKit();
    const timers = jest.spyOn(global, 'setTimeout');
    shelfMock.hold = new Promise(() => undefined);
    kit.reader.script(nothingRead());
    await kit.pipeline.onSnap(await coverShot(kit));
    await sent();

    (timers.mock.calls.find((c) => c[1] === SHELF_TIMEOUT_MS)![0] as () => void)();

    await waitFor(() => expect(kit.store.getState().lost).toEqual([{ libraryId: MOCK_LIBRARY_ID, kind: 'busy' }]));
  });

  it('waits at least half a minute before the fourth try', async () => {
    const kit = coverKit();
    busy(4);
    kit.reader.script(nothingRead());
    await kit.pipeline.onSnap(await coverShot(kit));
    for (let tries = 1; tries <= 3; tries += 1) {
      await waitFor(() => expect(shelfMock.requests).toHaveLength(tries));
      await new Promise((resolve) => setTimeout(resolve, 15));
      if (tries < 3) kit.advance(2_000);
      await kit.pipeline.flush();
    }

    kit.advance(20_000);
    await kit.pipeline.flush();
    await new Promise((resolve) => setTimeout(resolve, 100)); // a fourth try would have been made by now
    expect(shelfMock.requests).toHaveLength(3);

    kit.advance(11_000);
    await kit.pipeline.flush();
    await waitFor(() => expect(shelfMock.requests).toHaveLength(4));
  });
});

describe('the losses kept', () => {
  const OTHER = 'd0000000-0000-4000-8000-0000000000ff';
  const both = () => {
    const kit = coverKit();
    kit.store.getState().noteLost(MOCK_LIBRARY_ID, 'unread');
    kit.store.getState().noteLost(OTHER, 'unread');
    return kit;
  };

  it('dismisses one library’s only', () => {
    const kit = both();
    kit.store.getState().dismissLost(MOCK_LIBRARY_ID);
    expect(kit.store.getState().lost).toEqual([{ libraryId: OTHER, kind: 'unread' }]);
  });

  it('forgets a discarded library’s, and only that', () => {
    const kit = both();
    kit.store.getState().clearLibrary(MOCK_LIBRARY_ID);
    expect(kit.store.getState().lost).toEqual([{ libraryId: OTHER, kind: 'unread' }]);
  });
});

describe('a cover held late or behind a shelf', () => {
  it('is held again for one sent long after it was taken', async () => {
    const storage = new MemoryKeyValueStore();
    const first = coverKit({ storage, waitMs: 60_000 });
    shelfMock.hold = new Promise(() => undefined);
    first.reader.script(readingOf([phoneRead]));
    await first.pipeline.onSnap(await coverShot(first));
    await sent();
    const saved = new MemoryKeyValueStore();
    saved.set('scan-pipeline-v1', storage.getString('scan-pipeline-v1')!);
    const snapshot = scanMock.sessions.get(first.tray.getState().sessionId!)!.candidates;
    stopShelfUploads(first.store);
    useCardsStore.getState().reset();
    shelfMock.requests = [];

    first.advance(10 * 60_000);
    const store = createPipelineStore({ storage: saved });
    resumeShelfUploads({ ...first.deps, store });
    kitStores.push(store);
    mergeSnapshotIntoCards(snapshot);
    await sent();
    await new Promise((resolve) => setTimeout(resolve, 50));

    expect(cards()).toHaveLength(0);
  });

  it('stays held past the usual wait while a shelf is ahead of it', async () => {
    const kit = coverKit({ waitMs: 300 });
    shelfMock.hold = new Promise(() => undefined);
    kit.reader.script(readingOf([jaws]), readingOf([phoneRead]));
    await kit.pipeline.onSnap(await kit.snapEvent('shutter', 'shelf_segment'));
    await sent();

    await kit.pipeline.onSnap(await coverShot(kit));
    await new Promise((resolve) => setTimeout(resolve, 600));

    expect(titles()).not.toContain('Dune');
  });
});
