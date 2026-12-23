// Add and Undo say only what they know (#940, #964): an answer that never came is not a "no". The same request is sent again with
// the same key, and nothing is added twice.
import { act, fireEvent, screen } from '@testing-library/react-native';
import { HttpResponse, http } from 'msw';
import * as scanning from '@/api/generated/scanning/scanning';
import type { CandidateDto } from '@/api/generated/models';
import { useCardsStore } from '@/features/scan/cards/cardsStore';
import { createPipelineStore, setPipelineStore } from '@/features/scan/pipeline/pipelineStore';
import { createDiscardOutbox, setDiscardOutbox } from '@/features/scan/session/discards';
import { createSessionCountersStore, setSessionCountersStore } from '@/features/scan/session/sessionCounters';
import { setSessionContextStorage } from '@/features/scan/session/sessionContext';
import { getTrayStore, setTrayStore } from '@/features/scan/tray/storage';
import { createTrayStore, MemoryKeyValueStore } from '@/features/scan/tray/trayStore';
import { MOCK_LIBRARY_ID } from '@/mocks/data';
import { resetItems } from '@/mocks/items';
import { conflict, scanMock } from '@/mocks/scan';
import { reviewMock } from '@/mocks/scan-review';
import { server } from '@/mocks/server';
import { renderWithProviders } from '@/test/render';
import { createProvisionalOutbox, setProvisionalOutbox } from './provisionals';
import { ReviewList } from './ReviewList';
import { candidate, release } from './testData';
import { createWalkStore, setWalkStore } from './walkStore';

const SESSION = 'a0000000-0000-4000-8000-000000000001';
const COMMIT = '*/api/v1/scan-sessions/:id/commit';
const PATCH = '*/api/v1/scan-sessions/:id/candidates/:cid';
const SNAPSHOT = '*/api/v1/scan-sessions/:id';
const UNDO = /\/api\/v1\/scan-sessions\/([^/]+)\/commit:undo$/;
const ADD_UNCONFIRMED = "Couldn't confirm the add. Tap Add again. Nothing is added twice.";
const UNDO_UNCONFIRMED = "Couldn't confirm the undo. Tap Undo again.";

const session = () => scanMock.sessions.get(SESSION)!;
const seed = (rows: CandidateDto[]) =>
  scanMock.sessions.set(SESSION, { id: SESSION, libraryId: MOCK_LIBRARY_ID, seq: 100, candidates: rows, answers: new Map(), status: 'open', provisionals: [] });
const row = (title: string, n: number, extra: Partial<CandidateDto> = {}) => candidate({ release: release(n, title, { format: 'paperback' }), ...extra });

const tray = () => getTrayStore(MOCK_LIBRARY_ID).getState();
const wait = (ms = 100) => act(async () => void (await new Promise((resolve) => setTimeout(resolve, ms))));
const open = () => renderWithProviders(<ReviewList libraryId={MOCK_LIBRARY_ID} sessionId={SESSION} onOpenResult={jest.fn()} />);
const press = async (label: string) => {
  const target = await screen.findByLabelText(label);
  await act(async () => void fireEvent.press(target));
};
const said = async (line: string) => expect((await screen.findAllByText(line)).length).toBeGreaterThan(0);
const keys = () => reviewMock.commits.map((c) => c.key);

beforeEach(() => {
  scanMock.reset();
  reviewMock.reset();
  resetItems();
  useCardsStore.getState().reset();
  setSessionContextStorage(new MemoryKeyValueStore());
  setProvisionalOutbox(createProvisionalOutbox({ storage: new MemoryKeyValueStore() }));
  setDiscardOutbox(createDiscardOutbox({ storage: new MemoryKeyValueStore() }));
  setTrayStore(createTrayStore({ storage: new MemoryKeyValueStore() }));
  setPipelineStore(createPipelineStore({ storage: new MemoryKeyValueStore() }));
  setSessionCountersStore(createSessionCountersStore({ storage: new MemoryKeyValueStore() }));
  setWalkStore(createWalkStore({ storage: new MemoryKeyValueStore() }));
  tray().setSessionId(SESSION);
});
afterEach(() => {
  jest.restoreAllMocks();
  setSessionContextStorage(undefined);
  setProvisionalOutbox(undefined);
  setDiscardOutbox(undefined);
  setTrayStore(undefined);
  setPipelineStore(undefined);
  setSessionCountersStore(undefined);
  setWalkStore(undefined);
});

describe('an Add whose answer is lost', () => {
  const realCommit = scanning.commitScanSession;
  it.each([
    ['the connection drops', () => void (reviewMock.loseNextCommitAnswer = true)],
    [
      'the request times out',
      () =>
        void jest.spyOn(scanning, 'commitScanSession').mockImplementationOnce(async (...args) => {
          await realCommit(...args);
          throw new Error('The operation timed out');
        }),
    ],
    [
      'the server answers with a 502',
      () => {
        jest.spyOn(scanning, 'commitScanSession').mockImplementationOnce(async (...args) => {
          await realCommit(...args);
          const { ApiError } = jest.requireActual<typeof import('@/lib/http')>('@/lib/http');
          throw new ApiError(502, {});
        });
      },
    ],
  ])('says it could not confirm when %s, and sends the same key again', async (_how, lose) => {
    seed([row('Alien', 1)]);
    lose();
    await open();
    await press('Add 1 item');

    await said(ADD_UNCONFIRMED);
    expect(screen.queryByText(/Nothing was added/)).toBeNull();

    await press('Add 1 item');

    await said('Added 1 item');
    expect(keys()).toHaveLength(2);
    expect(keys()[1]).toBe(keys()[0]);
    expect(reviewMock.made.get(SESSION)).toHaveLength(1);
  });

  it('sends the same key again although a row arrived in between', async () => {
    seed([row('Alien', 1)]);
    reviewMock.loseNextCommitAnswer = true;
    await open();
    await press('Add 1 item');
    await said(ADD_UNCONFIRMED);
    const late = row('Heat', 2);
    session().candidates.push(late);
    await act(async () => void useCardsStore.getState().merge([late]));

    await press('Add 2 items');

    await said('Added 1 item. 1 title was left out.');
    expect(keys()[1]).toBe(keys()[0]);
    expect(reviewMock.made.get(SESSION)).toHaveLength(1);
  });

  it('does not say nothing was added when the retry cannot save a pick', async () => {
    const pick = candidate({
      resolution: 'ambiguous',
      release: null,
      alternatives: [release(2, 'Dune A', { format: 'paperback' }), release(3, 'Dune B', { format: 'hardcover' })] as never,
    });
    seed([row('Alien', 1)]);
    reviewMock.loseNextCommitAnswer = true;
    await open();
    await press('Add 1 item');
    await said(ADD_UNCONFIRMED);
    await act(async () => void useCardsStore.getState().merge([pick]));
    await act(async () => void fireEvent.press(await screen.findByLabelText(/^Select Dune A/)));
    server.use(http.patch(PATCH, () => HttpResponse.error()));

    await press('Add 2 items');

    await said(ADD_UNCONFIRMED);
    expect(screen.queryByText(/Nothing was added/)).toBeNull();
  });

  it('keeps the words of a clear refusal', async () => {
    seed([row('Alien', 1)]);
    server.use(http.post(COMMIT, () => HttpResponse.json({ status: 422, title: 'x' }, { status: 422 })));
    await open();
    await press('Add 1 item');

    await said("That didn't work. Try again. Nothing was added, and your picks are still checked.");
  });

  it('does not say nothing was added when the server says the scan was added already', async () => {
    seed([row('Alien', 1)]);
    server.use(http.post(COMMIT, () => conflict('scan.already_committed', 'This scan session was already added to the library.')));
    await open();
    await press('Add 1 item');

    await said('This scan session was already added to the library.');
    expect(screen.queryByText(/Nothing was added/)).toBeNull();
  });
});

describe('an Undo whose answer is lost', () => {
  const addAlien = async () => {
    seed([row('Alien', 1)]);
    await open();
    await press('Add 1 item');
    await said('Added 1 item');
  };

  it.each([
    ['the connection drops', () => HttpResponse.error()],
    ['the server falls over', () => HttpResponse.json({ status: 500, title: 'x' }, { status: 500 })],
  ])('says it could not confirm when %s', async (_how, answer) => {
    await addAlien();
    server.use(http.post(UNDO, answer, { once: true }));

    await press('Undo');

    await said(UNDO_UNCONFIRMED);
    expect(screen.queryByText(/still in your library/)).toBeNull();
    await press('Undo');
    await screen.findByText(/Undone/);
    expect(reviewMock.undos).toHaveLength(1); // the one that reached the mock
  });

  it('says the same when the status cannot be read after a refusal', async () => {
    await addAlien();
    server.use(
      http.post(UNDO, () => conflict('scan.undo_items_changed', 'Conflict'), { once: true }),
      http.get(SNAPSHOT, () => HttpResponse.error()),
    );

    await press('Undo');

    await said(UNDO_UNCONFIRMED);
    expect(screen.queryByText(/Conflict/)).toBeNull();
  });

  it('keeps the words of a clear refusal', async () => {
    await addAlien();
    reviewMock.failNextUndo = 403;

    await press('Undo');

    await said("You don't have permission to change this library. The items are still in your library.");
  });

  it('claims nothing when a refused retry follows a lost answer', async () => {
    await addAlien();
    server.use(http.post(UNDO, () => HttpResponse.error(), { once: true }));
    await press('Undo');
    await said(UNDO_UNCONFIRMED);
    reviewMock.failNextUndo = 429;

    await press('Undo');

    await said(UNDO_UNCONFIRMED);
    expect(screen.queryByText(/still in your library/)).toBeNull();
  });
});
