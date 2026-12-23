// Add waits: for the server, for the library list, and for a check of what was left out. The person does not have to wait with it,
// so whatever Add and Undo do after a wait touches only the scan that was added (#962), and Review says only what it knows.
import { act, fireEvent, renderHook, screen, waitFor } from '@testing-library/react-native';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { HttpResponse, http } from 'msw';
import { createElement, type ReactNode } from 'react';
import { useWindowDimensions } from 'react-native';
import type { CandidateDto } from '@/api/generated/models';
import * as items from '@/features/item/useItem';
import { useCardsStore } from '@/features/scan/cards/cardsStore';
import { mergeSnapshotIntoCards } from '@/features/scan/session/sessionApi';
import { createPipelineStore, setPipelineStore } from '@/features/scan/pipeline/pipelineStore';
import { createDiscardOutbox, setDiscardOutbox } from '@/features/scan/session/discards';
import { createSessionCountersStore, setSessionCountersStore } from '@/features/scan/session/sessionCounters';
import { setSessionContextStorage } from '@/features/scan/session/sessionContext';
import { clearTrayData, getTrayStore, setTrayStorage, setTrayStore } from '@/features/scan/tray/storage';
import { createTrayStore, MemoryKeyValueStore } from '@/features/scan/tray/trayStore';
import { MOCK_LIBRARY_ID, mockAccount } from '@/mocks/data';
import { resetItems } from '@/mocks/items';
import { scanMock } from '@/mocks/scan';
import { reviewMock } from '@/mocks/scan-review';
import { server } from '@/mocks/server';
import { useLibraryStore } from '@/state/library';
import { renderWithProviders } from '@/test/render';
import * as provisionals from './provisionals';
import { createProvisionalOutbox, setProvisionalOutbox } from './provisionals';
import { ReviewList } from './ReviewList';
import { ReviewRoute } from './ReviewRoute';
import { useReview } from './useReview';
import { candidate, release } from './testData';
import { createWalkStore, setWalkStore } from './walkStore';

jest.mock('react-native/Libraries/Utilities/useWindowDimensions', () => ({
  __esModule: true,
  default: jest.fn(),
}));
const windowSize = useWindowDimensions as unknown as jest.Mock;
const width = (w: number) => windowSize.mockReturnValue({ width: w, height: 1334, scale: 2, fontScale: 1 });
const BACK_LATER = "Taken out of your library. This scan comes back after the one you're on.";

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

let trayDisk: MemoryKeyValueStore;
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
  width(750);
  scanMock.reset();
  reviewMock.reset();
  resetItems();
  useCardsStore.getState().reset();
  setSessionContextStorage(new MemoryKeyValueStore());
  setProvisionalOutbox(createProvisionalOutbox({ storage: new MemoryKeyValueStore() }));
  setDiscardOutbox(createDiscardOutbox({ storage: new MemoryKeyValueStore() }));
  trayDisk = new MemoryKeyValueStore();
  setTrayStore(createTrayStore({ storage: trayDisk }));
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
    await said(BACK_LATER);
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

const nextRow = () => row('Next', 9);
const mockNext = (rows: CandidateDto[]) =>
  scanMock.sessions.set(NEXT, { id: NEXT, libraryId: MOCK_LIBRARY_ID, seq: 100, candidates: rows, answers: new Map(), status: 'open', provisionals: [] });
const undoPath = /\/api\/v1\/scan-sessions\/([^/]+)\/commit:undo$/;
const cardIds = () => Object.keys(useCardsStore.getState().byId);
const pause = (ms = 100) => act(async () => void (await new Promise((resolve) => setTimeout(resolve, ms))));
/** A load of the added scan, asked before Add and answered when let go. */
const staleSnapshot = () => {
  const g = gate();
  server.use(
    http.get(
      SNAPSHOT,
      async () => {
        const body = structuredClone({ id: SESSION, status: 'open', channel: 'home', candidates: session().candidates });
        await g.held;
        return HttpResponse.json(body);
      },
      { once: true },
    ),
  );
  return g;
};

describe('an answer for the added scan that lands late', () => {
  it.each(['undecided', 'accepted'] as const)('does not bring back an %s row from a load asked before Add', async (decision) => {
    const alien = row('Alien', 1, { decision });
    seed([alien]);
    useCardsStore.getState().merge([alien]);
    const load = staleSnapshot();
    await open();
    await press('Add 1 item');
    await said('Added 1 item');

    await load.release();

    expect(cardIds()).toEqual([]);
  });

  it('does not bring back a row from a slow decision on it', async () => {
    width(390);
    const [a, b] = [1, 2].map((n) => candidate({ resolution: 'ambiguous', release: null, alternatives: [release(n, `T${n}`), release(n + 20, `U${n}`)] as never }));
    seed([a!, b!]);
    const refresh = holdListRefresh();
    await renderWithProviders(<ReviewRoute />);
    const answer = async () => {
      await press((await screen.findByLabelText(/^Add to collection: /)).props.accessibilityLabel);
      await pause(700);
    };
    await answer();
    const slow = gate();
    server.use(
      http.patch(
        PATCH,
        async ({ params }) => {
          const late = { ...onServer(String(params.cid)), resolution: 'matched', decision: 'accepted', release: release(2, 'T2'), changeSeq: ++session().seq };
          await slow.held;
          return HttpResponse.json(late as never);
        },
        { once: true },
      ),
    );
    await answer();
    await press('Add 2 items');
    await waitFor(() => expect(session().status).toBe('committed'));

    await slow.release();
    await refresh.release();

    await said('Added 2 items');
    expect(cardIds()).toEqual([]);
  });

  it('is taken again once Undo has reopened the scan', async () => {
    const alien = row('Alien', 1);
    seed([alien]);
    await open();
    await press('Add 1 item');
    await said('Added 1 item');

    await press('Undo');

    await said('Undone. What you scanned is back in Review.');
    await waitFor(() => expect(cardIds()).toEqual([alien.id]));
  });
});

describe('a scan undone while another is on the phone', () => {
  /** Add, Undo, and the next scan starts before the server answers the Undo. */
  const undoUnderTheNextScan = async () => {
    const alien = row('Alien', 1);
    seed([alien]);
    const view = await renderWithProviders(<ReviewRoute />);
    await press('Add 1 item');
    await said('Added 1 item');
    const undo = holdNext('post', undoPath);
    await press('Undo');
    mockNext([nextRow()]);
    await act(async () => void tray().setSessionId(NEXT));
    await undo.release();
    await said(BACK_LATER);
    return { alien, view };
  };

  it('comes back after the current scan is added', async () => {
    const { alien } = await undoUnderTheNextScan();
    expect(tray().sessionId).toBe(NEXT);

    await press('Add 1 item');

    await waitFor(() => expect(tray().sessionId).toBe(SESSION));
    await waitFor(() => expect(cardIds()).toEqual([alien.id]));
    await press('Add 1 item');
    await waitFor(() => expect(session().status).toBe('committed'));
  });

  it('comes back after a restart, once the current scan is discarded', async () => {
    const { view } = await undoUnderTheNextScan();
    await act(async () => void view.unmount());
    setTrayStore(createTrayStore({ storage: trayDisk }));
    expect(tray().sessionId).toBe(NEXT);

    tray().clear();

    expect(tray().sessionId).toBe(SESSION);
  });

  it.each(['gone', 'committed'] as const)('is dropped quietly when the server says it is %s', async (what) => {
    await undoUnderTheNextScan();
    if (what === 'gone') scanMock.sessions.delete(SESSION);
    else session().status = 'committed';

    await press('Add 1 item');
    await pause(300);

    expect(tray().sessionId).toBeNull();
    expect(cardIds()).toEqual([]);
    expect(screen.queryByText(/What you scanned is still saved/)).toBeNull();
  });

  it('lets the scan added after it be undone too, and returns them in order', async () => {
    await undoUnderTheNextScan();
    await press('Add 1 item');
    await waitFor(() => expect(tray().sessionId).toBe(SESSION));
    await screen.findByLabelText('Undo');

    await press('Undo');

    await said(BACK_LATER);
    expect(scanMock.sessions.get(NEXT)!.status).toBe('open');
    expect(tray().sessionId).toBe(SESSION);
    await press('Add 1 item');
    await waitFor(() => expect(tray().sessionId).toBe(NEXT));
  });
});

describe('an Undo whose load fails afterwards', () => {
  it('is not a failed Undo', async () => {
    seed([row('Alien', 1)]);
    await open();
    await press('Add 1 item');
    await said('Added 1 item');
    server.use(http.get(SNAPSHOT, () => new HttpResponse(null, { status: 500 })));

    await press('Undo');

    await said('Undone. What you scanned is back in Review.');
    expect(tray().sessionId).toBe(SESSION);
    expect(screen.queryByText(/still in your library/)).toBeNull();
  });
});

describe('the choices for a scan', () => {
  it('are cleared by Add, and by Undo', async () => {
    seed([row('Alien', 1)]);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const wrapper = ({ children }: { children: ReactNode }) => createElement(QueryClientProvider, { client }, children);
    const { result } = await renderHook(() => useReview({ libraryId: MOCK_LIBRARY_ID, sessionId: SESSION }), { wrapper });
    await waitFor(() => expect(result.current.count).toBe(1));

    await act(async () => void result.current.setStatus('wishlist'));
    await act(async () => void (await result.current.commit()));
    expect(result.current.draft.status).toBe('owned');

    await act(async () => void result.current.setStatus('wishlist'));
    await act(async () => void (await result.current.undo()));

    expect(result.current.draft.status).toBe('owned');
  });
});

describe('the tray moved on while Add was getting ready', () => {
  it('keeps the next scan’s cards, and every trace of the added rows goes', async () => {
    const [alien, hidden] = [row('Alien', 1), row('Brazil', 2, { decision: 'rejected', skipReason: 'server_did_not_see' })];
    const waiting = row('Cube', 3, { localId: 'photo-item' });
    seed([alien, hidden]);
    useCardsStore.getState().merge([alien]);
    useCardsStore.getState().skip([hidden], { needCard: false });
    useCardsStore.getState().hold('snap', ['photo-item']);
    useCardsStore.getState().merge([waiting]);
    const owed = gate();
    await open();
    await screen.findByLabelText('Add 1 item');
    jest.spyOn(provisionals, 'flushProvisionalOutbox').mockImplementationOnce(async () => {
      await owed.held;
      return 0;
    });
    await press('Add 1 item');
    const next = await startNextScan();

    await owed.release();

    await said('Added 1 item');
    expectNextScanWhole(next);
    expect(cardIds()).toEqual([next.id]);
    expect(useCardsStore.getState().skipped).toEqual({});
    expect(useCardsStore.getState().holding).toEqual({});
  });
});

describe.each([
  ['the list', 750],
  ['the walk', 390],
])('while Add finishes, %s', (_name, w) => {
  it('says it is loading, not that there is nothing', async () => {
    width(w);
    seed([row('Alien', 1)]);
    const refresh = holdListRefresh();
    await renderWithProviders(<ReviewRoute />);
    await press('Add 1 item');
    await waitFor(() => expect(session().status).toBe('committed'));

    await screen.findByText('Loading…');
    expect(screen.queryByText('Nothing to review.')).toBeNull();

    await refresh.release();
    expect(await screen.findByText('Nothing to review.')).toBeTruthy();
    expect(screen.queryByText('Loading…')).toBeNull();
  });
});

describe('a remembered scan and other libraries', () => {
  const OTHER = 'bbbbbbbb-0000-4000-8000-000000000000';
  const trayOf = (libraryId: string) => getTrayStore(libraryId).getState();
  beforeEach(() => {
    setTrayStore(undefined);
    setTrayStorage(new MemoryKeyValueStore());
    // Both are the person's own: a saved library that is not is one the app does not show (#964).
    mockAccount.libraries.push({ ...mockAccount.libraries[0]!, id: OTHER, name: 'Other' });
  });
  afterEach(() => {
    setTrayStorage(undefined);
    mockAccount.libraries = mockAccount.libraries.filter((l) => l.id !== OTHER);
  });

  it('stays with its own library, and goes at sign-out', () => {
    trayOf(MOCK_LIBRARY_ID).setSessionId(NEXT);
    trayOf(MOCK_LIBRARY_ID).comeBackLater(SESSION);

    trayOf(OTHER).closeSession();
    expect(trayOf(OTHER).sessionId).toBeNull();

    clearTrayData();
    trayOf(MOCK_LIBRARY_ID).closeSession();
    expect(trayOf(MOCK_LIBRARY_ID).sessionId).toBeNull();
  });

  it('keeps its cards when the person switches to it while Add waits', async () => {
    seed([row('Alien', 1)]);
    trayOf(MOCK_LIBRARY_ID).setSessionId(SESSION);
    trayOf(OTHER).setSessionId(NEXT);
    useLibraryStore.getState().setActiveLibraryId(MOCK_LIBRARY_ID);
    const theirs = row('Theirs', 9);
    const commit = holdNext('post', COMMIT);
    await open();
    await press('Add 1 item');
    await act(async () => {
      useLibraryStore.getState().setActiveLibraryId(OTHER);
      mergeSnapshotIntoCards([theirs], NEXT);
    });

    await commit.release();

    await said('Added 1 item');
    expect(Object.keys(useCardsStore.getState().byId)).toEqual([theirs.id]);
    expect(trayOf(OTHER).sessionId).toBe(NEXT);
    expect(trayOf(MOCK_LIBRARY_ID).sessionId).toBeNull();
    useLibraryStore.getState().setActiveLibraryId(null);
  });

  it('is undone into its own library’s tray when the person has switched library', async () => {
    seed([row('Alien', 1)]);
    trayOf(MOCK_LIBRARY_ID).setSessionId(SESSION);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const wrapper = ({ children }: { children: ReactNode }) => createElement(QueryClientProvider, { client }, children);
    const { result, rerender } = await renderHook(
      ({ libraryId, sessionId }: { libraryId: string; sessionId: string | null }) => useReview({ libraryId, sessionId }),
      { wrapper, initialProps: { libraryId: MOCK_LIBRARY_ID, sessionId: SESSION as string | null } },
    );
    await waitFor(() => expect(result.current.count).toBe(1));
    await act(async () => void (await result.current.commit()));

    await rerender({ libraryId: OTHER, sessionId: null });
    await act(async () => void (await result.current.undo()));

    expect(trayOf(OTHER).sessionId).toBeNull();
    expect(trayOf(MOCK_LIBRARY_ID).sessionId).toBe(SESSION);
  });
});

describe('a scan that never left the tray', () => {
  it('is not let go of when its load answers 404', async () => {
    seed([row('Alien', 1)]);
    server.use(http.get(SNAPSHOT, () => new HttpResponse(null, { status: 404 })));

    await open();

    await screen.findByText(/What you scanned is still saved\./);
    expect(tray().sessionId).toBe(SESSION);
  });

  // #964 changed this: a scan the phone still holds that the server has finished is let go of, or the scanner is stuck with it.
  it('is let go of when the server says it is finished', async () => {
    seed([row('Alien', 1)]);
    session().status = 'committed';

    await open();

    await waitFor(() => expect(tray().sessionId).toBeNull());
    expect(Object.keys(useCardsStore.getState().byId)).toEqual([]);
  });
});
