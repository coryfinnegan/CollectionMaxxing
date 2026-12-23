// After a decision or a search on a picture row, the server may choose that photo's card again, so another row goes or appears
// (#941). The decision answers with one row only; Review fetches the rest itself, since the scanner that follows the session's
// events is not mounted under it on every path.
import { act, fireEvent, screen, waitFor } from '@testing-library/react-native';
import { http } from 'msw';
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
const PATCH = '*/api/v1/scan-sessions/:id/candidates/:cid';

const session = () => scanMock.sessions.get(SESSION)!;
const onServer = (id: string) => session().candidates.find((c) => c.id === id)!;
const seed = (rows: CandidateDto[]) =>
  scanMock.sessions.set(SESSION, { id: SESSION, libraryId: MOCK_LIBRARY_ID, seq: 100, candidates: rows, answers: new Map(), status: 'open', provisionals: [] });

const row = (title: string, n: number) =>
  candidate({ source: 'picture_text', release: release(n, title, { format: 'paperback' }), inferred: { unconfirmed: true } as never });

/** What the server does to the other rows while it takes a decision. */
const onDecision = (repick: () => void) => server.use(http.patch(PATCH, () => void repick(), { once: true }));
const hide = (id: string) => Object.assign(onServer(id), { decision: 'rejected', skipReason: 'server_did_not_see', changeSeq: ++session().seq });
const add = (r: CandidateDto) => session().candidates.push({ ...r, changeSeq: ++session().seq });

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
