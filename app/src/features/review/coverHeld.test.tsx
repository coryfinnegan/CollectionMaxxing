// Review while the PC still reads a cover (#935): the cover has no card yet, so the screen says it is being read rather than that
// there is nothing, and Add waits, since adding closes the scan and would leave the cover behind.
import { act, fireEvent, screen, waitFor } from '@testing-library/react-native';
import { AccessibilityInfo } from 'react-native';
import type { CandidateDto } from '@/api/generated/models';
import { useCardsStore } from '@/features/scan/cards/cardsStore';
import { createPipelineStore, getPipelineStore, setPipelineStore } from '@/features/scan/pipeline/pipelineStore';
import { createDiscardOutbox, setDiscardOutbox } from '@/features/scan/session/discards';
import { setSessionContextStorage } from '@/features/scan/session/sessionContext';
import { setTrayStore } from '@/features/scan/tray/storage';
import { createTrayStore, MemoryKeyValueStore } from '@/features/scan/tray/trayStore';
import { MOCK_LIBRARY_ID } from '@/mocks/data';
import { scanMock } from '@/mocks/scan';
import { reviewMock } from '@/mocks/scan-review';
import { renderWithProviders } from '@/test/render';
import { createProvisionalOutbox, setProvisionalOutbox } from './provisionals';
import { ReviewScreen } from './ReviewScreen';
import { candidate, release } from './testData';
import { createWalkStore, setWalkStore } from './walkStore';

const SESSION = 'a0000000-0000-4000-8000-000000000001';
const READING = 'Still reading 1 photo. Its finds join as they arrive.';

const cover = candidate({ source: 'picture_text', localId: 'cover-1', release: release(1, 'Dune', { format: 'paperback' }) });

const seed = (rows: CandidateDto[]) =>
  scanMock.sessions.set(SESSION, { id: SESSION, libraryId: MOCK_LIBRARY_ID, seq: 100, candidates: rows, answers: new Map(), status: 'open', provisionals: [] });

/** A cover sent to the server and waiting on its reader. */
function seedHeldCover() {
  getPipelineStore().getState().addSnap({
    snapId: 'snap-1',
    libraryId: MOCK_LIBRARY_ID,
    trigger: 'shutter',
    shotKind: 'single_cover',
    createdAt: 1,
    thumbUri: 'file:///thumb.jpg',
    phase: 'read',
    sent: true,
    sessionId: SESSION,
    shelfUpload: true,
    items: [{ localId: 'cover-1', text: 'Dune', title: 'Dune', payload: { localId: 'cover-1' } as never, candidateId: cover.id }],
    unreadableCount: 0,
  });
  useCardsStore.getState().hold('snap-1', ['cover-1']);
}

const open = () => renderWithProviders(<ReviewScreen libraryId={MOCK_LIBRARY_ID} sessionId={SESSION} onOpenResult={jest.fn()} />);

beforeEach(() => {
  scanMock.reset();
  reviewMock.reset();
  useCardsStore.getState().reset();
  setSessionContextStorage(new MemoryKeyValueStore());
  setProvisionalOutbox(createProvisionalOutbox({ storage: new MemoryKeyValueStore() }));
  setDiscardOutbox(createDiscardOutbox({ storage: new MemoryKeyValueStore() }));
  setTrayStore(createTrayStore({ storage: new MemoryKeyValueStore() }));
  setPipelineStore(createPipelineStore({ storage: new MemoryKeyValueStore() }));
  setWalkStore(createWalkStore({ storage: new MemoryKeyValueStore() }));
});
afterEach(() => {
  setSessionContextStorage(undefined);
  setProvisionalOutbox(undefined);
  setDiscardOutbox(undefined);
  setTrayStore(undefined);
  setPipelineStore(undefined);
  setWalkStore(undefined);
});

it('says the photo is being read, not that there is nothing to review', async () => {
  seed([cover]);
  seedHeldCover();
  await open();

  expect(await screen.findByText(READING)).toBeTruthy();
  expect(screen.queryByText('Nothing to review.')).toBeNull();
  expect(screen.queryByText('Dune')).toBeNull();
});

it('holds Add back while a cover has no card yet', async () => {
  const other = candidate({ release: release(2, 'Emma', { format: 'paperback' }) });
  seed([cover, other]);
  seedHeldCover();
  await open();

  expect((await screen.findByRole('button', { name: 'Add 1 item' })).props.accessibilityState).toMatchObject({ disabled: true });
});

/** A cover with nothing read on it, waiting on the server long after any hold. */
function seedWordless(sent = true, trigger: 'shutter' | 'auto' = 'shutter') {
  getPipelineStore().getState().addSnap({
    snapId: 'snap-2',
    libraryId: MOCK_LIBRARY_ID,
    trigger,
    shotKind: 'single_cover',
    createdAt: 2,
    thumbUri: 'file:///thumb.jpg',
    phase: 'read',
    sent,
    ...(sent ? { sessionId: SESSION, shelfUpload: true as const } : {}),
    items: [],
    unreadableCount: 0,
  });
}
const emma = () => candidate({ release: release(2, 'Emma', { format: 'paperback' }) });
const addButton = () => screen.findByRole('button', { name: 'Add 1 item' });

it('does not close the scan over a wordless cover being read by the server', async () => {
  seed([emma()]);
  seedWordless();
  await open();

  expect((await addButton()).props.accessibilityState).toMatchObject({ disabled: true });
  expect(screen.getByText('1 photo is still being read. Adding now leaves it out.')).toBeTruthy();
});

it('says a photo not sent yet goes into the next scan', async () => {
  seed([emma()]);
  seedWordless(false);
  await open();

  expect((await addButton()).props.accessibilityState).toMatchObject({ disabled: true });
  expect(screen.getByText("1 photo hasn't been sent yet. It goes into your next scan.")).toBeTruthy();
  expect(screen.queryByText(/leaves it out/)).toBeNull();
  expect(screen.getByRole('button', { name: 'Add 1 item without it' })).toBeTruthy();
});

it.each([true, false])('is not held back by a photo auto-snap took that shows no words (sent: %s)', async (sent) => {
  seed([emma()]);
  seedWordless(sent, 'auto');
  if (sent) useCardsStore.getState().hold('snap-2', []);
  await open();

  expect((await addButton()).props.accessibilityState).toMatchObject({ disabled: false });
  expect(screen.queryByText(/being read\. Adding|hasn't been sent/)).toBeNull();
});

it('adds without the photo when asked to', async () => {
  seed([emma()]);
  seedWordless();
  await open();

  await act(async () => void fireEvent.press(await screen.findByRole('button', { name: 'Add 1 item without it' })));

  await waitFor(() => expect(scanMock.sessions.get(SESSION)!.status).not.toBe('open'));
});

it.each([
  ['Add without it', true, 'Add 1 item without it'],
  ['the plain Add', false, 'Add 1 item'],
])('adds only the rows listed at the tap (%s)', async (_name, photo, button) => {
  const shown = emma();
  const late = candidate({ release: release(3, 'Jaws', { format: 'paperback' }) });
  seed([shown]);
  if (photo) seedWordless();
  await open();
  const add = await screen.findByRole('button', { name: button });

  await act(async () => {
    fireEvent.press(add);
    scanMock.sessions.get(SESSION)!.candidates.push(late);
    useCardsStore.getState().merge([late]);
  });
  await waitFor(() => expect(scanMock.sessions.get(SESSION)!.status).not.toBe('open'));

  expect(scanMock.sessions.get(SESSION)!.candidates.find((r) => r.id === late.id)).toMatchObject({ decision: 'undecided' });
});

it.each([
  ['unread', "1 photo couldn't be read. Move closer and snap it again."],
  ['busy', "Your library's server was busy, so 1 photo wasn't read. Snap it again."],
  ['failed', "Your library's server couldn't read 1 photo. Snap it again."],
] as const)('says a photo was lost (%s) rather than that there is nothing, until it is dismissed', async (kind, line) => {
  seed([]);
  getPipelineStore().getState().noteLost(MOCK_LIBRARY_ID, kind);
  await open();

  const chip = await screen.findByRole('button', { name: line });
  expect(screen.queryByText('Nothing to review.')).toBeNull();
  await act(async () => void fireEvent.press(chip));
  expect(await screen.findByText('Nothing to review.')).toBeTruthy();
});

it('says so to VoiceOver when a photo is being read and when its card arrives', async () => {
  const said = jest.spyOn(AccessibilityInfo, 'announceForAccessibility').mockImplementation(() => undefined);
  seed([emma()]);
  seedHeldCover();
  await open();
  await addButton();
  expect(said).toHaveBeenCalledWith(READING);

  await act(async () => {
    useCardsStore.getState().merge([cover]);
    useCardsStore.getState().release('snap-1');
  });

  expect(said).toHaveBeenCalledWith('Added to review: Dune');
  said.mockRestore();
});
