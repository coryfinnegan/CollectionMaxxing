// Add waits: for the server, for the library list, and for a check of what was left out. The person does not have to wait with it,
// so whatever Add and Undo do after a wait touches only the scan that was added (#962), and Review says only what it knows.
import { act, fireEvent, screen, waitFor } from '@testing-library/react-native';
import { HttpResponse, http } from 'msw';
import type { CandidateDto } from '@/api/generated/models';
import * as items from '@/features/item/useItem';
import { useCardsStore } from '@/features/scan/cards/cardsStore';
import { createPipelineStore, setPipelineStore } from '@/features/scan/pipeline/pipelineStore';
import { createDiscardOutbox, setDiscardOutbox } from '@/features/scan/session/discards';
import { createSessionCountersStore, setSessionCountersStore } from '@/features/scan/session/sessionCounters';
import { setSessionContextStorage } from '@/features/scan/session/sessionContext';
import { getTrayStore, setTrayStore } from '@/features/scan/tray/storage';
import { createTrayStore, MemoryKeyValueStore } from '@/features/scan/tray/trayStore';
import { MOCK_LIBRARY_ID } from '@/mocks/data';
import { resetItems } from '@/mocks/items';
import { scanMock } from '@/mocks/scan';
import { reviewMock } from '@/mocks/scan-review';
import { server } from '@/mocks/server';
import { renderWithProviders } from '@/test/render';
import { createProvisionalOutbox, setProvisionalOutbox } from './provisionals';
import { ReviewList } from './ReviewList';
import { candidate, release } from './testData';
import { createWalkStore, setWalkStore } from './walkStore';

const SESSION = 'a0000000-0000-4000-8000-000000000001';
const NEXT = 'a0000000-0000-4000-8000-000000000010';
const SNAPSHOT = '*/api/v1/scan-sessions/:id';
const COMMIT = '*/api/v1/scan-sessions/:id/commit';
const PATCH = '*/api/v1/scan-sessions/:id/candidates/:cid';

const session = () => scanMock.sessions.get(SESSION)!;
const onServer = (id: string) => session().candidates.find((c) => c.id === id)!;
const seed = (rows: CandidateDto[]) =>
  scanMock.sessions.set(SESSION, { id: SESSION, libraryId: MOCK_LIBRARY_ID, seq: 100, candidates: rows, answers: new Map(), status: 'open', provisionals: [] });
const elsewhere = (id: string, change: Partial<CandidateDto>) => Object.assign(onServer(id), { ...change, changeSeq: ++session().seq });

const row = (title: string, n: number, extra: Partial<CandidateDto> = {}) => candidate({ release: release(n, title, { format: 'paperback' }), ...extra });
const kept = (title: string, n: number, extra: Partial<CandidateDto> = {}) => row(title, n, { decision: 'accepted', ...extra });

const tray = () => getTrayStore(MOCK_LIBRARY_ID).getState();
const send = (code: string) => {
  tray().scan({ value: code, symbology: 'ean-13' });
  tray().plan();
  for (const batch of [...tray().outbox]) tray().confirm(batch.key);
};

/** The next scan: a new session with one code sent and its card here. */
const startNextScan = async () => {
  const card = row('Next', 9);
  await act(async () => {
    tray().setSessionId(NEXT);
    send('999');
    useCardsStore.getState().merge([card]);
  });
  return card;
};
const expectNextScanWhole = (card: CandidateDto) => {
  expect(tray().sessionId).toBe(NEXT);
  expect(tray().lines.map((l) => l.code)).toContain('999');
  expect(useCardsStore.getState().byId[card.id]).toBeDefined();
};

const gate = () => {
  let open: () => void = () => undefined;
  const held = new Promise<void>((resolve) => (open = resolve));
  return {
    held,
    release: () =>
      act(async () => {
        open();
        await new Promise((resolve) => setTimeout(resolve, 100));
      }),
  };
};

const holdListRefresh = () => {
  const g = gate();
  const real = items.invalidateLibraryItems;
  jest.spyOn(items, 'invalidateLibraryItems').mockImplementationOnce(async (client, libraryId) => {
    await g.held;
    return real(client, libraryId);
  });
  return g;
};
/** Holds the next request to this handler, which then goes on to the mock API as usual. */
const holdNext = (method: 'get' | 'post', path: string | RegExp) => {
  const g = gate();
  server.use(
    http[method](
      path,
      async () => {
        await g.held;
        return undefined;
      },
      { once: true },
    ),
  );
  return g;
};

const open = () => renderWithProviders(<ReviewList libraryId={MOCK_LIBRARY_ID} sessionId={SESSION} onOpenResult={jest.fn()} />);
const press = async (label: string) => {
  const target = await screen.findByLabelText(label);
  await act(async () => void fireEvent.press(target));
};
const said = async (line: string, timeout?: number) =>
  expect((await screen.findAllByText(line, {}, timeout ? { timeout } : undefined)).length).toBeGreaterThan(0);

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

describe('the next scan, started before Add has finished', () => {
  it('stays when it starts while the library list refreshes, and Undo then leaves it alone', async () => {
    seed([row('Alien', 1)]);
    const refresh = holdListRefresh();
    await open();
    await press('Add 1 item');
    await waitFor(() => expect(session().status).toBe('committed'));
    const next = await startNextScan();

    await refresh.release();

    await said('Added 1 item');
    expectNextScanWhole(next);
    await press('Undo');
    await screen.findByText(/started a new scan/);
    expect(reviewMock.undos).toHaveLength(0);
    expectNextScanWhole(next);
  });

  it('stays when it starts during the check of what was left out', async () => {
    const [gone, cube] = [kept('Brazil', 2), row('Cube', 3)];
    seed([gone, cube]);
    await open();
    await screen.findByLabelText('Add 2 items');
    elsewhere(gone.id, { decision: 'rejected' });
    const check = holdNext('get', SNAPSHOT);
    await press('Add 2 items');
    await waitFor(() => expect(session().status).toBe('committed'));
    const next = await startNextScan();

    await check.release();

    await said('Added 1 item. 1 title was left out.');
    expectNextScanWhole(next);
  });

  it('stays when Review has been left', async () => {
    seed([row('Alien', 1)]);
    const refresh = holdListRefresh();
    const view = await open();
    await press('Add 1 item');
    await waitFor(() => expect(session().status).toBe('committed'));
    await act(async () => void view.unmount());
    const next = await startNextScan();

    await refresh.release();

    expectNextScanWhole(next);
  });

  it('stays when the tray moved to it before the server answered, and the added rows still go', async () => {
    const alien = row('Alien', 1);
    seed([alien]);
    const commit = holdNext('post', COMMIT);
    await open();
    await press('Add 1 item');
    const next = await startNextScan();

    await commit.release();

    await said('Added 1 item');
    expectNextScanWhole(next);
    expect(useCardsStore.getState().byId[alien.id]).toBeUndefined();
  });

  it('is not said to be nothing while Add is still finishing', async () => {
    seed([row('Alien', 1)]);
    const refresh = holdListRefresh();
    await open();
    await press('Add 1 item');
    await waitFor(() => expect(session().status).toBe('committed'));

    expect(screen.queryByText('Nothing to review.')).toBeNull();
    await refresh.release();
    expect(await screen.findByText('Nothing to review.')).toBeTruthy();
  });

  it('is not started by an Add that could not be sent: the scan stays', async () => {
    const alien = row('Alien', 1);
    seed([alien]);
    send('111');
    server.use(http.post(COMMIT, () => HttpResponse.error(), { once: true }));
    await open();

    await press('Add 1 item');

    await screen.findByText(/Nothing was added, and your picks are still checked\./);
    expect(tray().sessionId).toBe(SESSION);
    expect(tray().lines.map((l) => l.code)).toEqual(['111']);
    expect(useCardsStore.getState().byId[alien.id]).toBeDefined();
  });
});

describe('Undo while the next scan starts', () => {
  const undoPath = /\/api\/v1\/scan-sessions\/([^/]+)\/commit:undo$/;
  const added = async () => {
    const alien = row('Alien', 1);
    seed([alien]);
    await open();
    await press('Add 1 item');
    await said('Added 1 item');
    return alien;
  };

  it('does not replace a scan started while the list refreshes: the undone scan is already back', async () => {
    await added();
    const refresh = holdListRefresh();
    await press('Undo');
    await waitFor(() => expect(session().status).toBe('open'));
    await waitFor(() => expect(tray().sessionId).toBe(SESSION));

    await refresh.release();

    await said('Undone. What you scanned is back in Review.');
    expect(tray().sessionId).toBe(SESSION);
  });

  it('does not replace a scan started before the server answered, or mix the old rows into it', async () => {
    const alien = await added();
    const undo = holdNext('post', undoPath);
    await press('Undo');
    const next = await startNextScan();

    await undo.release();

    await waitFor(() => expect(session().status).toBe('open'));
    expectNextScanWhole(next);
    expect(useCardsStore.getState().byId[alien.id]).toBeUndefined();
    expect(screen.queryByText(/back in Review/)).toBeNull();
    expect(screen.queryByLabelText('Undo')).toBeNull();
  });
});

describe('what Add says when it is not sure', () => {
  const seedTwo = () => {
    const [gone, cube] = [kept('Brazil', 2), row('Cube', 3)];
    seed([gone, cube]);
    return gone;
  };
  const addTwoWithOneGone = async () => {
    const gone = seedTwo();
    await open();
    await screen.findByLabelText('Add 2 items');
    elsewhere(gone.id, { decision: 'rejected' });
  };

  it('says nothing about titles left out when the check fails', async () => {
    await addTwoWithOneGone();
    server.use(http.get(SNAPSHOT, () => new HttpResponse(null, { status: 500 }), { once: true }));

    await press('Add 2 items');

    await said('Added 1 item');
    expect(screen.queryByText(/left out/)).toBeNull();
  });

  it(
    'stops waiting for the check after about 3 seconds',
    async () => {
      await addTwoWithOneGone();
      const check = holdNext('get', SNAPSHOT);

      await press('Add 2 items');

      await said('Added 1 item', 5_000);
      expect(screen.queryByText(/left out/)).toBeNull();
      await check.release();
    },
    12_000,
  );

  it('says nothing about titles left out when the check shows no created item at all', async () => {
    await addTwoWithOneGone();
    server.use(http.get(SNAPSHOT, () => HttpResponse.json({ id: SESSION, status: 'open', candidates: session().candidates.map((c) => ({ ...c, createdItemId: null })) }), { once: true }));

    await press('Add 2 items');

    await said('Added 1 item');
    expect(screen.queryByText(/left out/)).toBeNull();
  });

  it('counts a title of several copies once', async () => {
    const gone = kept('Brazil', 2, { copies: 3 });
    seed([gone, row('Cube', 3, { copies: 2 })]);
    await open();
    await screen.findByLabelText('Add 2 items');
    elsewhere(gone.id, { decision: 'rejected' });

    await press('Add 2 items');

    await said('Added 2 items. 1 title was left out.');
  });

  it('counts a row ticked before the server skipped it, when it did not go in', async () => {
    const [ticked, other] = [row('Alien', 1), row('Jaws', 2)];
    seed([ticked, other]);
    await open();
    await press('2 items ready. Show them');
    await press('Add Alien'); // untick and tick again: the tick is the person's own
    await press('Add Alien');
    elsewhere(ticked.id, { decision: 'rejected', skipReason: 'server_did_not_see' });
    await act(async () => void useCardsStore.getState().skip([{ ...onServer(ticked.id) }]));
    // The server takes the accept and still does not add it.
    server.use(http.patch(PATCH, () => HttpResponse.json({ ...onServer(ticked.id), decision: 'accepted' }), { once: true }));

    await press('Add 2 items');

    await said('Added 1 item. 1 title was left out.');
  });

  it('says only that nothing was added when the reload fails too', async () => {
    const alien = kept('Alien', 1);
    seed([alien]);
    await open();
    await screen.findByLabelText('Add 1 item');
    server.use(
      http.post(COMMIT, () => HttpResponse.json({ created: 0, skipped: 1, itemIds: [] }), { once: true }),
      http.get(SNAPSHOT, () => new HttpResponse(null, { status: 500 }), { once: true }),
    );

    await press('Add 1 item');

    await said('Nothing was added.');
    expect(screen.queryByText(/still checked/)).toBeNull();
  });
});
