// Review while the PC still reads a cover (#935): the cover has no card yet, so the screen says it is being read rather than that
// there is nothing, and Add waits, since adding closes the scan and would leave the cover behind.
import { screen } from '@testing-library/react-native';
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

  expect((await screen.findByRole('button', { name: /^Add 1 item/ })).props.accessibilityState).toMatchObject({ disabled: true });
});
