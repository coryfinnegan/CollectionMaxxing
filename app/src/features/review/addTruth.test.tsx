// Add and Undo say only what they know (#940, #964): an answer that never came is not a "no". The same request is sent again with
// the same key, and nothing is added twice.
import { act, fireEvent, renderHook, screen, waitFor } from '@testing-library/react-native';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { HttpResponse, http } from 'msw';
import { createElement, type ReactNode } from 'react';
import * as scanning from '@/api/generated/scanning/scanning';
import type { CandidateDto } from '@/api/generated/models';
import { useCardsStore } from '@/features/scan/cards/cardsStore';
import { createPipelineStore, setPipelineStore } from '@/features/scan/pipeline/pipelineStore';
import { createDiscardOutbox, setDiscardOutbox } from '@/features/scan/session/discards';
import { createSessionCountersStore, setSessionCountersStore } from '@/features/scan/session/sessionCounters';
import { setSessionContextStorage } from '@/features/scan/session/sessionContext';
import { clearTrayData, getTrayStore, setTrayStore } from '@/features/scan/tray/storage';
import { createTrayStore, flushTray, MemoryKeyValueStore } from '@/features/scan/tray/trayStore';
import { MOCK_LIBRARY_ID } from '@/mocks/data';
import { resetItems } from '@/mocks/items';
import { conflict, scanMock } from '@/mocks/scan';
import { reviewMock } from '@/mocks/scan-review';
import { server } from '@/mocks/server';
import { renderWithProviders } from '@/test/render';
import { flushDeps } from '@/features/scan/session/sessionApi';
import { createProvisionalOutbox, setProvisionalOutbox } from './provisionals';
import { ReviewList } from './ReviewList';
import { candidate, release } from './testData';
import { useReview } from './useReview';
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
const flush = (isCurrent: (id: string) => boolean = (id) => tray().sessionId === id) =>
  act(async () => void (await flushTray(getTrayStore(MOCK_LIBRARY_ID), flushDeps(MOCK_LIBRARY_ID, () => ({}), isCurrent))));
const scan = (code: string) => tray().scan({ value: code, symbology: 'ean-13' });
/** A code the phone sent and the server confirmed, before. */
const sent = (code: string) => {
  scan(code);
  tray().plan();
  for (const batch of [...tray().outbox]) tray().confirm(batch.key);
};
const lines = () => tray().lines.map((l) => [l.code, l.copies, l.sentCopies]);
const codesOn = (id: string) => scanMock.sessions.get(id)!.candidates.map((c) => c.rawCode);

const wait = (ms = 100) => act(async () => void (await new Promise((resolve) => setTimeout(resolve, ms))));
const gate = () => {
  let open: () => void = () => undefined;
  const held = new Promise<void>((resolve) => (open = resolve));
  return {
    held,
    release: async () => {
      open();
      await wait();
    },
  };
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

const open = (undoMs?: number) => renderWithProviders(<ReviewList libraryId={MOCK_LIBRARY_ID} sessionId={SESSION} onOpenResult={jest.fn()} undoMs={undoMs} />);
const press = async (label: string) => {
  const target = await screen.findByLabelText(label);
  await act(async () => void fireEvent.press(target));
};
const said = async (line: string) => expect((await screen.findAllByText(line)).length).toBeGreaterThan(0);
const keys = () => reviewMock.commits.map((c) => c.key);
const renderReview = (sessionId: string) => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const wrapper = ({ children }: { children: ReactNode }) => createElement(QueryClientProvider, { client }, children);
  return renderHook((id: string) => useReview({ libraryId: MOCK_LIBRARY_ID, sessionId: id }), { wrapper, initialProps: sessionId });
};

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

describe('the rows of an added scan', () => {
  it('leave the cards, and stay away when an answer that names no scan brings one back', async () => {
    const alien = row('Alien', 1);
    seed([alien]);
    const commit = holdNext('post', COMMIT);
    await open();
    await press('Add 1 item');
    const late = row('Heat', 2);
    await act(async () => void useCardsStore.getState().merge([late]));
    await commit.release();
    await said('Added 1 item');

    await act(async () => void useCardsStore.getState().merge([{ ...alien, changeSeq: 999 }]));

    expect(Object.keys(useCardsStore.getState().byId)).toEqual([]);
  });
});

describe('a code the server takes just before Add', () => {
  /** Alien is on the tray and in the scan; a second code reaches the server while Add is on its way. */
  const addWithLateCode = async ({ shown = true, undoMs }: { shown?: boolean; undoMs?: number } = {}) => {
    seed([row('Alien', 1, { rawCode: '111' })]);
    sent('111');
    const commit = holdNext('post', COMMIT);
    const view = await open(undoMs);
    await press('Add 1 item');
    scan('999');
    await flush(shown ? undefined : () => false);
    await commit.release();
    await said('Added 1 item');
    await wait();
    return view;
  };
  /** Leaving Review ends the Undo offer. */
  const leave = async (view: { unmount(): unknown }) => {
    await act(async () => void (await view.unmount()));
    await wait();
  };

  it.each([
    ['its card had arrived', true],
    ['its card never arrived', false],
  ])('goes to the next scan, once, when %s', async (_how, shown) => {
    const view = await addWithLateCode({ shown });
    expect(lines()).toEqual([]); // not while Undo can still bring its scan back

    await leave(view);
    expect(lines()).toEqual([['999', 1, 0]]);

    await flush();
    await flush();

    const next = tray().sessionId!;
    expect(next).not.toBe(SESSION);
    expect(codesOn(next)).toEqual(['999']);
    expect(scanMock.sessions.get(next)!.candidates[0]!.copies).toBe(1);
    expect(lines()).toEqual([['999', 1, 1]]);
    expect(reviewMock.made.get(SESSION)).toHaveLength(1);
  });

  it('goes to the next scan when its answer comes after the Add', async () => {
    seed([row('Alien', 1, { rawCode: '111' })]);
    sent('111');
    const commit = holdNext('post', COMMIT);
    const answer = gate();
    server.use(
      http.post(
        '*/api/v1/scan-sessions/:id/barcodes',
        async () => {
          session().candidates.push(row('Heat', 2, { rawCode: '999' })); // taken on arrival
          await answer.held;
          return HttpResponse.json({ candidates: [] });
        },
        { once: true },
      ),
    );
    const view = await open();
    await press('Add 1 item');
    scan('999');
    let flushing: Promise<void>;
    await act(async () => {
      flushing = flushTray(getTrayStore(MOCK_LIBRARY_ID), flushDeps(MOCK_LIBRARY_ID));
      await new Promise((resolve) => setTimeout(resolve, 100));
    });
    await commit.release();
    await said('Added 1 item');
    await wait();

    await answer.release();
    await act(async () => void (await flushing!));
    await leave(view);
    await flush();

    const next = tray().sessionId!;
    expect(next).not.toBe(SESSION);
    expect(codesOn(next)).toEqual(['999']);
    expect(lines()).toEqual([['999', 1, 1]]);
  });

  it('is not doubled when Undo brings the scan back first', async () => {
    const view = await addWithLateCode();

    await press('Undo');
    await screen.findByText(/Undone/);
    await leave(view);
    expect(lines()).toEqual([]); // dropped: the reopened scan has it
    await flush();

    expect(tray().sessionId).toBe(SESSION);
    expect(codesOn(SESSION)).toEqual(['111', '999']);
    expect(session().candidates[1]!.copies).toBe(1);
  });

  it('goes once when the Add is sent again after a lost answer', async () => {
    seed([row('Alien', 1, { rawCode: '111' })]);
    sent('111');
    const commit = holdNext('post', COMMIT);
    reviewMock.loseNextCommitAnswer = true;
    const view = await open();
    await press('Add 1 item');
    scan('999');
    await flush();
    await commit.release();
    await said(ADD_UNCONFIRMED);

    await press('Add 1 item'); // the late card is listed by now
    await said('Added 1 item');
    await leave(view);
    await flush();

    expect(codesOn(tray().sessionId!)).toEqual(['999']);
    expect(lines()).toEqual([['999', 1, 1]]);
    expect(reviewMock.made.get(SESSION)).toHaveLength(1);
  });

  const HEAT = 'Heat';
  it('goes once the Undo offer times out', async () => {
    await addWithLateCode({ undoMs: 200 });
    await wait(400);

    expect(lines()).toEqual([['999', 1, 0]]);
  });

  it('lets Undo work, and makes no second scan, while the Undo is on its way past the offer', async () => {
    await addWithLateCode({ undoMs: 600 });
    const undo = holdNext('post', UNDO);
    await press('Undo');
    await wait(900);
    await flush();
    await undo.release();

    await screen.findByText(/Undone/);
    await flush();
    expect(tray().sessionId).toBe(SESSION);
    expect([...scanMock.sessions.keys()]).toEqual([SESSION]);
  });

  it('is not sent when Undo got no answer: that scan comes back', async () => {
    const view = await addWithLateCode();
    server.use(http.post(UNDO, () => HttpResponse.error(), { once: true }));

    await press('Undo');
    await said(UNDO_UNCONFIRMED);
    await leave(view);
    await flush();

    expect(lines()).toEqual([]);
    expect([...scanMock.sessions.keys()]).toEqual([SESSION]);
  });

  it.each([
    ['refused for good', 409],
    ['refused for now', 403],
  ])('is still sent when Undo is %s', async (_how, status) => {
    const view = await addWithLateCode();
    reviewMock.failNextUndo = status;

    await press('Undo');
    await leave(view);

    expect(lines()).toEqual([['999', 1, 0]]);
  });

  it('goes to the scan the person has started when Undo is tapped', async () => {
    await addWithLateCode();
    await act(async () => {
      scan('555');
      await flushTray(getTrayStore(MOCK_LIBRARY_ID), flushDeps(MOCK_LIBRARY_ID));
    });
    const next = tray().sessionId!;

    await press('Undo');
    await wait();
    await flush();

    expect(tray().sessionId).toBe(next);
    expect(codesOn(next)).toEqual(['555', '999']);
  });

  it.each(['undecided', 'accepted'] as const)('goes although its lookup had finished, %s', async (decision) => {
    seed([row('Alien', 1, { rawCode: '111' })]);
    sent('111');
    const commit = holdNext('post', COMMIT);
    const view = await open();
    await press('Add 1 item');
    scan('999');
    await flush(() => false);
    await commit.release();
    await said('Added 1 item');
    Object.assign(session().candidates.find((c) => c.rawCode === '999')!, { decision, resolution: 'matched', release: release(9, HEAT) });

    await leave(view);

    expect(lines()).toEqual([['999', 1, 0]]);
  });

  it.each([
    ['during the offer', false],
    ['while the finished scan is read', true],
  ])('is forgotten at a sign-out %s', async (_when, reading) => {
    const view = await addWithLateCode();
    const read = holdNext('get', SNAPSHOT);
    if (reading) await leave(view);
    await act(async () => void clearTrayData());
    if (!reading) await act(async () => void (await view.unmount()));
    await read.release();

    expect(lines()).toEqual([]);
  });

  it('is not sent again when the person saw its row and left it', async () => {
    seed([row('Alien', 1)]);
    server.use(http.post(COMMIT, () => HttpResponse.error(), { once: true }));
    const view = await open();
    await press('Add 1 item');
    await said(ADD_UNCONFIRMED);
    sent('999');
    const late = row(HEAT, 2, { rawCode: '999', alreadyOwnedCount: 1 });
    session().candidates.push(late);
    await act(async () => void useCardsStore.getState().merge([late]));

    await press('Add 1 item');
    await said('Added 1 item');
    await leave(view);

    expect(lines()).toEqual([]);
  });

  it('leaves behind what the person saw, skipped or not', async () => {
    seed([
      row('Alien', 1, { rawCode: '111' }),
      row('Heat', 2, { rawCode: '222', decision: 'rejected' }),
      candidate({ rawCode: '333', resolution: 'not_found', release: null }),
    ]);
    sent('111');
    sent('222');
    sent('333');
    const view = await open();
    await press('Add 1 item');
    await said('Added 1 item');
    await leave(view);

    expect(lines()).toEqual([]);
  });
});

const pickRow = () =>
  candidate({
    resolution: 'ambiguous',
    release: null,
    alternatives: [release(2, 'Dune A', { format: 'paperback' }), release(3, 'Dune B', { format: 'hardcover' })] as never,
  });
/** An Add whose answer is lost although the server added what it had. */
const loseAdd = async (rows: CandidateDto[]) => {
  seed(rows);
  reviewMock.loseNextCommitAnswer = true;
  const view = await open();
  await press('Add 1 item');
  await said(ADD_UNCONFIRMED);
  return view;
};
/** The events say what the server did with a row. */
const told = (row_: CandidateDto) => act(async () => void useCardsStore.getState().merge([{ ...session().candidates.find((c) => c.id === row_.id)!, changeSeq: 900 }]));
const arrive = async (late: CandidateDto) => {
  session().candidates.push(late);
  await act(async () => void useCardsStore.getState().merge([late]));
};
const LEFT_OUT = 'Added 1 item. 1 title was left out.';

describe('a retry that only gets the first answer back', () => {
  it('names a row that arrived in between, although the count matches', async () => {
    const alien = row('Alien', 1);
    await loseAdd([alien]);
    const late = row('Heat', 2, { changeSeq: 201 });
    session().candidates.push(late);
    await act(async () => void useCardsStore.getState().merge([{ ...session().candidates[0]!, changeSeq: 900 }, late]));

    await press('Add 1 item');

    await said(LEFT_OUT);
  });

  it('names a row picked in between', async () => {
    const alien = row('Alien', 1);
    const pick = pickRow();
    await loseAdd([alien, pick]);
    await arrive(row('Heat', 4));
    await told(alien);
    await act(async () => void fireEvent.press(await screen.findByLabelText(/^Select Dune A/)));

    await press('Add 2 items');

    await said('Added 1 item. 2 titles were left out.');
  });

  it('names the row ticked instead of the added one', async () => {
    await loseAdd([row('Alien', 1)]);
    await arrive(row('Heat', 2));
    await press('2 items ready. Show them');
    await press('Add Alien');

    await press('Add 1 item');

    await said(LEFT_OUT);
  });
});

describe('when the events tell what became of an Add', () => {
  it('says what was added and lets go of the scan when nothing is left to add', async () => {
    const alien = row('Alien', 1);
    await loseAdd([alien]);

    await told(alien);

    await said('Added 1 item');
    expect(screen.queryByText(ADD_UNCONFIRMED)).toBeNull();
    expect(tray().sessionId).toBeNull();
  });

  it('says what was added and keeps a row that is still listed', async () => {
    const alien = row('Alien', 1);
    await loseAdd([alien, candidate({ resolution: 'not_found', release: null, rawCode: '333' })]);

    await told(alien);

    await said('Added 1 item');
    expect(screen.queryByText(ADD_UNCONFIRMED)).toBeNull();
    expect(tray().sessionId).toBe(SESSION);
  });

  it('carries a late code then, as after any Add', async () => {
    const alien = row('Alien', 1, { rawCode: '111' });
    seed([alien]);
    sent('111');
    const commit = holdNext('post', COMMIT);
    reviewMock.loseNextCommitAnswer = true;
    await open();
    await press('Add 1 item');
    scan('999');
    await flush(() => false);
    await commit.release();
    await said(ADD_UNCONFIRMED);

    await told(alien);
    await wait();

    expect(lines()).toEqual([['999', 1, 0]]);
  });

  it('keeps the message while the scan is open', async () => {
    const alien = row('Alien', 1);
    seed([alien]);
    server.use(http.post(COMMIT, () => HttpResponse.error(), { once: true }));
    await open();
    await press('Add 1 item');
    await said(ADD_UNCONFIRMED);

    await act(async () => void useCardsStore.getState().merge([{ ...alien, createdItemId: 'auto', changeSeq: 900 }]));
    await wait();

    await said(ADD_UNCONFIRMED);
    expect(tray().sessionId).toBe(SESSION);
  });
});

describe('what an Add says', () => {
  it('keeps the cause when the commit never went out', async () => {
    seed([row('Alien', 1)]);
    server.use(http.patch(PATCH, () => HttpResponse.error()));
    await open();

    await press('Add 1 item');

    await said("Couldn't reach your server. Check your connection and try again. Nothing was added, and your picks are still checked.");
  });

  it('says what was added when the server says the scan was added already', async () => {
    const alien = row('Alien', 1);
    seed([alien]);
    server.use(
      http.post(COMMIT, () => {
        session().status = 'committed';
        session().candidates[0]!.createdItemId = 'item-1';
        return conflict('scan.already_committed', 'This scan session was already added to the library.');
      }),
    );
    await open();

    await press('Add 1 item');

    await said('Added 1 item');
    expect(screen.queryByText(/already added|Nothing was added/)).toBeNull();
    expect(screen.queryByLabelText('Undo')).toBeNull();
    expect(tray().sessionId).toBeNull();
  });

  it('asks again when it cannot read a scan that was added already', async () => {
    seed([row('Alien', 1)]);
    await open();
    await screen.findByLabelText('Add 1 item');
    server.use(
      http.post(COMMIT, () => conflict('scan.already_committed', 'x')),
      http.get(SNAPSHOT, () => HttpResponse.error()),
    );

    await press('Add 1 item');

    await said(ADD_UNCONFIRMED);
  });

  it.each([
    ['a 409 in the server’s words', 409, 'One of the accepted items cannot be added any more.'],
    ['another refusal in the app’s words', 403, "You don't have permission to change this library."],
  ])('gives %s after a lost answer', async (_how, status, line) => {
    await loseAdd([row('Alien', 1)]);
    server.use(http.post(COMMIT, () => HttpResponse.json({ status, title: 'Conflict', detail: 'One of the accepted items cannot be added any more.' }, { status })));

    await press('Add 1 item');

    await said(line);
  });

  it('claims nothing when a retry is refused before the commit', async () => {
    const alien = row('Alien', 1);
    await loseAdd([alien]);
    await act(async () => void useCardsStore.getState().merge([pickRow()]));
    await act(async () => void fireEvent.press(await screen.findByLabelText(/^Select Dune A/)));
    server.use(http.patch(PATCH, () => HttpResponse.json({ status: 403, title: 'Forbidden' }, { status: 403 })));

    await press('Add 2 items');

    await said("You don't have permission to change this library.");
    expect(screen.queryByText(/Nothing was added/)).toBeNull();
  });

  it('keeps the scan when a retry cannot get as far as the commit', async () => {
    await loseAdd([row('Alien', 1)]);
    await act(async () => void useCardsStore.getState().merge([pickRow()]));
    await act(async () => void fireEvent.press(await screen.findByLabelText(/^Select Dune A/)));
    server.use(http.patch(PATCH, () => HttpResponse.error()));
    await press('Add 2 items');

    scan('999');
    await flush();

    expect(tray().sessionId).toBe(SESSION);
  });

  it('uses a new key when the options change between the taps', async () => {
    seed([row('Alien', 1)]);
    server.use(http.post(COMMIT, () => HttpResponse.error(), { once: true }));
    const { result } = await renderReview(SESSION);
    await waitFor(() => expect(result.current.count).toBe(1));
    const sentKeys: (string | null)[] = [];
    server.events.on('request:start', ({ request }) => void (request.url.endsWith('/commit') && sentKeys.push(request.headers.get('Idempotency-Key'))));
    await act(async () => void (await result.current.commit()));
    await act(async () => result.current.setStatus('wishlist'));

    await act(async () => void (await result.current.commit()));

    server.events.removeAllListeners();
    expect(sentKeys).toHaveLength(2);
    expect(sentKeys[1]).not.toBe(sentKeys[0]);
    expect(result.current.toast?.message).toBe('Added 1 item');
  });

  it.each([
    ['another scan', false],
    ['the same scan after Undo', true],
  ])('forgets the lost answer for %s', async (_which, undone) => {
    const OTHER = 'a0000000-0000-4000-8000-000000000020';
    seed([row('Alien', 1)]);
    if (undone) reviewMock.loseNextCommitAnswer = true;
    else server.use(http.post(COMMIT, () => HttpResponse.error(), { once: true }));
    const view = await renderReview(SESSION);
    const hook = view.result;
    await waitFor(() => expect(hook.current.count).toBe(1));
    await act(async () => void (await hook.current.commit()));
    if (undone) {
      await act(async () => void (await hook.current.commit()));
      await act(async () => void (await hook.current.undo()));
    } else {
      scanMock.sessions.set(OTHER, { id: OTHER, libraryId: MOCK_LIBRARY_ID, seq: 100, candidates: [row('Heat', 2)], answers: new Map(), status: 'open', provisionals: [] });
      await act(async () => {
        useCardsStore.getState().reset();
        tray().setSessionId(OTHER);
      });
      await act(async () => void (await view.rerender(OTHER)));
    }
    await waitFor(() => expect(hook.current.list.map((c) => c.decision)).toHaveLength(1));
    server.use(http.post(COMMIT, () => HttpResponse.json({ status: 422, title: 'x' }, { status: 422 })));
    await act(async () => hook.current.tick(hook.current.list[0]!, true));

    await act(async () => void (await hook.current.commit()));

    expect(hook.current.commitError).toContain('Nothing was added');
  });
});

describe('an Add that cannot say yet which rows went in', () => {
  /** Alien went in although its answer was lost; then a pick is chosen, and the same Add is tapped again. */
  const retryWithAPick = async () => {
    const alien = row('Alien', 1);
    await loseAdd([alien, pickRow()]);
    await told(alien);
    await said('Added 1 item');
    await act(async () => void fireEvent.press(await screen.findByLabelText(/^Select Dune A/)));
  };

  it('stays unconfirmed, with the same key and its rows, when the scan cannot be read on a retry', async () => {
    await retryWithAPick();
    server.use(http.get(SNAPSHOT, () => HttpResponse.error()));

    await press('Add 1 item');
    await wait();

    await said(ADD_UNCONFIRMED);
    expect(tray().sessionId).toBe(SESSION);
    server.resetHandlers();

    await press('Add 1 item');

    await said(LEFT_OUT);
    expect(new Set(keys()).size).toBe(1);
  });

  it('is unconfirmed for any failure of that read', async () => {
    await retryWithAPick();
    server.use(http.get(SNAPSHOT, () => HttpResponse.json({ status: 429, title: 'x' }, { status: 429 })));

    await press('Add 1 item');
    await wait();

    await said(ADD_UNCONFIRMED);
    expect(tray().sessionId).toBe(SESSION);
  });

  it('waits for a slow read rather than say less', async () => {
    await retryWithAPick();
    const read = holdNext('get', SNAPSHOT);

    await press('Add 1 item');
    await wait(3300);
    expect(screen.queryByText('Added 1 item. 1 title was left out.')).toBeNull();
    expect(tray().sessionId).toBe(SESSION);
    await read.release();

    await said(LEFT_OUT);
  }, 15000);

  it('names the picked row when the server says the scan was added already, after the options changed', async () => {
    seed([row('Alien', 1), pickRow()]);
    reviewMock.loseNextCommitAnswer = true;
    const { result } = await renderReview(SESSION);
    await waitFor(() => expect(result.current.count).toBe(1));
    await act(async () => void (await result.current.commit()));
    const pick = result.current.list.find((c) => c.resolution === 'ambiguous')!;
    await act(async () => result.current.select(pick, release(2, 'Dune A')));
    await act(async () => result.current.setStatus('wishlist'));

    await act(async () => void (await result.current.commit()));
    await wait();

    expect(result.current.toast?.message).toBe(LEFT_OUT);
  });

  it('names a counted row without an item when the scan was added already', async () => {
    seed([row('Alien', 1), row('Heat', 2)]);
    server.use(
      http.post(COMMIT, () => {
        session().status = 'committed';
        session().candidates[0]!.createdItemId = 'item-1';
        return conflict('scan.already_committed', 'x');
      }),
    );
    await open();

    await press('Add 2 items');

    await said(LEFT_OUT);
  });

  it('keeps the scan when a scan said to be added already reads as open', async () => {
    seed([row('Alien', 1)]);
    server.use(http.post(COMMIT, () => conflict('scan.already_committed', 'x')));
    await open();

    await press('Add 1 item');

    await said(ADD_UNCONFIRMED);
    expect(tray().sessionId).toBe(SESSION);
  });

  it('judges what is still listed by the scan it has just read', async () => {
    const alien = row('Alien', 1);
    seed([alien, row('Heat', 2)]);
    reviewMock.loseNextCommitAnswer = true;
    await open();
    await press('Add 2 items');
    await said(ADD_UNCONFIRMED);

    await told(alien); // only one of the two events has arrived

    await said('Added 2 items');
    await wait();
    expect(tray().sessionId).toBeNull();
  });
});

describe('when a late code is due', () => {
  const lateOn = (code: string) => async () => {
    scan(code);
    await flush(() => false);
  };
  /** One Add through the hook, with `code` taken by the server while it is on its way. */
  const addThrough = async (result: { current: ReturnType<typeof useReview> }, code: string) => {
    const commit = holdNext('post', COMMIT);
    let adding: Promise<void>;
    await act(async () => {
      adding = result.current.commit();
      await new Promise((resolve) => setTimeout(resolve, 50));
    });
    await lateOn(code)();
    await commit.release();
    await act(async () => void (await adding!));
    await wait();
  };
  const withAlien = () => {
    seed([row('Alien', 1, { rawCode: '111' })]);
    sent('111');
  };

  it('is at the next Add, for the one before', async () => {
    withAlien();
    const view = await renderReview(SESSION);
    await waitFor(() => expect(view.result.current.count).toBe(1));
    await addThrough(view.result, '999');
    expect(lines()).toEqual([]);
    scan('555');
    await flush();
    const next = tray().sessionId!;
    await act(async () => void (await view.rerender(next)));
    const five = scanMock.sessions.get(next)!.candidates[0]!;
    Object.assign(five, { resolution: 'matched', decision: 'accepted', release: release(5, 'Five') });
    await act(async () => void useCardsStore.getState().merge([{ ...five, changeSeq: 950 }]));
    await waitFor(() => expect(view.result.current.count).toBe(1));

    await addThrough(view.result, '888');

    expect(lines().map((l) => l[0])).toEqual(['999']);
  });

  it('is at once when Review was left before Add was answered', async () => {
    withAlien();
    const commit = holdNext('post', COMMIT);
    const view = await open();
    await press('Add 1 item');
    await lateOn('999')();
    await act(async () => void (await view.unmount()));

    await commit.release();
    await wait(300);

    expect(lines()).toEqual([['999', 1, 0]]);
  });

  it('is at once when the server says the scan was added already', async () => {
    withAlien();
    server.use(
      http.post(
        COMMIT,
        () => {
          session().status = 'committed';
          session().candidates[0]!.createdItemId = 'item-1';
          return conflict('scan.already_committed', 'x');
        },
        { once: true },
      ),
    );
    const commit = holdNext('post', COMMIT);
    await open();
    await press('Add 1 item');
    await lateOn('999')();

    await commit.release();
    await said('Added 1 item');
    await wait();

    expect(lines()).toEqual([['999', 1, 0]]);
  });

  it.each([409, 403])('is not after a lost Undo, although the next one is refused with %s', async (status) => {
    withAlien();
    const commit = holdNext('post', COMMIT);
    const view = await open();
    await press('Add 1 item');
    await lateOn('999')();
    await commit.release();
    await said('Added 1 item');
    server.use(http.post(UNDO, () => HttpResponse.error(), { once: true }));
    await press('Undo');
    await said(UNDO_UNCONFIRMED);
    reviewMock.failNextUndo = status;

    await press('Undo');
    await wait();
    await act(async () => void (await view.unmount()));
    await wait();

    expect(lines()).toEqual([]);
  });

  it('is when Review was left with an Undo on its way, which is then refused', async () => {
    withAlien();
    const commit = holdNext('post', COMMIT);
    const view = await open();
    await press('Add 1 item');
    await lateOn('999')();
    await commit.release();
    await said('Added 1 item');
    reviewMock.failNextUndo = 409;
    const undo = holdNext('post', UNDO);
    await press('Undo');
    await act(async () => void (await view.unmount()));
    expect(lines()).toEqual([]);

    await undo.release();
    await wait(300);

    expect(lines()).toEqual([['999', 1, 0]]);
  });
});

describe('the copies Add adds are the copies on screen', () => {
  /** The server takes the change of copies, and its answer never reaches the phone. */
  const loseCopiesAnswer = (copies: number) =>
    server.use(
      http.patch(
        PATCH,
        () => {
          session().candidates[0]!.copies = copies;
          return HttpResponse.error();
        },
        { once: true },
      ),
    );

  it.each([
    ['More copies', 1, 2],
    ['Fewer copies', 2, 1],
  ])('adds the number shown when the answer to "%s" is lost', async (button, shown, onServer) => {
    seed([row('Alien', 1, { copies: shown })]);
    await open();
    await press('1 item ready. Show it');
    await press('Details for Alien');
    loseCopiesAnswer(onServer);
    await press(button);

    await press('Add 1 item');

    await said(`Added ${shown} ${shown === 1 ? 'item' : 'items'}`);
    expect(reviewMock.made.get(SESSION)).toHaveLength(shown);
  });

  it('adds the number shown when the server holds another one this phone has not heard of', async () => {
    seed([row('Alien', 1, { copies: 2 })]);
    await open();
    await screen.findByLabelText('Add 1 item');
    session().candidates[0] = { ...session().candidates[0]!, copies: 3 };

    await press('Add 1 item');

    await said('Added 2 items');
    expect(reviewMock.made.get(SESSION)).toHaveLength(2);
  });

  it('sends the same request again when the answer to an Add of two copies is lost, and adds two', async () => {
    seed([row('Alien', 1, { copies: 2 })]);
    reviewMock.loseNextCommitAnswer = true;
    await open();
    await press('Add 1 item');
    await said(ADD_UNCONFIRMED);

    await press('Add 1 item');

    await said('Added 2 items');
    expect(keys()[1]).toBe(keys()[0]);
    expect(reviewMock.made.get(SESSION)).toHaveLength(2);
  });
});

describe('a tap on More or Fewer copies counts at once', () => {
  const COPIES = 'Details for Alien';
  /** Holds the answer to the next change of copies: released, the server takes it and answers, or the connection fails. */
  const holdCopies = (outcome: 'answers' | 'fails' = 'answers') => {
    const g = gate();
    server.use(
      http.patch(
        PATCH,
        async () => {
          await g.held;
          return outcome === 'fails' ? HttpResponse.error() : undefined;
        },
        { once: true },
      ),
    );
    return g;
  };
  const openRow = async (copies: number) => {
    seed([row('Alien', 1, { copies })]);
    await open();
    await press('1 item ready. Show it');
    await press(COPIES);
  };
  /** The row's own line and the sheet both say the number. */
  const shows = (copies: number) => {
    expect(screen.getByText(String(copies))).toBeTruthy();
    if (copies > 1) expect(screen.getByText(new RegExp(`${copies} copies`))).toBeTruthy();
    else expect(screen.queryByText(/\d copies/)).toBeNull();
  };

  describe.each([
    ['More copies', 1, 2],
    ['Fewer copies', 2, 1],
  ])('%s', (button, from, to) => {
    const added = `Added ${to} ${to === 1 ? 'item' : 'items'}`;

    it.each(['answers', 'fails'] as const)('adds the new number when the change %s while the Add is on its way', async (outcome) => {
      await openRow(from);
      const change = holdCopies(outcome);
      await press(button);
      shows(to);
      const commit = holdNext('post', COMMIT);

      await press('Add 1 item');
      await change.release();
      shows(to);
      await commit.release();

      await said(added);
      expect(reviewMock.made.get(SESSION)).toHaveLength(to);
    });

    it('adds the new number when the change is answered only after the Add', async () => {
      await openRow(from);
      const change = holdCopies();
      await press(button);

      await press('Add 1 item');
      await said(added);
      await change.release();

      expect(reviewMock.made.get(SESSION)).toHaveLength(to);
      await press('Undo');
      await said('Undone. What you scanned is back in Review.');
      expect(session().candidates[0]!.copies).toBe(to);
    });

    it('goes back to the last known number when the change fails before Add is tapped', async () => {
      await openRow(from);
      const change = holdCopies('fails');
      await press(button);
      shows(to);

      await change.release();

      shows(from);
      expect(screen.getByRole('alert')).toBeTruthy();
    });
  });

  it('counts quick taps up from the number shown, and an older answer does not take it back', async () => {
    await openRow(1);
    const first = holdCopies();
    await press('More copies');
    await press('More copies');
    shows(3);

    await first.release();

    shows(3);
    expect(session().candidates[0]!.copies).toBe(3);
    await press('Add 1 item');
    await said('Added 3 items');
    expect(reviewMock.made.get(SESSION)).toHaveLength(3);
  });

  it('keeps the newest number when an older change fails', async () => {
    await openRow(1);
    const first = holdCopies('fails');
    await press('More copies');
    await press('More copies');

    await first.release();

    shows(3);
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('keeps the own status and condition of a row with two copies', async () => {
    await openRow(2);
    await press('Status for Alien: Wishlist');
    await press('Condition Mint');

    await press('Add 1 item');

    await said('Added 2 items');
    expect(reviewMock.commits[0]!.body!.overrides).toEqual([{ candidateId: session().candidates[0]!.id, status: 'wishlist', condition: 'mint', copies: 2 }]);
  });

  it('offers no Undo, and sends no earlier request again, when a landed Add is learned of after a change of copies', async () => {
    await openRow(1);
    reviewMock.loseNextCommitAnswer = true;
    await press('Add 1 item');
    await said(ADD_UNCONFIRMED);
    await press('More copies');
    await wait();

    await press('Add 1 item');

    await said('Added 1 item');
    expect(screen.queryByLabelText('Undo')).toBeNull();
    expect(keys()).toHaveLength(2);
    expect(reviewMock.made.get(SESSION)).toHaveLength(1);
  });

  /** Holds every change of copies until the test answers it, in the order they were sent. */
  const holdEveryCopies = () => {
    const sentCopies: number[] = [];
    const waiting: { open(fails: boolean): void }[] = [];
    server.use(
      http.patch(PATCH, async ({ request }) => {
        const { copies } = (await request.clone().json()) as { copies?: number };
        if (copies === undefined) return undefined;
        sentCopies.push(copies);
        const fails = await new Promise<boolean>((resolve) => waiting.push({ open: resolve }));
        return fails ? HttpResponse.error() : undefined;
      }),
    );
    const answer = async (n: number, fails = false) => {
      waiting[n]!.open(fails);
      await wait();
    };
    return { sentCopies, answer };
  };
  /** Another phone's change, as the events bring it. */
  const heard = (copies: number) =>
    act(async () => {
      const now = Object.values(useCardsStore.getState().byId)[0]!;
      useCardsStore.getState().merge([{ ...now, copies, seq: now.seq + 100, changeSeq: now.changeSeq + 100 }]);
    });

  it('stops at 99 copies', async () => {
    await openRow(98);
    const change = holdEveryCopies();

    await press('More copies');
    await press('More copies');

    shows(99);
    await press('Add 1 item');
    await said('Added 99 items');
    expect(change.sentCopies).toEqual([99]);
  });

  it('shows a later change from another phone once the tap is answered', async () => {
    await openRow(1);
    await press('More copies');
    await wait();

    await heard(5);

    shows(5);
  });

  it('keeps the asked number until the newest change is answered, and never sends the ones in between', async () => {
    await openRow(1);
    const change = holdEveryCopies();
    await press('More copies');
    await press('More copies');
    await press('More copies');

    await change.answer(0);

    shows(4);
    await change.answer(1);
    shows(4);
    expect(change.sentCopies).toEqual([2, 4]);
  });

  it('goes back again after a tap made later than an Add that was refused', async () => {
    await openRow(1);
    server.use(http.post(COMMIT, () => HttpResponse.json({ status: 403, title: 'Forbidden' }, { status: 403 }), { once: true }));
    await press('Add 1 item');
    await screen.findByText(/Nothing was added/);
    const change = holdEveryCopies();
    await press('More copies');

    await change.answer(0, true);

    shows(1);
  });

  it('after the Add, sends no change still waiting and shows the server number again', async () => {
    await openRow(1);
    const change = holdEveryCopies();
    await press('More copies');
    await press('More copies');
    await press('Add 1 item');
    await said('Added 3 items');
    await press('Undo');
    await said('Undone. What you scanned is back in Review.');

    await change.answer(0, true);
    await heard(5);

    expect(change.sentCopies).toEqual([2]);
    expect(screen.getAllByText(/5 copies/).length).toBeGreaterThan(0);
  });
});
