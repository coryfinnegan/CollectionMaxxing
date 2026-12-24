// After a decision or a search on a picture row, the server may choose that photo's card again, so another row goes or appears
// (#941). The decision answers with one row only; Review fetches the rest itself, since the scanner that follows the session's
// events is not mounted under it on every path.
import { act, fireEvent, screen, waitFor } from '@testing-library/react-native';
import { HttpResponse, http } from 'msw';
import { useWindowDimensions } from 'react-native';
import type { CandidateDto } from '@/api/generated/models';
import { useCardsStore } from '@/features/scan/cards/cardsStore';
import { createPipelineStore, setPipelineStore } from '@/features/scan/pipeline/pipelineStore';
import { MemorySnapFiles, SnapStore, setSnapStore } from '@/features/scan/pipeline/snapStore';
import { createDiscardOutbox, setDiscardOutbox } from '@/features/scan/session/discards';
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
import { ReviewScreen } from './ReviewScreen';
import { ANSWER_LOCK_MS } from './ReviewWalk';
import { candidate, release } from './testData';
import { createWalkStore, getWalkStore, setWalkStore } from './walkStore';

jest.mock('react-native/Libraries/Utilities/useWindowDimensions', () => ({
  __esModule: true,
  default: jest.fn(() => ({ width: 390, height: 844, scale: 3, fontScale: 1 })),
}));
const windowSize = useWindowDimensions as unknown as jest.Mock;

const SESSION = 'a0000000-0000-4000-8000-000000000001';
const SNAPSHOT = '*/api/v1/scan-sessions/:id';
const PATCH = '*/api/v1/scan-sessions/:id/candidates/:cid';

const session = () => scanMock.sessions.get(SESSION)!;
const onServer = (id: string) => session().candidates.find((c) => c.id === id)!;
const seed = (rows: CandidateDto[]) =>
  scanMock.sessions.set(SESSION, { id: SESSION, libraryId: MOCK_LIBRARY_ID, seq: 100, candidates: rows, answers: new Map(), status: 'open', provisionals: [] });

const row = (title: string, n: number) =>
  candidate({ source: 'picture_text', shotKind: 'single_cover', release: release(n, title, { format: 'paperback' }), inferred: { unconfirmed: true } as never });

/** What the server does to the other rows while it takes a decision. */
const onDecision = (repick: () => void) => server.use(http.patch(PATCH, () => void repick(), { once: true }));
const hide = (id: string) => Object.assign(onServer(id), { decision: 'rejected', skipReason: 'server_did_not_see', changeSeq: ++session().seq });
const add = (r: CandidateDto) => session().candidates.push({ ...r, changeSeq: ++session().seq });

/** The next fetch of the session reads it as it is when asked, and answers only when let go. */
const holdNextFetch = () => {
  let release_: () => void = () => undefined;
  const held = new Promise<void>((resolve) => (release_ = resolve));
  server.use(
    http.get(
      SNAPSHOT,
      async () => {
        const body = { id: SESSION, status: 'open', candidates: structuredClone(session().candidates) };
        await held;
        return HttpResponse.json(body);
      },
      { once: true },
    ),
  );
  return async () =>
    act(async () => {
      release_();
      await new Promise((resolve) => setTimeout(resolve, 100));
    });
};
/** How many times the session is fetched from here on. */
const countFetches = () => {
  const counted = { n: 0 };
  server.use(http.get(SNAPSHOT, () => void (counted.n += 1)));
  return counted;
};

const open = () => renderWithProviders(<ReviewScreen libraryId={MOCK_LIBRARY_ID} sessionId={SESSION} onOpenResult={jest.fn()} />);
const press = async (label: string) => {
  const target = await screen.findByLabelText(label);
  await act(async () => void fireEvent.press(target));
  await act(async () => void (await new Promise((resolve) => setTimeout(resolve, ANSWER_LOCK_MS + 60))));
};
const onCard = (title: RegExp) => waitFor(() => expect(screen.getByTestId('match-reel').props.accessibilityLabel).toMatch(title));

beforeEach(() => {
  scanMock.reset();
  reviewMock.reset();
  resetItems();
  useCardsStore.getState().reset();
  windowSize.mockReturnValue({ width: 390, height: 844, scale: 3, fontScale: 1 });
  setSessionContextStorage(new MemoryKeyValueStore());
  setProvisionalOutbox(createProvisionalOutbox({ storage: new MemoryKeyValueStore() }));
  setDiscardOutbox(createDiscardOutbox({ storage: new MemoryKeyValueStore() }));
  setTrayStore(createTrayStore({ storage: new MemoryKeyValueStore() }));
  getTrayStore(MOCK_LIBRARY_ID).getState().setSessionId(SESSION);
  setPipelineStore(createPipelineStore({ storage: new MemoryKeyValueStore() }));
  setSnapStore(new SnapStore({ files: new MemorySnapFiles(), storage: new MemoryKeyValueStore() }));
  setWalkStore(createWalkStore({ storage: new MemoryKeyValueStore() }));
});
afterEach(() => {
  setSessionContextStorage(undefined);
  setProvisionalOutbox(undefined);
  setDiscardOutbox(undefined);
  setTrayStore(undefined);
  setPipelineStore(undefined);
  setSnapStore(undefined);
  setWalkStore(undefined);
});

it('shows the server’s title next when the shown card is rejected, without ending in between', async () => {
  const wrong = row('Alien', 1);
  seed([wrong]);
  await open();
  await onCard(/Alien/);
  const ended: boolean[] = [];
  const stop = getWalkStore().subscribe((s) => ended.push(!!s.walks[SESSION]?.ended));
  onDecision(() => add(row('Jaws', 2)));

  await press('Skip: Alien');

  await onCard(/Jaws/);
  expect(ended).not.toContain(true);
  expect(screen.queryByText('Nothing to review.')).toBeNull();
  stop();
});

it('passes over a card the decision made the server skip, keeping the place', async () => {
  const [first, second, third] = [row('Alien', 1), row('Brazil', 2), row('Cube', 3)];
  seed([first, second, third]);
  await open();
  await onCard(/Alien/);
  onDecision(() => hide(second.id));

  await press('Add to collection: Alien');

  await onCard(/Cube/);
  expect(screen.getByTestId('match-reel').props.accessibilityLabel).not.toMatch(/Brazil/);
});

it('drops a row from Skipped once it is a card again', async () => {
  const hidden = { ...row('Brazil', 2), decision: 'rejected' as const, skipReason: 'server_did_not_see' as const, changeSeq: 2 };
  seed([row('Alien', 1), hidden]);
  windowSize.mockReturnValue({ width: 750, height: 1334, scale: 2, fontScale: 1 });
  await open();
  await screen.findByText('Skipped · 1');

  await act(async () => void useCardsStore.getState().merge([{ ...hidden, decision: 'undecided', skipReason: null, changeSeq: 300 }]));

  expect(screen.queryByText(/Skipped ·/)).toBeNull();
});

it('does not add a row that appeared after the decision when Add was tapped before it was listed', async () => {
  const shown = row('Alien', 1);
  const late = row('Jaws', 2);
  seed([shown]);
  await open();
  await onCard(/Alien/);
  let release_: () => void = () => undefined;
  const held = new Promise<void>((resolve) => (release_ = resolve));
  onDecision(() => {
    add(late);
    server.use(
      http.get(
        '*/api/v1/scan-sessions/:id',
        async () => {
          await held;
          return undefined;
        },
        { once: true },
      ),
    );
  });

  await press('Add to collection: Alien');
  await press('Add 1 item');
  await act(async () => {
    release_();
    await new Promise((resolve) => setTimeout(resolve, 100));
  });

  await waitFor(() => expect(session().status).not.toBe('open'));
  expect(onServer(late.id).decision).toBe('undecided');
  expect(useCardsStore.getState().byId[late.id]).toBeUndefined(); // the added scan's rows do not come back into the next one
});

it('takes a row ticked before the server skipped it, at Add, with what was set on it', async () => {
  const [ticked, other] = [row('Alien', 1), row('Jaws', 2)];
  seed([ticked, other]);
  windowSize.mockReturnValue({ width: 750, height: 1334, scale: 2, fontScale: 1 });
  await open();
  await press('2 items ready. Show them');
  await press('Details for Alien');
  await press('Condition Good');
  await press('Add Alien'); // a row read off a photo starts unticked
  await press('Add Jaws');
  hide(ticked.id);
  await act(async () => void useCardsStore.getState().skip([{ ...onServer(ticked.id) }]));

  await press('Add 2 items');

  await waitFor(() => expect(session().status).not.toBe('open'));
  expect(onServer(ticked.id).decision).toBe('accepted');
  expect(reviewMock.commits[0]!.body!.overrides).toEqual([{ candidateId: ticked.id, condition: 'good' }]);
});

const sure = (title: string, n: number) => candidate({ source: 'picture_text', shotKind: 'single_cover', release: release(n, title, { format: 'paperback' }) });
const barcode = (title: string, n: number) => candidate({ release: release(n, title, { format: 'paperback' }) });
const unfound = (title: string, extra: Partial<CandidateDto> = {}) =>
  candidate({ resolution: 'not_found', source: 'picture_text', rawCode: null, release: null, visibleText: title, inferred: { title } as never, ...extra });

describe('a fetch that answers after the person has done something else', () => {
  it('does not bring back a row skipped meanwhile', async () => {
    const [alien, dune, emma] = [sure('Alien', 1), barcode('Dune', 2), barcode('Emma', 3)];
    seed([alien, dune, emma]);
    await open();
    await press('Check the 3 matched by themselves');
    await onCard(/Alien/);
    let answer: () => Promise<void> = async () => undefined;
    onDecision(() => void (answer = holdNextFetch()));

    await press('Add to collection: Alien');
    await onCard(/Dune/);
    await press('Skip: Dune');
    await answer();
    await press('Add to collection: Emma');

    await press('Add 2 items');
    await waitFor(() => expect(session().status).not.toBe('open'));
    expect(onServer(dune.id).decision).toBe('rejected');
  });

  it('does not bring back a row discarded meanwhile', async () => {
    const alien = sure('Alien', 1);
    const dune = unfound('Dune', { shotKind: undefined });
    seed([alien, dune]);
    windowSize.mockReturnValue({ width: 750, height: 1334, scale: 2, fontScale: 1 });
    await open();
    await press('1 item ready. Show it');
    await press('Details for Alien');
    let answer: () => Promise<void> = async () => undefined;
    onDecision(() => void (answer = holdNextFetch()));

    await press('More copies');
    await press('Discard Dune');
    await answer();

    expect(useCardsStore.getState().byId[dune.id]).toBeUndefined();
  });

  it(
    'leaves the card after about 3 seconds and shows what was fetched when it arrives',
    async () => {
      const wrong = row('Alien', 1);
      seed([wrong]);
      await open();
      await onCard(/Alien/);
      let answer: () => Promise<void> = async () => undefined;
      onDecision(() => {
        add(row('Jaws', 2));
        answer = holdNextFetch();
      });

      await press('Skip: Alien');
      await act(async () => void (await new Promise((resolve) => setTimeout(resolve, 3_200))));
      expect(screen.getByText('Skipped · 1')).toBeTruthy(); // the walk has moved on
      await answer();

      await onCard(/Jaws/);
    },
    12_000,
  );
});

describe('what is fetched after a decision', () => {
  it('is nothing for a row off a shelf', async () => {
    const shelf = { ...row('Alien', 1), shotKind: 'shelf_segment' as const };
    seed([shelf]);
    await open();
    await onCard(/Alien/);
    const fetches = countFetches();

    await press('Add to collection: Alien');

    expect(fetches.n).toBe(0);
  });

  it('is nothing for the rows Add itself decides', async () => {
    seed([sure('Alien', 1)]);
    await open();
    await screen.findByLabelText('Add 1 item');
    const fetches = countFetches();

    await press('Add 1 item');

    await waitFor(() => expect(session().status).not.toBe('open'));
    expect(fetches.n).toBe(0);
  });

  it('does not put the decided row itself among the skipped ones', async () => {
    const wrong = row('Alien', 1);
    seed([wrong]);
    await open();
    await onCard(/Alien/);

    await press('Skip: Alien');

    expect(useCardsStore.getState().skipped[wrong.id]).toBeUndefined();
  });

  it('shows the row the server chose after a discard, waiting rather than saying there is nothing', async () => {
    const wrong = unfound('Alien', { shotKind: 'single_cover' });
    seed([wrong]);
    await open();
    await press('Search for Alien');
    await press('More ways to fix Alien');
    let answer: () => Promise<void> = async () => undefined;
    onDecision(() => {
      add(row('Jaws', 2));
      // The fetch for the counters goes first; the one for the cards is held.
      server.use(http.get(SNAPSHOT, () => void (answer = holdNextFetch()), { once: true }));
    });

    await press('Discard Alien');
    expect(screen.queryByText('Nothing to review.')).toBeNull();
    expect(screen.getByText('Checking that photo again…')).toBeTruthy();
    await answer();

    await onCard(/Jaws/);
  });

  it('is fetched once for Discard all', async () => {
    seed([unfound('Alien', { shotKind: 'single_cover' }), unfound('Brazil', { shotKind: 'single_cover' }), unfound('Cube', { shotKind: 'single_cover' })]);
    windowSize.mockReturnValue({ width: 750, height: 1334, scale: 2, fontScale: 1 });
    await open();
    await screen.findByLabelText('Discard all 3 not found items');
    const fetches = countFetches();

    await press('Discard all 3 not found items');
    await act(async () => void (await new Promise((resolve) => setTimeout(resolve, 100))));

    expect(fetches.n).toBe(2); // one for the counters, one for the cards
  });
});

describe('a row the person’s own decision brought back', () => {
  /** A sure phone row the server is hiding behind its own card. */
  const behind = (title: string, n: number) => ({ ...sure(title, n), decision: 'rejected' as const, skipReason: 'server_did_not_see' as const });
  const back = (id: string) => Object.assign(onServer(id), { decision: 'undecided', skipReason: null, replacesRejected: true, changeSeq: ++session().seq });
  const wide = () => windowSize.mockReturnValue({ width: 750, height: 1334, scale: 2, fontScale: 1 });
  const ticked = (title: string) => screen.getByLabelText(`Add ${title}`).props.accessibilityState.checked;
  /** A decision in the list view, on the one sure row, that leaves it as it is. */
  const decideInList = async () => {
    await press('1 item ready. Show it');
    await press('Details for Alien');
    await press('More copies');
  };

  it('is a card to answer in the walk', async () => {
    const [server_, phone] = [row('Alien', 1), behind('Brazil', 2)];
    seed([server_, phone]);
    await open();
    await onCard(/Alien/);
    onDecision(() => void back(phone.id));

    await press('Skip: Alien');

    await onCard(/Brazil/);
  });

  it('starts unticked in the list, stays so after Review is opened again, and Add leaves it out', async () => {
    const [shown, phone] = [sure('Alien', 1), behind('Brazil', 2)];
    seed([shown, phone]);
    wide();
    const first = await open();
    onDecision(() => void back(phone.id));
    await decideInList();
    expect(ticked('Brazil')).toBe(false);

    await act(async () => void first.unmount());
    await open();
    await press('2 items ready. Show them');
    await screen.findByLabelText('Add Brazil');
    expect(ticked('Brazil')).toBe(false);
    await press('Add 1 item');

    await waitFor(() => expect(session().status).not.toBe('open'));
    expect(onServer(phone.id).decision).toBe('undecided');
  });

  it('is unticked even when the events bring it before the fetch does', async () => {
    const [shown, phone] = [sure('Alien', 1), behind('Brazil', 2)];
    seed([shown, phone]);
    wide();
    await open();
    let answer: () => Promise<void> = async () => undefined;
    onDecision(() => {
      back(phone.id);
      answer = holdNextFetch();
    });
    await decideInList();

    await act(async () => void useCardsStore.getState().merge([{ ...onServer(phone.id) }]));

    expect(ticked('Brazil')).toBe(false);
    await answer();
    expect(ticked('Brazil')).toBe(false);
  });

  it('keeps today’s tick for a row from another photo that arrives with it', async () => {
    const shown = { ...sure('Alien', 1), segmentId: 'photo-1' };
    const other = { ...sure('Cube', 3), segmentId: 'photo-2' };
    seed([shown]);
    wide();
    await open();
    onDecision(() => add(other));

    await decideInList();

    await screen.findByLabelText('Add Cube');
    expect(ticked('Cube')).toBe(true);
  });
});

// The server marks such a row (#940), so it starts unticked however Review comes to it.
describe('a row the server says replaces a rejected card', () => {
  const replacement = (title: string, n: number) => ({ ...sure(title, n), replacesRejected: true });
  const wide = () => windowSize.mockReturnValue({ width: 750, height: 1334, scale: 2, fontScale: 1 });
  const ticked = (title: string) => screen.getByLabelText(`Add ${title}`).props.accessibilityState.checked;
  const showList = async (count: string) => {
    await press(count);
    await screen.findByLabelText('Add Brazil');
  };

  it('is a card to answer when the card was rejected before Review was opened', async () => {
    seed([replacement('Brazil', 2)]);
    await open();

    await onCard(/Brazil/);
  });

  it('starts unticked in the list when the card was rejected before Review was opened, beside a sure row that stays ticked', async () => {
    seed([sure('Alien', 1), replacement('Brazil', 2)]);
    wide();
    await open();

    await showList('2 items ready. Show them');

    expect(ticked('Brazil')).toBe(false);
    expect(ticked('Alien')).toBe(true);
    expect(screen.getByLabelText('Add 1 item')).toBeTruthy();
  });

  it('starts unticked when Review was closed before the fetch landed', async () => {
    const [shown, phone] = [sure('Alien', 1), { ...sure('Brazil', 2), decision: 'rejected' as const }];
    seed([shown, phone]);
    wide();
    const first = await open();
    let answer: () => Promise<void> = async () => undefined;
    onDecision(() => {
      Object.assign(onServer(phone.id), { decision: 'undecided', replacesRejected: true, changeSeq: ++session().seq });
      answer = holdNextFetch();
    });
    await press('1 item ready. Show it');
    await press('Details for Alien');
    await press('More copies');
    await act(async () => void first.unmount());
    await answer();
    useCardsStore.getState().reset(); // the app was closed

    await open();
    await showList('2 items ready. Show them');

    expect(ticked('Brazil')).toBe(false);
  });

  it('starts unticked when the fetch after the decision fails, and another cover’s row stays ticked', async () => {
    const [shown, other] = [sure('Alien', 1), sure('Cube', 3)];
    seed([shown, other]);
    wide();
    await open();
    onDecision(() => server.use(http.get(SNAPSHOT, () => new HttpResponse(null, { status: 500 }), { once: true })));
    await press('2 items ready. Show them');
    await press('Details for Alien');
    await press('More copies');

    await act(async () => void useCardsStore.getState().merge([{ ...replacement('Brazil', 2), changeSeq: 300 }]));

    expect(ticked('Brazil')).toBe(false);
    expect(ticked('Cube')).toBe(true);
  });

  it('keeps the tick the person gives it, and Add takes it', async () => {
    const phone = replacement('Brazil', 2);
    seed([sure('Alien', 1), phone]);
    wide();
    await open();
    await showList('2 items ready. Show them');

    await press('Add Brazil');
    await act(async () => void useCardsStore.getState().merge([{ ...onServer(phone.id), changeSeq: 300 }]));
    expect(ticked('Brazil')).toBe(true);
    await press('Add 2 items');

    await waitFor(() => expect(session().status).not.toBe('open'));
    expect(onServer(phone.id).decision).toBe('accepted');
  });
});

// An edition the server preselected by comparing covers is a suggestion: it is added only once the person answers the row.
describe('a pick row the server preselected an edition on', () => {
  const editions = [release(11, 'Heat', { year: 1995 }), release(12, 'Heat', { year: 1996 })];
  const preselected = () =>
    candidate({
      source: 'picture_text',
      shotKind: 'single_cover',
      resolution: 'ambiguous',
      release: editions[0],
      alternatives: editions as never,
      coverPick: { releaseId: editions[1]!.id, reason: 'cover_match' },
    });
  const wide = () => windowSize.mockReturnValue({ width: 750, height: 1334, scale: 2, fontScale: 1 });
  const arrive = async (c: CandidateDto) => {
    add(c);
    await act(async () => void useCardsStore.getState().merge([{ ...onServer(c.id) }]));
  };
  const committed = () => waitFor(() => expect(session().status).not.toBe('open'));
  const untouched = (c: CandidateDto) => {
    expect(onServer(c.id).decision).toBe('undecided');
    expect(onServer(c.id).release!.id).toBe(editions[0]!.id);
  };

  it('is offered and not added when it arrives after the end of the walk', async () => {
    const late = preselected();
    seed([row('Alien', 1)]);
    await open();
    await press('Add to collection: Alien');
    await screen.findByLabelText('Add 1 item');

    await arrive(late);

    await screen.findByLabelText('1 more to check');
    expect(screen.queryByLabelText('Add 2 items')).toBeNull();
    await press('Add 1 item');
    await committed();
    untouched(late);
  });

  it('is not counted or shown as chosen in the list, also after Review is opened again, and Add leaves it out', async () => {
    const pickRow = preselected();
    seed([sure('Alien', 1), pickRow]);
    wide();
    const first = await open();
    await screen.findByText('Pick one · 1');
    await act(async () => void first.unmount());
    useCardsStore.getState().reset();
    await open();

    await screen.findByText('Pick one · 1');
    expect(screen.getByLabelText('Select Heat (1996), DVD, Cover match').props.accessibilityState.selected).toBe(false);
    expect(screen.getByText('Cover match')).toBeTruthy();
    await press('Add 1 item');
    await committed();
    untouched(pickRow);
  });

  it('is added with the preselected edition by one tap on it in the list', async () => {
    const pickRow = preselected();
    seed([pickRow]);
    wide();
    await open();

    await press('Select Heat (1996), DVD, Cover match');
    await press('Add 1 item');

    await committed();
    expect(onServer(pickRow.id).release!.id).toBe(editions[1]!.id);
    expect(onServer(pickRow.id).decision).toBe('accepted');
  });

  it('is added with the preselected edition once its card is answered, also offline and after a restart', async () => {
    const pickRow = preselected();
    seed([pickRow]);
    const first = await open();
    server.use(http.patch(PATCH, () => HttpResponse.error(), { once: true }));
    await press('Add to collection: Heat');
    await act(async () => void first.unmount());
    useCardsStore.getState().reset();
    await open();

    await press('Add 1 item');

    await committed();
    expect(onServer(pickRow.id).release!.id).toBe(editions[1]!.id);
    expect(onServer(pickRow.id).decision).toBe('accepted');
  });

  it('keeps the scan open and offers the card when it is all the scan has', async () => {
    seed([preselected()]);
    await open();

    await screen.findByLabelText('Add to collection: Heat');
    expect(screen.queryByLabelText(/^Add \d+ items?$/)).toBeNull();
    expect(session().status).toBe('open');
  });

  it('cannot be added from the list while nobody has chosen on it', async () => {
    seed([preselected()]);
    wide();
    await open();

    await screen.findByText('Pick one · 1');
    expect(screen.getByLabelText('Add 0 items').props.accessibilityState.disabled).toBe(true);
  });
});

// The phone's copy of the scan can be behind: a lost answer, a fetch that failed, another phone. What Review says after Add is true.
describe('Add when the phone and the server may differ', () => {
  const wide = () => windowSize.mockReturnValue({ width: 750, height: 1334, scale: 2, fontScale: 1 });
  const kept = (title: string, n: number) => ({ ...sure(title, n), decision: 'accepted' as const });
  const junk = () => unfound('Junk', { shotKind: 'single_cover' });
  const committed = () => waitFor(() => expect(session().status).not.toBe('open'));
  const elsewhere = (id: string, change: Partial<CandidateDto>) => Object.assign(onServer(id), { ...change, changeSeq: ++session().seq });
  const seedThree = () => {
    seed([junk(), kept('Brazil', 2), barcode('Cube', 3)]);
    wide();
  };
  const said = async (line: string) => expect((await screen.findAllByText(line)).length).toBeGreaterThan(0);

  it('adds both rows after a discard queued offline', async () => {
    seedThree();
    await open();
    server.use(http.patch(PATCH, () => HttpResponse.error(), { once: true }));
    await press('Discard all 1 not found item');

    await press('Add 2 items');

    await committed();
    expect(reviewMock.made.get(SESSION)).toHaveLength(2);
  });

  it('adds both rows when the fetch after a discard failed', async () => {
    seedThree();
    await open();
    onDecision(() => server.use(http.get(SNAPSHOT, () => new HttpResponse(null, { status: 500 }))));
    await press('Discard all 1 not found item');

    await press('Add 2 items');

    await committed();
    expect(reviewMock.made.get(SESSION)).toHaveLength(2);
  });

  it('gets the first answer again when it was lost, for a cover row', async () => {
    seed([kept('Brazil', 2)]);
    wide();
    await open();
    reviewMock.loseNextCommitAnswer = true;
    await press('Add 1 item');

    await press('Add 1 item');

    await said('Added 1 item');
    expect(reviewMock.commits).toHaveLength(2);
    expect(new Set(reviewMock.commits.map((c) => c.key)).size).toBe(1);
    expect(reviewMock.made.get(SESSION)).toHaveLength(1);
  });

  it('leaves a rejection made on another phone standing, and says a row was left out', async () => {
    const good = kept('Brazil', 2);
    seed([good, barcode('Cube', 3)]);
    wide();
    await open();
    elsewhere(good.id, { decision: 'rejected' });

    await press('Add 2 items');

    await said('Added 1 item. 1 title was left out.');
    expect(onServer(good.id).decision).toBe('rejected');
    expect(screen.getByTestId('commit-celebration').props.accessibilityLabel).toBe('Added 1 item. 1 title was left out. Dismiss.');
  });

  it('adds the copies on screen, with nothing left out, when another phone lowered them unheard', async () => {
    const alien = { ...kept('Alien', 1), copies: 3 };
    seed([alien]);
    wide();
    await open();
    elsewhere(alien.id, { copies: 1 });

    await press('Add 1 item');

    await said('Added 3 items');
    expect(screen.queryByText(/left out/)).toBeNull();
  });

  it('counts a row that left while Add was saving a pick', async () => {
    const editions = [release(11, 'Heat', { year: 1995 }), release(12, 'Heat', { year: 1996 })];
    const pickRow = candidate({ source: 'picture_text', shotKind: 'single_cover', resolution: 'ambiguous', release: editions[0], alternatives: editions as never });
    const gone = kept('Brazil', 2);
    seed([pickRow, gone]);
    wide();
    await open();
    await press('Select Heat (1996), DVD');
    onDecision(() => {
      elsewhere(gone.id, { decision: 'rejected', skipReason: 'server_did_not_see' });
      useCardsStore.getState().skip([{ ...onServer(gone.id) }]);
    });

    await press('Add 2 items');

    await said('Added 1 item. 1 title was left out.');
  });

  /** The server's way with a key: the same key gets the first answer again, here "nothing" for the first one it sees. */
  const nothingForTheFirstKey = (meanwhile: () => void = () => undefined) => {
    let first: string | null = null;
    server.use(
      http.post('*/api/v1/scan-sessions/:id/commit', ({ request }) => {
        const key = request.headers.get('Idempotency-Key');
        if (first === null) {
          first = key;
          meanwhile();
        }
        return key === first ? HttpResponse.json({ created: 0, skipped: 1, itemIds: [] }) : undefined;
      }),
    );
  };

  it('keeps the scan when the server added nothing, and the next tap is a new request that adds it', async () => {
    seed([kept('Brazil', 2)]);
    wide();
    await open();
    nothingForTheFirstKey();

    await press('Add 1 item');

    expect(await screen.findByText('Nothing was added, and your picks are still checked.')).toBeTruthy();
    expect(screen.queryByText('Added 0 items')).toBeNull();
    expect(getTrayStore(MOCK_LIBRARY_ID).getState().sessionId).toBe(SESSION);
    await press('Add 1 item');
    await committed();
    expect(reviewMock.made.get(SESSION)).toHaveLength(1);
  });

  it('shows the scan as it is now after nothing was added, and does not claim picks that are gone', async () => {
    const good = kept('Brazil', 2);
    seed([good]);
    wide();
    await open();
    nothingForTheFirstKey(() => elsewhere(good.id, { decision: 'rejected' }));

    await press('Add 1 item');

    expect(await screen.findByText('Nothing was added.')).toBeTruthy();
    expect(screen.queryByLabelText('Add Brazil')).toBeNull();
    expect(screen.queryByText(/still checked/)).toBeNull();
  });
});

describe('a pick row Add leaves out', () => {
  const editions = [release(11, 'Heat', { year: 1995 }), release(12, 'Heat', { year: 1996 })];
  const unanswered = () => candidate({ source: 'picture_text', shotKind: 'single_cover', resolution: 'ambiguous', release: editions[0], alternatives: editions as never });
  const wide = () => windowSize.mockReturnValue({ width: 750, height: 1334, scale: 2, fontScale: 1 });

  it('is named above Add until an edition is chosen', async () => {
    seed([sure('Cube', 3), unanswered()]);
    wide();
    await open();

    expect(await screen.findByText('1 item still needs a pick. Add leaves it out.')).toBeTruthy();
    await press('Select Heat (1996), DVD');
    expect(screen.queryByText(/still needs? a pick/)).toBeNull();
  });

  it('counts them when there are several', async () => {
    seed([sure('Cube', 3), unanswered(), unanswered()]);
    wide();
    await open();

    expect(await screen.findByText('2 items still need a pick. Add leaves them out.')).toBeTruthy();
  });
});

describe('a flagged row the person has already answered for', () => {
  const wide = () => windowSize.mockReturnValue({ width: 750, height: 1334, scale: 2, fontScale: 1 });

  it('is ticked once it is accepted, whatever the flag says', async () => {
    seed([sure('Alien', 1), { ...sure('Brazil', 2), replacesRejected: true, decision: 'accepted' }]);
    wide();
    await open();

    await press('2 items ready. Show them');

    expect((await screen.findByLabelText('Add Brazil')).props.accessibilityState.checked).toBe(true);
  });
});
