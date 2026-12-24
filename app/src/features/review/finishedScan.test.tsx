// The server says a scan is finished (added or discarded) and the phone did not know: it was closed before Add's answer came (#964).
// The phone lets go of that scan and goes on with a new one. A scan that is really open is never let go of, nothing is sent or
// added twice, and a retried Add still gets its first answer.
import { act, fireEvent, renderHook, screen, waitFor } from '@testing-library/react-native';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { HttpResponse, http } from 'msw';
import { createElement, type ReactNode } from 'react';
import { useWindowDimensions } from 'react-native';
import type { CandidateDto } from '@/api/generated/models';
import { useCardsStore } from '@/features/scan/cards/cardsStore';
import { useScanSession } from '@/features/scan/session/useScanSession';
import { useCloseScanner } from '@/features/scan/close/useCloseScanner';
import { uploadCover, setCropReader } from '@/features/scan/detail/coverPhoto';
import { createPipelineStore, setPipelineStore } from '@/features/scan/pipeline/pipelineStore';
import { restPipelineApi } from '@/features/scan/pipeline/pipelineApi';
import { SnapPipeline, type PipelineDeps } from '@/features/scan/pipeline/SnapPipeline';
import { makeKit, PHOTO, readItem, readingOf, resetKit } from '@/features/scan/pipeline/testKit';
import { holdScan } from '@/features/scan/session/finished';
import { createDiscardOutbox, flushDiscardOutbox, getDiscardOutbox, setDiscardOutbox } from '@/features/scan/session/discards';
import { acceptCandidate, flushDeps } from '@/features/scan/session/sessionApi';
import { shownLibraryId, useShownLibrary } from '@/features/scan/session/shownLibrary';
import { createSessionCountersStore, setSessionCountersStore } from '@/features/scan/session/sessionCounters';
import { setSessionContextStorage } from '@/features/scan/session/sessionContext';
import { clearTrayData, getTrayStore, setTrayStorage, setTrayStore } from '@/features/scan/tray/storage';
import { createTrayStore, flushTray, MemoryKeyValueStore } from '@/features/scan/tray/trayStore';
import { MOCK_LIBRARY_ID, mockAccount } from '@/mocks/data';
import { resetItems } from '@/mocks/items';
import { identifyMock } from '@/mocks/identify';
import { candidateNotFound, conflict, scanMock } from '@/mocks/scan';
import { reviewMock } from '@/mocks/scan-review';
import { server } from '@/mocks/server';
import { useLibraryStore } from '@/state/library';
import { renderWithProviders } from '@/test/render';
import { loadIntoCards, patchCandidate } from './api';
import { createProvisionalOutbox, setProvisionalOutbox } from './provisionals';
import { ReviewList } from './ReviewList';
import { candidate, release } from './testData';
import { useReview } from './useReview';
import { createWalkStore, setWalkStore } from './walkStore';

jest.mock('react-native/Libraries/Utilities/useWindowDimensions', () => ({
  __esModule: true,
  default: jest.fn(),
}));

const SESSION = 'a0000000-0000-4000-8000-000000000001';
const COMMIT = '*/api/v1/scan-sessions/:id/commit';
const BARCODES = '*/api/v1/scan-sessions/:id/barcodes';

const session = () => scanMock.sessions.get(SESSION)!;
const seed = (rows: CandidateDto[], status: 'open' | 'committed' | 'abandoned' = 'open') =>
  scanMock.sessions.set(SESSION, { id: SESSION, libraryId: MOCK_LIBRARY_ID, seq: 100, candidates: rows, answers: new Map(), status, provisionals: [] });
const row = (title: string, n: number, extra: Partial<CandidateDto> = {}) => candidate({ release: release(n, title, { format: 'paperback' }), ...extra });

const tray = () => getTrayStore(MOCK_LIBRARY_ID).getState();
const flush = () => act(async () => void (await flushTray(getTrayStore(MOCK_LIBRARY_ID), flushDeps(MOCK_LIBRARY_ID))));
/** A code the phone sent and the server confirmed, before. */
const sent = (code: string) => {
  tray().scan({ value: code, symbology: 'ean-13' });
  tray().plan();
  for (const batch of [...tray().outbox]) tray().confirm(batch.key);
};
const codesOn = (id: string) => scanMock.sessions.get(id)!.candidates.map((c) => c.rawCode);
const sendsOf = (code: string) => scanMock.barcodeRequests.filter((r) => r.codes.includes(code));
const cards = () => Object.keys(useCardsStore.getState().byId);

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
const open = () => renderWithProviders(<ReviewList libraryId={MOCK_LIBRARY_ID} sessionId={SESSION} onOpenResult={jest.fn()} />);
const renderReview = (sessionId: string) => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const wrapper = ({ children }: { children: ReactNode }) => createElement(QueryClientProvider, { client }, children);
  return renderHook(() => useReview({ libraryId: MOCK_LIBRARY_ID, sessionId }), { wrapper });
};
const press = async (label: string) => {
  const target = await screen.findByLabelText(label);
  await act(async () => void fireEvent.press(target));
};

beforeEach(() => {
  (useWindowDimensions as unknown as jest.Mock).mockReturnValue({ width: 750, height: 1334, scale: 2, fontScale: 1 });
  scanMock.reset();
  identifyMock.reset();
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
  resetKit();
  jest.restoreAllMocks();
  setCropReader();
  setSessionContextStorage(undefined);
  setProvisionalOutbox(undefined);
  setDiscardOutbox(undefined);
  setTrayStore(undefined);
  setPipelineStore(undefined);
  setSessionCountersStore(undefined);
  setWalkStore(undefined);
  useLibraryStore.getState().setActiveLibraryId(null);
});

describe('a code for a scan the server has finished', () => {
  it.each(['committed', 'abandoned'] as const)('goes to a new scan, once, when the old one was %s', async (status) => {
    const alien = row('Alien', 1);
    seed([alien], status);
    sent('111');
    useCardsStore.getState().merge([alien]);
    tray().scan({ value: '999', symbology: 'ean-13' });

    await flush();

    const next = tray().sessionId!;
    expect(next).not.toBe(SESSION);
    expect(codesOn(next)).toEqual(['999']);
    expect(sendsOf('999').map((r) => r.sessionId)).toEqual([SESSION, next]);
    expect(sendsOf('111')).toEqual([]);
    expect(tray().lines.map((l) => [l.code, l.copies, l.sentCopies])).toEqual([['999', 1, 1]]);
    expect(tray().problem).toBeNull();
    expect(cards()).not.toContain(alien.id);
  });

  it('is kept for its scan when the server says that one is open', async () => {
    seed([row('Alien', 1)]);
    server.use(http.post(BARCODES, () => conflict('scan.session_closed', 'Finished.')));
    sent('111');
    tray().scan({ value: '999', symbology: 'ean-13' });

    await flush();

    expect(tray().sessionId).toBe(SESSION);
    expect(tray().lines.map((l) => l.code)).toEqual(['111', '999']);
    expect(tray().outbox).toHaveLength(1);
  });

  it('keeps its scan on any other 409', async () => {
    seed([row('Alien', 1)], 'committed');
    server.use(http.post(BARCODES, () => conflict('idempotency.key_reused', 'That key was used.')));
    tray().scan({ value: '999', symbology: 'ean-13' });

    await flush();

    expect(tray().sessionId).toBe(SESSION);
  });
});

describe('a decision, a photo or Discard on a finished scan', () => {
  it.each([
    ['a decision in Review', (c: CandidateDto) => patchCandidate(SESSION, c.id, { decision: 'rejected' })],
    ['an Add on a card', (c: CandidateDto) => acceptCandidate(SESSION, c)],
  ])('%s lets go of it', async (_name, decide) => {
    const alien = row('Alien', 1);
    seed([alien], 'committed');
    useCardsStore.getState().merge([alien]);

    await act(async () => void (await decide(alien).catch(() => undefined)));

    expect(tray().sessionId).toBeNull();
    expect(cards()).toEqual([]);
  });

  it('a queued discard lets go of it', async () => {
    const alien = row('Alien', 1);
    seed([alien], 'committed');
    getDiscardOutbox().enqueue({ libraryId: MOCK_LIBRARY_ID, sessionId: SESSION, candidateId: alien.id });

    await act(async () => void (await flushDiscardOutbox({ libraryId: MOCK_LIBRARY_ID })));

    expect(tray().sessionId).toBeNull();
  });

  it('"Use my photo" lets go of it', async () => {
    const alien = row('Alien', 1);
    seed([alien], 'committed');
    setCropReader(async () => new Blob(['x'], { type: 'image/jpeg' }));

    await act(async () => void (await uploadCover({ canEdit: true, sessionId: SESSION, candidateId: alien.id, cropUri: 'file:///c.jpg' })));

    expect(tray().sessionId).toBeNull();
  });

  it.each(['committed', 'abandoned'] as const)('Discard on a scan that was %s is done, not refused', async (status) => {
    seed([row('Alien', 1)], status);
    sent('111');
    const left = jest.fn();
    const { result } = await renderHook(() => useCloseScanner({ store: getTrayStore(MOCK_LIBRARY_ID), libraryId: MOCK_LIBRARY_ID, onLeave: left, onReview: jest.fn() }));

    await act(async () => result.current.request());
    await act(async () => result.current.choose('discard'));

    await waitFor(() => expect(left).toHaveBeenCalled());
    expect(tray().sessionId).toBeNull();
    expect(tray().lines).toEqual([]);
  });
});

describe('Add whose answer was lost', () => {
  const lose = () => (reviewMock.loseNextCommitAnswer = true);

  it('is replayed with the same key although a code was waiting', async () => {
    seed([row('Alien', 1)]);
    lose();
    await open();
    await press('Add 1 item');
    await screen.findByText(/Couldn't confirm the add\./);
    tray().scan({ value: '999', symbology: 'ean-13' });
    await flush();
    expect(tray().sessionId).toBe(SESSION);

    await press('Add 1 item');

    await screen.findByText('Added 1 item');
    expect(reviewMock.commits[1]!.key).toBe(reviewMock.commits[0]!.key);
    expect(reviewMock.made.get(SESSION)).toHaveLength(1);
    await flush();
    expect(codesOn(tray().sessionId!)).toEqual(['999']);
  });

  it('is replayed although a staged pick is sent again first', async () => {
    const pick = candidate({
      resolution: 'ambiguous',
      decision: 'undecided',
      release: null,
      alternatives: [release(2, 'Dune A', { format: 'paperback' }), release(3, 'Dune B', { format: 'hardcover' })] as never,
    });
    seed([row('Alien', 1), pick]);
    lose();
    const { result } = await renderReview(SESSION);
    await waitFor(() => expect(result.current.count).toBe(1));
    await act(async () => result.current.select(pick, (pick.alternatives as unknown as ReturnType<typeof release>[])[1]!));
    await act(async () => void (await result.current.commit()));
    expect(result.current.commitError).toContain("Couldn't confirm the add.");

    await act(async () => void (await result.current.commit()));

    expect(result.current.toast?.message).toBe('Added 2 items');
    expect(new Set(reviewMock.commits.map((c) => c.key)).size).toBe(1);
    expect(reviewMock.made.get(SESSION)).toHaveLength(2);
  });

  it('keeps the scan while Add is still on its way', async () => {
    seed([row('Alien', 1)]);
    const answer = gate();
    server.use(
      http.post(
        COMMIT,
        async () => {
          session().status = 'committed';
          await answer.held;
          return HttpResponse.json({ created: 1, skipped: 0, itemIds: ['x'] });
        },
        { once: true },
      ),
    );
    await open();
    await press('Add 1 item');
    tray().scan({ value: '999', symbology: 'ean-13' });
    await flush();
    expect(tray().sessionId).toBe(SESSION);

    await answer.release();

    await screen.findByText('Added 1 item');
    await flush();
    expect(codesOn(tray().sessionId!)).toEqual(['999']);
    expect(sendsOf('999')).toHaveLength(2);
  });
});

describe('a scan that was added, found when the app starts', () => {
  const added = () => [row('Alien', 1, { createdItemId: 'i1', copies: 2 }), row('Jaws', 2, { createdItemId: 'i2' }), row('Cube', 3)];
  const scanner = () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const wrapper = ({ children }: { children: ReactNode }) => createElement(QueryClientProvider, { client }, children);
    const sources: never[] = [];
    return renderHook(() => useScanSession({ libraryId: MOCK_LIBRARY_ID, sources, store: getTrayStore(MOCK_LIBRARY_ID) }), { wrapper });
  };

  it('is let go of when Review opens, which says what was added', async () => {
    seed(added(), 'committed');
    sent('111');

    await open();

    expect(await screen.findByText('Added 3 items')).toBeTruthy();
    expect(screen.queryByText('Undo')).toBeNull();
    expect(tray().sessionId).toBeNull();
    expect(tray().lines).toEqual([]);
    expect(cards()).toEqual([]);
  });

  it('is let go of quietly by Review when it was discarded', async () => {
    seed([row('Alien', 1)], 'abandoned');

    await open();

    await waitFor(() => expect(tray().sessionId).toBeNull());
    expect(screen.queryByText(/Added/)).toBeNull();
    expect(cards()).toEqual([]);
  });

  it('is let go of by the scanner, which says what was added and sends what was waiting', async () => {
    seed(added(), 'committed');
    tray().scan({ value: '999', symbology: 'ean-13' });

    const { result } = await scanner();

    await waitFor(() => expect(result.current.notice).toBe('Added 3 items'));
    await waitFor(() => expect(result.current.sessionId).not.toBeNull());
    await waitFor(() => expect(codesOn(tray().sessionId!)).toEqual(['999']));
    expect(tray().sessionId).not.toBe(SESSION);
  });

  it('says nothing for a scan that came back to the tray', async () => {
    seed(added(), 'committed');
    tray().setSessionId(null);
    tray().comeBackLater(SESSION);
    tray().clear();

    const { result } = await scanner();

    await waitFor(() => expect(tray().sessionId).toBeNull());
    expect(result.current.notice).toBeNull();
  });

  it('leaves an open scan on the scanner', async () => {
    seed([row('Alien', 1)]);

    const { result } = await scanner();

    await waitFor(() => expect(result.current.cards).toHaveLength(1));
    expect(tray().sessionId).toBe(SESSION);
    expect(result.current.notice).toBeNull();
  });
});

describe('a photo, and a tray that has moved on', () => {
  const OTHER_SCAN = 'a0000000-0000-4000-8000-000000000020';
  const kit = (deps: Partial<PipelineDeps> = {}) => {
    const made = makeKit(deps);
    made.reader.script(readingOf([readItem('Dune')]));
    made.tray.getState().setSessionId(SESSION);
    return made;
  };
  const snap = (made: ReturnType<typeof kit>, deps = made.deps) =>
    act(async () => void (await new SnapPipeline(deps).onSnap({ photo: PHOTO, trigger: 'shutter', shotKind: 'shelf_segment' })));
  const other = () => scanMock.sessions.set(OTHER_SCAN, { id: OTHER_SCAN, libraryId: MOCK_LIBRARY_ID, seq: 0, candidates: [], answers: new Map(), status: 'open', provisionals: [] });

  it.each(['committed', 'abandoned'] as const)('a photo for a scan that was %s goes to a new one', async (status) => {
    seed([], status);
    const made = kit();

    await snap(made);

    const next = made.tray.getState().sessionId!;
    expect(next).not.toBe(SESSION);
    expect(made.store.getState().snaps.map((x) => x.sessionId)).toEqual([next]);
    expect(made.store.getState().lost).toEqual([]);
    expect(scanMock.sessions.get(next)!.candidates).toHaveLength(1);
    expect(session().candidates).toHaveLength(0);
  });

  it('waits, and is not dropped, while Add is finding out what became of the scan', async () => {
    seed([], 'committed');
    const made = kit();
    const release = holdScan(SESSION);

    await snap(made);

    expect(made.tray.getState().sessionId).toBe(SESSION);
    expect(made.store.getState().snaps.map((x) => x.sent)).toEqual([false]);
    release();
    await act(async () => void (await new SnapPipeline(made.deps).flush()));
    expect(made.tray.getState().sessionId).not.toBe(SESSION);
    expect(made.store.getState().snaps.map((x) => x.sent)).toEqual([true]);
  });

  it('keeps the scan that took the tray while the old one answered 404', async () => {
    other();
    let tray: ReturnType<typeof kit>['tray'] | undefined;
    const made = kit();
    tray = made.tray;
    scanMock.sessions.delete(SESSION);
    server.use(
      http.post(
        '*/api/v1/scan-sessions/:id/identify',
        () => {
          tray!.getState().setSessionId(OTHER_SCAN);
          return new HttpResponse(null, { status: 404 });
        },
        { once: true },
      ),
    );

    await snap(made);

    expect(made.tray.getState().sessionId).toBe(OTHER_SCAN);
    expect(made.store.getState().snaps.map((x) => x.sessionId)).toEqual([OTHER_SCAN]);
  });

  it('does not replace a scan that took the tray while its own was being made', async () => {
    other();
    const made = kit();
    made.tray.getState().setSessionId(null);

    await snap(made, {
      ...made.deps,
      api: {
        ...restPipelineApi,
        createSession: async () => {
          made.tray.getState().setSessionId(OTHER_SCAN);
          return SESSION;
        },
      },
    });

    expect(made.tray.getState().sessionId).toBe(OTHER_SCAN);
  });

  it('keeps the scan that took the tray while Discard was on its way', async () => {
    seed([row('Alien', 1)]);
    sent('111');
    const answer = gate();
    server.use(
      http.delete(
        '*/api/v1/scan-sessions/:id',
        async () => {
          await answer.held;
          return new HttpResponse(null, { status: 204 });
        },
        { once: true },
      ),
    );
    const left = jest.fn();
    const { result } = await renderHook(() => useCloseScanner({ store: getTrayStore(MOCK_LIBRARY_ID), libraryId: MOCK_LIBRARY_ID, onLeave: left, onReview: jest.fn() }));
    await act(async () => result.current.request());
    await act(async () => result.current.choose('discard'));
    const theirs = row('Next', 9);
    await act(async () => {
      tray().setSessionId(OTHER_SCAN);
      sent('999');
      useCardsStore.getState().merge([theirs]);
    });

    await answer.release();

    await waitFor(() => expect(left).toHaveBeenCalled());
    expect(tray().sessionId).toBe(OTHER_SCAN);
    expect(tray().lines.map((l) => l.code)).toContain('999');
    expect(cards()).toContain(theirs.id);
  });
});

describe('the library saved on the phone', () => {
  const OTHER = 'bbbbbbbb-0000-4000-8000-000000000000';
  const OTHER_SCAN = 'a0000000-0000-4000-8000-000000000030';
  const UNDO = /\/api\/v1\/scan-sessions\/([^/]+)\/commit:undo$/;
  const holdUndo = () => {
    const answer = gate();
    server.use(
      http.post(
        UNDO,
        async () => {
          await answer.held;
          return undefined;
        },
        { once: true },
      ),
    );
    return answer;
  };
  const addAlien = async () => {
    seed([row('Alien', 1)]);
    const view = await open();
    await press('Add 1 item');
    await screen.findAllByText('Added 1 item');
    return view;
  };

  it.each([null, 'gone-library'])('a row that arrives between the tap on Add and the answer goes too (saved: %s)', async (saved) => {
    useLibraryStore.getState().setActiveLibraryId(saved);
    seed([row('Alien', 1)]);
    const answer = gate();
    server.use(
      http.post(
        COMMIT,
        async () => {
          await answer.held;
          return undefined;
        },
        { once: true },
      ),
    );
    await open();
    await press('Add 1 item');
    const late = row('Late', 5);
    session().candidates.push(late);
    await act(async () => void useCardsStore.getState().merge([late], { sessionId: SESSION }));

    await answer.release();

    await screen.findAllByText('Added 1 item');
    expect(cards()).toEqual([]);
  });

  it('is forgotten at sign-out', () => {
    useLibraryStore.getState().setActiveLibraryId(MOCK_LIBRARY_ID);

    clearTrayData();

    expect(useLibraryStore.getState().activeLibraryId).toBeNull();
  });

  describe('and Undo', () => {
    beforeEach(() => {
      setTrayStore(undefined);
      setTrayStorage(new MemoryKeyValueStore());
      tray().setSessionId(SESSION);
      mockAccount.libraries.push({ ...mockAccount.libraries[0]!, id: OTHER, name: 'Other' });
    });
    afterEach(() => {
      setTrayStorage(undefined);
      mockAccount.libraries = mockAccount.libraries.filter((l) => l.id !== OTHER);
    });

    it("puts no rows among the other library's cards after a switch", async () => {
      useLibraryStore.getState().setActiveLibraryId(MOCK_LIBRARY_ID);
      const theirs = row('Theirs', 9);
      scanMock.sessions.set(OTHER_SCAN, { id: OTHER_SCAN, libraryId: OTHER, seq: 100, candidates: [theirs], answers: new Map(), status: 'open', provisionals: [] });
      getTrayStore(OTHER).getState().setSessionId(OTHER_SCAN);
      await addAlien();
      const answer = holdUndo();
      await press('Undo');
      await act(async () => useLibraryStore.getState().setActiveLibraryId(OTHER));
      await act(async () => void (await loadIntoCards(OTHER_SCAN)));

      await answer.release();

      await screen.findByText('Undone. What you scanned is back in Review.');
      expect(tray().sessionId).toBe(SESSION);
      expect(cards()).toEqual([theirs.id]);
    });

    it('writes nothing once the person has signed out', async () => {
      const disk = new MemoryKeyValueStore();
      setTrayStorage(disk);
      tray().setSessionId(SESSION);
      const view = await addAlien();
      const answer = holdUndo();
      await press('Undo');
      await act(async () => void view.unmount());
      clearTrayData();
      useCardsStore.getState().reset();

      await answer.release();

      expect(disk.getString(`scan-tray-v1:${MOCK_LIBRARY_ID}`)).toBeUndefined();
      expect(cards()).toEqual([]);
    });
  });
});

describe('Undo whose answer was lost, with a new scan since', () => {
  const NEXT_SCAN = 'a0000000-0000-4000-8000-000000000040';
  const UNDO = /\/api\/v1\/scan-sessions\/([^/]+)\/commit:undo$/;
  const BACK_LATER = "Taken out of your library. This scan comes back after the one you're on.";
  /** The next Undo is done on the server, and its answer is lost on the way, when `release` is called. */
  const loseUndo = (undone = true) => {
    const answer = gate();
    server.use(
      http.post(
        UNDO,
        async ({ request }) => {
          if (undone) {
            session().status = 'open';
            reviewMock.undoReplays.set(`${SESSION}:${request.headers.get('Idempotency-Key')}`, { removed: 1 });
          }
          reviewMock.undos.push({ sessionId: SESSION, key: request.headers.get('Idempotency-Key') });
          await answer.held;
          return HttpResponse.error();
        },
        { once: true },
      ),
    );
    return answer;
  };
  const addAlien = async () => {
    seed([row('Alien', 1)]);
    await open();
    await press('Add 1 item');
    await screen.findAllByText('Added 1 item');
  };
  const startNextScan = () =>
    act(async () => {
      scanMock.sessions.set(NEXT_SCAN, { id: NEXT_SCAN, libraryId: MOCK_LIBRARY_ID, seq: 0, candidates: [], answers: new Map(), status: 'open', provisionals: [] });
      tray().setSessionId(NEXT_SCAN);
      sent('999');
    });

  it('is sent again with the same key, and the undone scan comes back after the new one', async () => {
    await addAlien();
    const answer = loseUndo();
    await press('Undo');
    await startNextScan();
    await answer.release();

    await press('Undo');

    await screen.findByText(BACK_LATER);
    expect(screen.queryByText(/stay in your library/)).toBeNull();
    expect(reviewMock.undos).toHaveLength(2);
    expect(reviewMock.undos[1]!.key).toBe(reviewMock.undos[0]!.key);
    expect(tray().sessionId).toBe(NEXT_SCAN);
    await act(async () => tray().closeSession());
    expect(tray().sessionId).toBe(SESSION);
  });

  it('remembers the undone scan although Undo is not tapped again', async () => {
    await addAlien();
    const answer = loseUndo();
    await press('Undo');
    await answer.release();
    await startNextScan();

    await act(async () => tray().closeSession());

    expect(tray().sessionId).toBe(SESSION);
  });

  it('is not remembered twice once a second Undo brings the scan straight back', async () => {
    await addAlien();
    const answer = loseUndo();
    await press('Undo');
    await answer.release();

    await press('Undo');

    await screen.findByText('Undone. What you scanned is back in Review.');
    expect(tray().sessionId).toBe(SESSION);
    await act(async () => tray().closeSession());
    expect(tray().sessionId).toBeNull();
  });

  it('forgets the scan when the second Undo is refused: it was never undone', async () => {
    await addAlien();
    const answer = loseUndo(false);
    await press('Undo');
    await startNextScan();
    await answer.release();
    reviewMock.failNextUndo = 409;

    await press('Undo');

    await screen.findByText(/Couldn't undo\./);
    await act(async () => tray().closeSession());
    expect(tray().sessionId).toBeNull();
  });
});

const NEXT = 'a0000000-0000-4000-8000-000000000050';
const SNAPSHOT = '*/api/v1/scan-sessions/:id';
const made = () => [...scanMock.sessions.keys()].filter((id) => id !== SESSION && id !== NEXT);
const startNext = () => scanMock.sessions.set(NEXT, { id: NEXT, libraryId: MOCK_LIBRARY_ID, seq: 0, candidates: [], answers: new Map(), status: 'open', provisionals: [] });
const mountScanner = (tuning?: { resendMs: number }) => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const wrapper = ({ children }: { children: ReactNode }) => createElement(QueryClientProvider, { client }, children);
  const sources: never[] = [];
  return renderHook(() => useScanSession({ libraryId: MOCK_LIBRARY_ID, sources, store: getTrayStore(MOCK_LIBRARY_ID), ...(tuning ? { tuning } : {}) }), { wrapper });
};
/** The next snapshot says what the scan was when it was asked, and arrives only when released. */
const slowSnapshot = () => {
  const answer = gate();
  server.use(
    http.get(
      SNAPSHOT,
      async () => {
        const body = { id: SESSION, status: session().status, candidates: session().candidates.map((c) => ({ ...c })), channel: 'home' };
        await answer.held;
        return HttpResponse.json(body);
      },
      { once: true },
    ),
  );
  return answer;
};
/** Undo, as the server and the tray see it. */
const undone = () =>
  act(async () => {
    session().status = 'open';
    tray().takeBack(SESSION);
  });
const pause = (ms = 100) => act(async () => void (await new Promise((resolve) => setTimeout(resolve, ms))));

describe('a Snap cover photo and a finished scan', () => {
  const IDENTIFY = '*/api/v1/scan-sessions/:id/identify';
  const CANNOT_SEND = "Couldn't look up a picture, so nothing was added from it. Take it again.";
  const kit = () => {
    const k = makeKit();
    k.reader.script(readingOf([readItem('Dune')]));
    k.tray.getState().setSessionId(SESSION);
    return k;
  };
  const snapCover = (k: ReturnType<typeof kit>, candidateId: string) =>
    act(async () => void (await new SnapPipeline(k.deps).onSnap({ photo: PHOTO, trigger: 'shutter', shotKind: 'single_cover' }, { bound: { candidateId, onDone: () => undefined } })));
  /** Taken without a connection: it waits on the phone for the row it was taken for. */
  const waitingCover = async () => {
    const alien = row('Alien', 1);
    seed([alien]);
    const k = kit();
    server.use(http.post(IDENTIFY, () => HttpResponse.error(), { once: true }));
    await snapCover(k, alien.id);
    expect(k.store.getState().snaps).toHaveLength(1);
    return k;
  };
  const sendAgain = (k: ReturnType<typeof kit>) => act(async () => void (await new SnapPipeline(k.deps).flush()));

  it('is dropped, and said, when its scan turns out to be finished', async () => {
    const alien = row('Alien', 1);
    seed([alien], 'committed');
    const k = kit();

    await snapCover(k, alien.id);
    await sendAgain(k);

    expect(k.store.getState().snaps).toEqual([]);
    expect(k.tray.getState().problem).toBe(CANNOT_SEND);
    expect(k.tray.getState().sessionId).toBeNull();
    expect(made()).toEqual([]);
  });

  it('makes no scan for itself when the scan was added and the phone let go of it', async () => {
    const k = await waitingCover();
    session().status = 'committed';
    k.tray.getState().closeSession();

    await sendAgain(k);
    await sendAgain(k);

    expect(made()).toEqual([]);
    expect(k.store.getState().snaps).toEqual([]);
    expect(k.tray.getState().problem).toBe(CANNOT_SEND);
  });

  it('does not take the next, open scan away, and is not sent again', async () => {
    const k = await waitingCover();
    session().status = 'committed';
    startNext();
    k.tray.getState().setSessionId(NEXT);
    const before = identifyMock.requests.length;

    await sendAgain(k);
    await sendAgain(k);

    expect(k.tray.getState().sessionId).toBe(NEXT);
    expect(k.store.getState().snaps).toEqual([]);
    expect(identifyMock.requests.length - before).toBe(1);
    expect(k.tray.getState().problem).toBe(CANNOT_SEND);
    expect(made()).toEqual([]);
  });
});

describe('a 404 that is not the scan', () => {
  it('for a code, keeps the scan', async () => {
    seed([row('Alien', 1)]);
    server.use(http.post(BARCODES, () => candidateNotFound(), { once: true }));
    tray().scan({ value: '999', symbology: 'ean-13' });

    await flush();

    expect(tray().sessionId).toBe(SESSION);
  });
});

describe('a scan the server no longer has', () => {
  // The clean-up deletes old scans, and the filters in front of the handlers answer for them: 404, and no code.
  const bare = () => new HttpResponse(null, { status: 404 });
  const named = () => HttpResponse.json({ status: 404, code: 'scan.session_not_found' }, { status: 404 });

  it.each([
    ['as the server says it', undefined],
    ['with nothing else in the answer', bare],
    ['by name', named],
  ])('lets a code go to a new scan when it is gone %s', async (_name, answer) => {
    if (answer) server.use(http.all(/scan-sessions/, ({ request }) => (request.url.includes(SESSION) ? answer() : undefined)));
    tray().scan({ value: '999', symbology: 'ean-13' });

    await flush();
    await flush();

    expect(tray().sessionId).not.toBe(SESSION);
    expect(codesOn(tray().sessionId!)).toEqual(['999']);
  });

  it('does not lose a photo', async () => {
    const k = makeKit();
    k.reader.script(readingOf([readItem('Dune')]));
    k.tray.getState().setSessionId(SESSION);
    const pipe = new SnapPipeline(k.deps);

    await act(async () => void (await pipe.onSnap({ photo: PHOTO, trigger: 'shutter', shotKind: 'shelf_segment' })));
    await act(async () => void (await pipe.flush()));

    expect(k.store.getState().snaps.map((x) => x.sent)).toEqual([true]);
    expect(k.tray.getState().sessionId).not.toBe(SESSION);
  });

  it('is over when the question whether it is over gets that answer', async () => {
    seed([row('Alien', 1)], 'committed');
    server.use(http.get(SNAPSHOT, bare, { once: true }));
    tray().scan({ value: '999', symbology: 'ean-13' });

    await flush();

    expect(tray().sessionId).not.toBe(SESSION);
  });

  it('leaves the scanner free after Discard', async () => {
    sent('111');
    const onLeave = jest.fn();
    const hook = await renderHook(() => useCloseScanner({ libraryId: MOCK_LIBRARY_ID, onLeave, onReview: jest.fn() }));

    await act(async () => hook.result.current.request());
    await act(async () => hook.result.current.choose('discard'));
    await pause();

    expect(onLeave).toHaveBeenCalledTimes(1);
    expect(tray().sessionId).toBeNull();
  });

  it('is let go of by Review when it had come back', async () => {
    tray().setSessionId(null);
    tray().comeBackLater(SESSION);
    tray().clear();

    await open();

    await waitFor(() => expect(tray().sessionId).toBeNull());
  });
});

describe('Undo while the phone is finding out whether a scan is over', () => {
  it('keeps the scan that Undo brought back before the answer came', async () => {
    seed([row('Alien', 1)], 'committed');
    const status = slowSnapshot();
    tray().scan({ value: '999', symbology: 'ean-13' });
    let sending: Promise<void>;
    await act(async () => {
      sending = flushTray(getTrayStore(MOCK_LIBRARY_ID), flushDeps(MOCK_LIBRARY_ID));
      await new Promise((resolve) => setTimeout(resolve, 80));
    });
    await act(async () => tray().setSessionId(null));
    await undone();

    await status.release();
    await act(async () => void (await sending!));

    expect(tray().sessionId).toBe(SESSION);
  });

  it('keeps it waiting behind the next scan', async () => {
    seed([row('Alien', 1)], 'committed');
    startNext();
    tray().setSessionId(null);
    tray().comeBackLater(SESSION);
    tray().setSessionId(NEXT);
    const status = slowSnapshot();
    let patching: Promise<unknown>;
    await act(async () => {
      patching = patchCandidate(SESSION, session().candidates[0]!.id, { decision: 'accepted' }).catch(() => undefined);
      await new Promise((resolve) => setTimeout(resolve, 80));
    });
    await act(async () => {
      session().status = 'open';
      tray().comeBackLater(SESSION);
    });

    await status.release();
    await act(async () => void (await patching!));

    expect(tray().comingBack).toEqual([SESSION]);
  });

  it('keeps it on the scanner, whose load was slow', async () => {
    seed([row('Alien', 1, { createdItemId: 'i1' })], 'committed');
    const status = slowSnapshot();
    const { result } = await mountScanner();
    await pause();
    await undone();

    await status.release();

    expect(tray().sessionId).toBe(SESSION);
    expect(result.current.notice).toBeNull();
  });

  it('keeps it in Review, whose load was slow', async () => {
    seed([row('Alien', 1, { createdItemId: 'i1' })], 'committed');
    const status = slowSnapshot();
    await open();
    await pause();
    await undone();

    await status.release();

    expect(tray().sessionId).toBe(SESSION);
    expect(screen.queryByText(/Added/)).toBeNull();
  });
});

describe('Review left while Add is on its way', () => {
  it.each([
    ['is lost', () => HttpResponse.error()],
    ['is a server error', () => new HttpResponse(null, { status: 500 })],
  ])('does not leave the scanner stuck when the answer %s', async (_name, answered) => {
    seed([row('Alien', 1)]);
    const answer = gate();
    server.use(
      http.post(
        COMMIT,
        async () => {
          session().status = 'committed';
          await answer.held;
          return answered();
        },
        { once: true },
      ),
    );
    const view = await open();
    await press('Add 1 item');
    await act(async () => void view.unmount());
    await answer.release();
    tray().scan({ value: '999', symbology: 'ean-13' });

    await flush();

    expect(tray().sessionId).not.toBe(SESSION);
    expect(codesOn(tray().sessionId!)).toEqual(['999']);
  });
});

describe('Undo refused because the items are not as they were', () => {
  const UNDO = /\/api\/v1\/scan-sessions\/([^/]+)\/commit:undo$/;
  const lostThenRefused = async (serverUndid: boolean) => {
    seed([row('Alien', 1)]);
    await open();
    await press('Add 1 item');
    await screen.findAllByText('Added 1 item');
    server.use(http.post(UNDO, () => HttpResponse.error(), { once: true }));
    await press('Undo');
    await pause(50);
    server.use(
      http.post(
        UNDO,
        () => {
          if (serverUndid) {
            session().status = 'open';
            session().candidates.forEach((c) => (c.createdItemId = null));
          }
          return conflict('scan.undo_items_changed', 'The items have changed.');
        },
        { once: true },
      ),
    );
  };

  it('says it was undone when the server has the scan open again', async () => {
    await lostThenRefused(true);

    await press('Undo');

    await screen.findByText('Undone. What you scanned is back in Review.');
    expect(tray().sessionId).toBe(SESSION);
  });

  it('forgets the scan when the server still calls it added', async () => {
    await lostThenRefused(false);

    await press('Undo');

    await screen.findByText(/Couldn't undo\./);
    await act(async () => tray().closeSession());
    expect(tray().sessionId).toBeNull();
  });

  it('remembers the scan while the server cannot say which it is', async () => {
    await lostThenRefused(false);
    server.use(http.get(SNAPSHOT, () => HttpResponse.error()));
    await act(async () => tray().setSessionId(null));

    await press('Undo');
    await pause();

    expect(screen.queryByText(/Couldn't undo\./)).toBeNull();
    await act(async () => tray().closeSession());
    expect(tray().sessionId).toBe(SESSION);
  });
});

describe('what guards a scan that is not to be let go of', () => {
  const addedRows = () => [row('Alien', 1, { createdItemId: 'i1', copies: 2 }), row('Jaws', 2, { createdItemId: 'i2' })];

  it.each([
    ['a server error', () => new HttpResponse(null, { status: 500 })],
    ['signed out', () => new HttpResponse(null, { status: 401 })],
    ['no connection', () => HttpResponse.error()],
  ])('keeps the scan when the question about it gets %s', async (_name, answer) => {
    seed([row('Alien', 1)], 'committed');
    server.use(http.get(SNAPSHOT, answer)); // every time: a 401 is asked again with a fresh token
    tray().scan({ value: '999', symbology: 'ean-13' });

    await flush();

    expect(tray().sessionId).toBe(SESSION);
    expect(tray().outbox).toHaveLength(1);
  });

  it('keeps the scan when the server answers with a status this app does not know', async () => {
    seed([row('Alien', 1)], 'committed');
    server.use(http.get(SNAPSHOT, () => HttpResponse.json({ id: SESSION, status: 'merging', candidates: [], channel: 'home' }), { once: true }));
    tray().scan({ value: '999', symbology: 'ean-13' });

    await flush();

    expect(tray().sessionId).toBe(SESSION);
  });

  it('leaves the scan that took the tray, and its rows, when a waiting one is let go of', async () => {
    seed([row('Alien', 1)], 'committed');
    startNext();
    tray().setSessionId(null);
    tray().comeBackLater(SESSION);
    tray().setSessionId(NEXT);
    sent('555');
    const mine = row('Next', 7);
    useCardsStore.getState().merge([mine]);

    await act(async () => void (await patchCandidate(SESSION, session().candidates[0]!.id, { decision: 'accepted' }).catch(() => undefined)));

    expect(tray().sessionId).toBe(NEXT);
    expect(tray().comingBack).toEqual([]);
    expect(tray().lines.map((l) => l.code)).toEqual(['555']);
    expect(cards()).toEqual([mine.id]);
  });

  it("leaves another library's cards when this one's scan is let go of", async () => {
    const other = 'bbbbbbbb-0000-4000-8000-000000000000';
    mockAccount.libraries.push({ ...mockAccount.libraries[0]!, id: other, name: 'Other' });
    try {
      useLibraryStore.getState().setActiveLibraryId(other);
      const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
      const wrapper = ({ children }: { children: ReactNode }) => createElement(QueryClientProvider, { client }, children);
      await renderHook(() => useShownLibrary(), { wrapper });
      await waitFor(() => expect(shownLibraryId()).toBe(other));
      seed([row('Alien', 1)], 'committed');
      const theirs = row('Theirs', 8);
      useCardsStore.getState().merge([theirs]);
      tray().scan({ value: '999', symbology: 'ean-13' });

      await act(async () => void (await flushTray(getTrayStore(MOCK_LIBRARY_ID), flushDeps(MOCK_LIBRARY_ID, () => ({}), () => false))));

      expect(tray().sessionId).not.toBe(SESSION);
      expect(cards()).toEqual([theirs.id]);
    } finally {
      mockAccount.libraries = mockAccount.libraries.filter((l) => l.id !== other);
    }
  });

  it('is left to whoever holds it by the scanner', async () => {
    seed(addedRows(), 'committed');
    const release = holdScan(SESSION);

    const { result } = await mountScanner();
    await pause(200);

    expect(tray().sessionId).toBe(SESSION);
    expect(result.current.notice).toBeNull();
    release();
  });

  it.each(['scanner', 'Review'] as const)('is not taken from under the %s while it loads', async (who) => {
    seed(addedRows(), 'committed');
    const status = slowSnapshot();
    const view = who === 'scanner' ? await mountScanner({ resendMs: 60_000 }) : (await open(), undefined);
    await pause();
    tray().scan({ value: '999', symbology: 'ean-13' });
    await flush();

    expect(tray().sessionId).toBe(SESSION);
    await status.release();
    if (view) await waitFor(() => expect(view.result.current.notice).toBe('Added 3 items'));
    else expect(await screen.findByText('Added 3 items')).toBeTruthy();
  });

  it('sends what waited as soon as the scanner lets go', async () => {
    seed(addedRows(), 'committed');
    const status = slowSnapshot();
    tray().scan({ value: '999', symbology: 'ean-13' });
    await mountScanner({ resendMs: 60_000 });
    await pause();

    await status.release();

    await waitFor(() => expect(tray().sessionId && codesOn(tray().sessionId!)).toEqual(['999']));
    expect(tray().sessionId).not.toBe(SESSION);
  });

  it('is let go of once Review has loaded it open and the server finishes it later', async () => {
    seed([row('Alien', 1)]);
    await open();
    await screen.findByLabelText('Add 1 item');
    session().status = 'committed';
    tray().scan({ value: '999', symbology: 'ean-13' });

    await flush();

    expect(tray().sessionId).not.toBe(SESSION);
  });

  it('that came back is let go of by Review without a word', async () => {
    seed(addedRows(), 'committed');
    tray().setSessionId(null);
    tray().comeBackLater(SESSION);
    tray().clear();

    await open();

    await waitFor(() => expect(tray().sessionId).toBeNull());
    expect(screen.queryByText(/Added/)).toBeNull();
  });

  it('is kept after a server error on Add, which can have added it', async () => {
    seed([row('Alien', 1)]);
    server.use(
      http.post(
        COMMIT,
        () => {
          session().status = 'committed';
          return new HttpResponse(null, { status: 500 });
        },
        { once: true },
      ),
    );
    await open();
    await press('Add 1 item');
    await screen.findByText(/Couldn't confirm the add\./);
    tray().scan({ value: '999', symbology: 'ean-13' });

    await flush();

    expect(tray().sessionId).toBe(SESSION);
  });

  it('puts no rows on the cards when they are no longer wanted by the time they arrive', async () => {
    seed([row('Alien', 1)]);
    const status = slowSnapshot();
    let wanted = true;
    let loading: Promise<unknown>;
    await act(async () => {
      loading = loadIntoCards(SESSION, () => wanted);
      await new Promise((resolve) => setTimeout(resolve, 50));
    });
    wanted = false;

    await status.release();
    await act(async () => void (await loading!));

    expect(cards()).toEqual([]);
  });
});

describe('what else keeps a scan, or frees it', () => {
  const merging = () => HttpResponse.json({ id: SESSION, status: 'merging', candidates: [], channel: 'home' });

  it('frees the scanner when Review is left with an Add whose answer was lost', async () => {
    seed([row('Alien', 1)]);
    reviewMock.loseNextCommitAnswer = true;
    const view = await open();
    await press('Add 1 item');
    await screen.findByText(/Couldn't confirm the add\./);
    tray().scan({ value: '999', symbology: 'ean-13' });
    await flush();
    expect(tray().sessionId).toBe(SESSION);

    await act(async () => void view.unmount());
    await flush();

    expect(tray().sessionId).not.toBe(SESSION);
  });

  it.each(['scanner', 'Review'] as const)("keeps a scan whose status the %s's load does not know", async (who) => {
    seed([row('Alien', 1)]);
    server.use(http.get(SNAPSHOT, merging));

    if (who === 'scanner') await mountScanner();
    else await open();
    await pause(200);

    expect(tray().sessionId).toBe(SESSION);
  });

  it('remembers the undone scan when a refused Undo finds a status it does not know', async () => {
    const UNDO = /\/api\/v1\/scan-sessions\/([^/]+)\/commit:undo$/;
    seed([row('Alien', 1)]);
    await open();
    await press('Add 1 item');
    await screen.findAllByText('Added 1 item');
    server.use(
      http.post(UNDO, () => conflict('scan.undo_items_changed', 'The items have changed.')),
      http.get(SNAPSHOT, merging),
    );

    await press('Undo');
    await pause();

    await act(async () => tray().closeSession());
    expect(tray().sessionId).toBe(SESSION);
  });

  it('keeps a scan that came back when its load answers a 404 about something else', async () => {
    tray().setSessionId(null);
    tray().comeBackLater(SESSION);
    tray().clear();
    server.use(http.get(SNAPSHOT, () => candidateNotFound()));

    await open();
    await screen.findByText(/What you scanned is still saved\./);

    expect(tray().sessionId).toBe(SESSION);
  });
});
