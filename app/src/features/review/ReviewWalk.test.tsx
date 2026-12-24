// Review one at a time (#833) on a phone-width screen, end to end against the mock API: the cards that need you, lit on your own
// shelf photo with a large cover; Add to collection, Skip, Fix it and Undo; the move to the next card; the end with its one Add.
import { act, fireEvent, screen, waitFor } from '@testing-library/react-native';
import { HttpResponse, http } from 'msw';
import { AccessibilityInfo, StyleSheet, useWindowDimensions } from 'react-native';
import type { CandidateDto } from '@/api/generated/models';
import { useCardsStore } from '@/features/scan/cards/cardsStore';
import { createPipelineStore, getPipelineStore, setPipelineStore } from '@/features/scan/pipeline/pipelineStore';
import { MemorySnapFiles, SnapStore, setSnapStore, type StoredSnap } from '@/features/scan/pipeline/snapStore';
import { createDiscardOutbox, setDiscardOutbox } from '@/features/scan/session/discards';
import { createSessionCountersStore, setSessionCountersStore } from '@/features/scan/session/sessionCounters';
import { setSessionContextStorage } from '@/features/scan/session/sessionContext';
import { setTrayStore } from '@/features/scan/tray/storage';
import { createTrayStore, MemoryKeyValueStore } from '@/features/scan/tray/trayStore';
import { MOCK_LIBRARY_ID } from '@/mocks/data';
import { resetItems } from '@/mocks/items';
import { scanMock } from '@/mocks/scan';
import { reviewMock } from '@/mocks/scan-review';
import { server } from '@/mocks/server';
import { clearLocalData } from '@/features/me/localData';
import { makeQueryClient, renderWithProviders } from '@/test/render';
import { createProvisionalOutbox, setProvisionalOutbox } from './provisionals';
import { ReviewScreen } from './ReviewScreen';
import { ANSWER_LOCK_MS } from './ReviewWalk';
import { BAND_HEIGHT } from './placement';
import { candidate, release } from './testData';
import { createWalkStore, getWalkStore, setWalkStore } from './walkStore';

jest.mock('react-native/Libraries/Utilities/useWindowDimensions', () => ({
  __esModule: true,
  default: jest.fn(() => ({ width: 390, height: 844, scale: 3, fontScale: 1 })),
}));
const windowSize = useWindowDimensions as unknown as jest.Mock;

const SESSION = 'a0000000-0000-4000-8000-000000000001';
const STILL = { width: 2576, height: 1932 };
const unconfirmed = { unconfirmed: true } as never;

const seed = (list: CandidateDto[]) => {
  scanMock.sessions.set(SESSION, { id: SESSION, libraryId: MOCK_LIBRARY_ID, seq: 100, candidates: list, answers: new Map(), status: 'open', provisionals: [] });
};
const onServer = (id: string) => scanMock.sessions.get(SESSION)!.candidates.find((c) => c.id === id)!;

const confident = (title = 'Dune', n = 1) => candidate({ release: release(n, title, { format: 'paperback' }) });
const serverRead = (title: string, n: number, extra: Partial<CandidateDto> = {}) =>
  candidate({ source: 'picture_text', release: release(n, title, { format: 'paperback', creators: ['A. Writer'] as never }), inferred: unconfirmed, ...extra });
const alien = [release(11, 'Alien', { year: 1979, coverUrl: 'https://art.test/alien.jpg' }), release(12, 'Aliens', { year: 1986, coverUrl: 'https://art.test/aliens.jpg' })];
const pick = (extra: Partial<CandidateDto> = {}) => candidate({ resolution: 'ambiguous', release: alien[0], alternatives: alien as never, ...extra });
const lost = (extra: Partial<CandidateDto> = {}) => candidate({ resolution: 'not_found', source: 'picture_text', rawCode: null, visibleText: 'Dune Mess', ...extra });
const owned = () => candidate({ release: release(9, 'Heat', { format: 'dvd' }), alreadyOwnedCount: 1, ownedAt: ['Shelf 2'] });

/** The photo the rows came from: the pipeline's receipt names each row; the snap store has the still and the boxes. */
function seedPhoto(items: { row: CandidateDto; box?: { x: number; y: number; width: number; height: number } }[], { still = true, snapId = 'snap-1', createdAt = 1 } = {}) {
  const pipeline = getPipelineStore();
  pipeline.getState().addSnap({
    snapId,
    libraryId: MOCK_LIBRARY_ID,
    trigger: 'shutter',
    createdAt,
    thumbUri: 'file:///thumb.jpg',
    phase: 'read',
    sent: true,
    sessionId: SESSION,
    items: items.map(({ row }, i) => ({ localId: `${snapId}-${i}`, text: 't', title: 't', payload: { localId: `${snapId}-${i}` } as never, candidateId: row.id })),
    unreadableCount: 0,
  });
  const storage = new MemoryKeyValueStore();
  const snap: StoredSnap = {
    snapId,
    createdAt,
    stillUri: `file:///${snapId}-still.jpg`,
    ...STILL,
    items: items.map(({ box }, i) => ({ localId: `${snapId}-${i}`, text: 't', ...(box ? { box } : {}) })),
  };
  storage.set('snap-store-v1', JSON.stringify(still ? [snap] : []));
  setSnapStore(new SnapStore({ files: new MemorySnapFiles(), storage }));
}
const spine = (x: number) => ({ x, y: 0.1, width: 0.05, height: 0.8 });

const open = async () => {
  const onOpenResult = jest.fn();
  await renderWithProviders(<ReviewScreen libraryId={MOCK_LIBRARY_ID} sessionId={SESSION} onOpenResult={onOpenResult} />);
  return onOpenResult;
};
/** One tap, then the answer lock lets go (a double tap is one answer), so the next tap is a deliberate one. */
const press = async (label: string | RegExp) => {
  const target = await screen.findByLabelText(label);
  await act(async () => {
    fireEvent.press(target);
  });
  await act(async () => {
    await new Promise((resolve) => setTimeout(resolve, ANSWER_LOCK_MS + 20));
  });
};
/** The match on screen, as VoiceOver reads it. */
const match = () => screen.findByTestId('match-reel');
/** Waits for the card to finish coming in: the old one slides away first. */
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
  setPipelineStore(createPipelineStore({ storage: new MemoryKeyValueStore() }));
  setSessionCountersStore(createSessionCountersStore({ storage: new MemoryKeyValueStore() }));
  setSnapStore(new SnapStore({ files: new MemorySnapFiles(), storage: new MemoryKeyValueStore() }));
  setWalkStore(createWalkStore({ storage: new MemoryKeyValueStore() }));
});

afterEach(() => {
  jest.restoreAllMocks();
  setSessionContextStorage(undefined);
  setProvisionalOutbox(undefined);
  setDiscardOutbox(undefined);
  setTrayStore(undefined);
  setPipelineStore(undefined);
  setSessionCountersStore(undefined);
  setSnapStore(undefined);
  setWalkStore(undefined);
});

describe('Review one at a time', () => {
  it('walks only the rows that need you, then the end', async () => {
    const a = serverRead('Emma', 2);
    const b = pick();
    seed([confident('Dune', 1), confident('Heat', 3), a, b]);
    await open();
    expect((await match()).props.accessibilityLabel).toBe('Emma, A. Writer, 1990, Paperback');
    expect(screen.getByText('1 of 2')).toBeTruthy();
    await press('Add to collection: Emma');
    expect(await screen.findByText('2 of 2')).toBeTruthy();
    await press('Add to collection: Alien');
    expect(await screen.findByText('2 matched by themselves.')).toBeTruthy();
    expect(screen.getByText('2 you picked.')).toBeTruthy();
    expect(screen.getByLabelText('Add 4 items')).toBeTruthy();
  });

  it('opens on the end screen when everything matched', async () => {
    seed([confident('Dune', 1), confident('Heat', 3)]);
    await open();
    expect(await screen.findByText('Nothing needed you this time.')).toBeTruthy();
    expect(screen.getByText('2 matched by themselves.')).toBeTruthy();
    expect(screen.queryByTestId('match-reel')).toBeNull();
    expect(screen.getByLabelText('Add 2 items')).toBeTruthy();
    expect(screen.getByLabelText('See all 2')).toBeTruthy();
  });

  it('walks the photo left to right: a row further left comes first', async () => {
    const right = serverRead('Right', 2);
    const left = serverRead('Left', 3);
    seed([right, left]);
    seedPhoto([{ row: right, box: spine(0.7) }, { row: left, box: spine(0.2) }]);
    await open();
    expect((await match()).props.accessibilityLabel).toMatch(/^Left/);
    expect(screen.getByLabelText('Your photo, item highlighted, 1st from left')).toBeTruthy();
  });
});

describe('the photo', () => {
  it("lights the row's box and dims the rest", async () => {
    const row = serverRead('Emma', 2);
    seed([row]);
    seedPhoto([{ row, box: spine(0.4) }]);
    await open();
    expect(await screen.findByTestId('walk-band')).toBeTruthy();
    expect(screen.getByTestId('walk-box')).toBeTruthy();
    expect(screen.queryByText("Found in this photo. The server didn't mark where.")).toBeNull();
  });

  it('shows the whole photo with nothing lit when a phone row has no box, and says only that it was found in the photo', async () => {
    const row = serverRead('Emma', 2);
    seed([row]);
    seedPhoto([{ row }]);
    await open();
    expect(await screen.findByTestId('walk-band')).toBeTruthy();
    expect(screen.queryByTestId('walk-box')).toBeNull();
    expect(screen.getByText('Found in this photo.')).toBeTruthy();
    expect(screen.queryByText("Found in this photo. The server didn't mark where.")).toBeNull();
    // The photo fills the band (center cropped): it is at least as large as the band both ways, so no bars show beside it.
    const layer = screen.getByTestId('walk-band').children[0] as unknown as { props: { style: object } };
    const image = StyleSheet.flatten(layer.props.style) as { width: number; height: number; left: number; top: number };
    expect(image.width).toBeGreaterThanOrEqual(390);
    expect(image.height).toBeGreaterThanOrEqual(BAND_HEIGHT);
    expect(image.left).toBeLessThanOrEqual(0);
    expect(image.top).toBeLessThanOrEqual(0);
  });

  const aboutBox = { x: 0.4, y: 0.1, w: 0.05, h: 0.8 };

  it('shows the PC reader\'s box in the soft style, with "About here" in place of "didn\'t mark where" (#924)', async () => {
    const row = serverRead('Emma', 2, { box: aboutBox, boxSource: 'server' });
    seed([row]);
    seedPhoto([{ row }]);
    await open();
    expect(await screen.findByTestId('walk-box-soft')).toBeTruthy();
    expect(screen.queryByTestId('walk-box')).toBeNull();
    expect(screen.getByText('About here.')).toBeTruthy();
    expect(screen.queryByText("Found in this photo. The server didn't mark where.")).toBeNull();
    expect(screen.getByLabelText('Your photo, about where this item is')).toBeTruthy();
  });

  it("keeps an exact box exact: the phone's own box and a model box are lit, not soft", async () => {
    const own = serverRead('Emma', 2);
    const model = serverRead('Dune', 3, { box: aboutBox, boxSource: 'rect' });
    seed([own, model]);
    seedPhoto([{ row: own, box: spine(0.2) }, { row: model }]);
    await open();
    await match();
    expect(screen.getByTestId('walk-box')).toBeTruthy();
    expect(screen.queryByTestId('walk-box-soft')).toBeNull();
    expect(screen.queryByText('About here.')).toBeNull();
  });

  it('keeps the sentence for a server row that has no box yet, then fills the soft box in when it lands, on the same card', async () => {
    const row = serverRead('Emma', 2);
    seed([row]);
    seedPhoto([{ row }]);
    await open();
    const reel = await match();
    expect(screen.queryByTestId('walk-box-soft')).toBeNull();
    expect(screen.getByText('Found in this photo.')).toBeTruthy();
    expect(screen.queryByText('About here.')).toBeNull();

    await act(async () => void useCardsStore.getState().merge([{ ...row, changeSeq: row.changeSeq + 1, box: aboutBox, boxSource: 'server' }]));
    expect(await screen.findByTestId('walk-box-soft')).toBeTruthy();
    expect(screen.getByText('About here.')).toBeTruthy();
    expect(screen.getByTestId('match-reel')).toBe(reel); // the card was not remounted
  });

  it('shows no band when the still is gone, or when no photo is known', async () => {
    const row = serverRead('Emma', 2);
    seed([row]);
    seedPhoto([{ row, box: spine(0.4) }], { still: false });
    await open();
    await match();
    expect(screen.queryByTestId('walk-band')).toBeNull();
    expect(screen.getByText("The photo isn't on this phone any more. The details below are still right.")).toBeTruthy();
  });

  it('draws a tall spine upright and does not turn a flat stack', async () => {
    const tall = serverRead('Tall', 2);
    const flat = serverRead('Flat', 3);
    seed([tall, flat]);
    seedPhoto([{ row: tall, box: spine(0.1) }, { row: flat, box: { x: 0.5, y: 0.6, width: 0.4, height: 0.08 } }]);
    await open();
    expect(await screen.findByTestId('spine-strip-turned')).toBeTruthy();
    expect(screen.getByLabelText('Your photo of this spine')).toBeTruthy();
    await press('Add to collection: Tall');
    expect(await screen.findByTestId('spine-strip-flat')).toBeTruthy();
  });

  it('opens the whole photo from the band', async () => {
    const row = serverRead('Emma', 2);
    seed([row]);
    seedPhoto([{ row, box: spine(0.4) }]);
    const onOpenResult = await open();
    await press(/^Your photo, item highlighted/);
    expect(onOpenResult).toHaveBeenCalledWith(expect.objectContaining({ id: row.id }));
  });
});

describe('the match', () => {
  it('centers the cover at about 55% of the width when there is no photo band', async () => {
    seed([pick()]);
    await open();
    const cover = await screen.findByLabelText('Cover of Alien');
    // 390 wide, 16 pt gutters: 358 * 0.55, under the 220 cap.
    expect(StyleSheet.flatten(cover.props.style)).toEqual(expect.objectContaining({ width: 197, height: 296 }));
  });

  it('draws the cover 120 wide beside its facts under a photo band', async () => {
    const row = pick();
    seed([row]);
    seedPhoto([{ row, box: spine(0.4) }]);
    await open();
    const cover = await screen.findByLabelText('Cover of Alien');
    expect(StyleSheet.flatten(cover.props.style)).toEqual(expect.objectContaining({ width: 120, height: 180 }));
  });

  it('shows the spine strip and the title tile for a missing cover, never an empty frame', async () => {
    const row = serverRead('Emma', 2);
    seed([row]);
    seedPhoto([{ row, box: spine(0.4) }]);
    await open();
    await match();
    expect(screen.getByTestId('match-cover')).toBeTruthy();
    expect(screen.queryByTestId('match-own-picture')).toBeNull();
    expect(screen.getByTestId('spine-strip')).toBeTruthy();
  });

  it("fills a cover shot's missing art with your own photo, captioned", async () => {
    const row = serverRead('Emma', 2);
    seed([row]);
    seedPhoto([{ row, box: { x: 0.3, y: 0.2, width: 0.3, height: 0.5 } }]);
    await open();
    expect(await screen.findByTestId('match-own-picture')).toBeTruthy();
    expect(screen.getByText('Your photo')).toBeTruthy();
  });

  it('lists the other matches under the one on screen, and tapping one stages that pick; it never adds or skips', async () => {
    const row = pick();
    seed([row, confident()]);
    await open();
    expect((await match()).props.accessibilityLabel).toBe('Alien, 1979, DVD');
    expect(screen.getByText('Other matches')).toBeTruthy();
    expect(screen.queryByText(/^Match \d of \d/)).toBeNull();
    await act(async () => {
      fireEvent.press(screen.getByLabelText('Show Aliens'));
    });
    expect((await match()).props.accessibilityLabel).toBe('Aliens, 1986, DVD');
    expect(onServer(row.id).decision).toBe('undecided');
    expect(onServer(row.id).resolution).toBe('ambiguous');
    // Staged, not added: the same card is still on screen, the first match moved down, and Add to collection names the new one.
    expect(screen.getByLabelText('Show Alien')).toBeTruthy();
    expect(screen.getByLabelText('Add to collection: Aliens')).toBeTruthy();
    await press('Add to collection: Aliens');
    await waitFor(() => expect(onServer(row.id).release?.title).toBe('Aliens'));
  });

  it('reaches every other match as a button, and shows at most two of them', async () => {
    const three = [...alien, release(13, 'Alien 3', { year: 1992 }), release(14, 'Alien Resurrection', { year: 1997 })];
    seed([candidate({ resolution: 'ambiguous', release: three[0], alternatives: three as never })]);
    await open();
    await match();
    expect(screen.getByRole('button', { name: 'Show Aliens' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Show Alien 3' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Show Alien Resurrection' })).toBeNull();
  });

  it('shows no Other matches when there is only one match', async () => {
    seed([serverRead('Emma', 2)]);
    await open();
    await match();
    expect(screen.queryByText('Other matches')).toBeNull();
  });

  it('wraps a long title inside a column with a real width, and cuts it at three lines', async () => {
    const title = 'The Extraordinarily Long and Winding Title of a Book That Would Run Straight Off the Edge of a Phone Screen';
    const row = serverRead(title, 2, { release: release(2, title, { format: 'paperback', creators: ['A. Very Long Author Name', 'Another Contributor', 'A Third One'] as never }) });
    seed([row]);
    seedPhoto([{ row, box: spine(0.4) }]);
    await open();
    await match();
    const facts = StyleSheet.flatten(screen.getByTestId('match-facts').props.style);
    expect(facts.flex).toBe(1);
    expect(facts.minWidth).toBe(0);
    expect(screen.getByText(title).props.numberOfLines).toBe(3);
    expect(screen.getByText(/A\. Very Long Author Name/).props.numberOfLines).toBe(2);
    expect(screen.getByText(/A\. Very Long Author Name/).props.ellipsizeMode ?? 'tail').toBe('tail');
  });

  it('leaves an unknown format out of the facts, and the dot with it', async () => {
    seed([serverRead('Emma', 2, { release: release(2, 'Emma', { format: 'unknown', year: 2000 }) })]);
    await open();
    expect((await match()).props.accessibilityLabel).toBe('Emma, 2000');
    expect(screen.getByText('2000')).toBeTruthy();
    expect(screen.queryByText(/Unknown/)).toBeNull();
  });

  it('shows a title tile where a match has no cover', async () => {
    const row = serverRead('Emma', 2);
    seed([row]);
    seedPhoto([{ row, box: spine(0.4) }]);
    await open();
    await match();
    expect(screen.getByTestId('match-cover')).toBeTruthy();
  });

  it('shows the progress at the left and Undo at the right, with no dot between', async () => {
    const a = serverRead('Emma', 2);
    seed([a, serverRead('Persuasion', 3)]);
    await open();
    await press('Add to collection: Emma');
    await onCard(/^Persuasion/);
    expect(screen.getByText('2 of 2')).toBeTruthy();
    expect(screen.queryByText('·')).toBeNull();
    expect(screen.getByLabelText('Undo the last answer')).toBeTruthy();
  });
});

describe('the answers', () => {
  it('accepts on the server at once with Add to collection, and counts it in Add N', async () => {
    const row = serverRead('Emma', 2);
    seed([row, confident()]);
    await open();
    await press('Add to collection: Emma');
    await waitFor(() => expect(onServer(row.id).decision).toBe('accepted'));
    expect(await screen.findByLabelText('Add 2 items')).toBeTruthy();
  });

  it('keeps an offline Add to collection in the draft, and Add still counts it', async () => {
    const row = serverRead('Emma', 2);
    seed([row, confident()]);
    await open();
    await match();
    server.use(http.patch('*/api/v1/scan-sessions/:id/candidates/:cid', () => HttpResponse.error()));
    await press('Add to collection: Emma');
    expect(await screen.findByLabelText('Add 2 items')).toBeTruthy();
    expect(onServer(row.id).decision).toBe('undecided');
  });

  it('skips with Skip, and the row can be put back', async () => {
    const row = serverRead('Emma', 2);
    seed([row, confident()]);
    await open();
    // The button reads "Skip", not only its accessibility label.
    expect(await screen.findByText('Skip')).toBeTruthy();
    await press('Skip: Emma');
    await waitFor(() => expect(onServer(row.id).decision).toBe('rejected'));
    expect(await screen.findByText('Skipped · 1')).toBeTruthy();
    await press('1 item skipped. Show it');
    expect(screen.getByText('You skipped it')).toBeTruthy();
    expect(screen.getByLabelText('Put back Emma')).toBeTruthy();
  });

  it('hides the answers while Fix it is open, and has it closed when the walk comes back to that card', async () => {
    const a = serverRead('Emma', 2);
    const b = serverRead('Persuasion', 3);
    seed([a, b]);
    await open();
    await press('Add to collection: Emma');
    await onCard(/^Persuasion/);
    await press('Fix Persuasion');
    expect(await screen.findByRole('header', { name: 'Fix it' })).toBeTruthy();
    expect(screen.queryByLabelText('Add to collection: Persuasion')).toBeNull();
    expect(screen.queryByLabelText('Skip: Persuasion')).toBeNull();
    // Undo goes back to Emma with Fix it still open on Persuasion; answering Emma again comes forward to Persuasion with it closed.
    await press('Undo the last answer');
    await onCard(/^Emma/);
    expect(screen.queryByRole('header', { name: 'Fix it' })).toBeNull();
    await press('Add to collection: Emma');
    await onCard(/^Persuasion/);
    expect(screen.queryByRole('header', { name: 'Fix it' })).toBeNull();
    expect(screen.getByLabelText('Add to collection: Persuasion')).toBeTruthy();
  });

  it('skips an owned row without rejecting it on the server: it is left out of the add, as Leave it was', async () => {
    const heat = owned();
    seed([serverRead('Emma', 2), heat]);
    await open();
    await press('Add to collection: Emma');
    expect(await screen.findByText('1 you own. Not added.')).toBeTruthy();
    await press('Check the 1 you own');
    expect(await screen.findByText('Skip')).toBeTruthy();
    await press('Skip: Heat');
    expect(await screen.findByText("That's everything that needed you.")).toBeTruthy();
    expect(onServer(heat.id).decision).toBe('undecided');
    expect(screen.queryByText(/^Skipped · /)).toBeNull();
  });

  it('opens the search and the extras with Fix it', async () => {
    const row = serverRead('Emma', 2, { visibleText: 'Emma' });
    seed([row]);
    await open();
    await press('Fix Emma');
    expect(await screen.findByRole('header', { name: 'Fix it' })).toBeTruthy();
    expect(screen.getByDisplayValue('Emma')).toBeTruthy();
    await press('More ways to fix Emma');
    expect(screen.getByLabelText('Discard Emma')).toBeTruthy();
    expect(screen.getByText('Copies')).toBeTruthy();
  });

  it('makes Search the first answer of a Not found card', async () => {
    seed([lost()]);
    await open();
    expect(await screen.findByText('Nothing in the catalog matched')).toBeTruthy();
    expect(screen.getByText('Read as “Dune Mess”')).toBeTruthy();
    await press('Search for Unknown item');
    expect(await screen.findByDisplayValue('Dune Mess')).toBeTruthy();
  });

  it('brings back the last card and its answer with Undo: the tick and the skip both go back', async () => {
    const a = serverRead('Emma', 2);
    const b = serverRead('Persuasion', 3);
    seed([a, b, confident('Dune', 1)]);
    await open();
    await press('Add to collection: Emma');
    await waitFor(() => expect(onServer(a.id).decision).toBe('accepted'));
    await onCard(/^Persuasion/);
    await press('Skip: Persuasion');
    await waitFor(() => expect(onServer(b.id).decision).toBe('rejected'));
    expect(await screen.findByLabelText('Add 2 items')).toBeTruthy();
    // Undo the skip: its PATCH puts the row back.
    await press('Undo the last answer');
    await waitFor(() => expect(onServer(b.id).decision).toBe('undecided'));
    await onCard(/^Persuasion/);
    expect(screen.getByText('2 of 2', { exact: true })).toBeTruthy();
    // Undo the add: the server hears it, and the row is not ticked any more.
    await press('Undo the last answer');
    await onCard(/^Emma/);
    expect(screen.getByText('1 of 2', { exact: true })).toBeTruthy();
    await waitFor(() => expect(onServer(a.id).decision).toBe('undecided'));
    // The same Review laid out as the list says what Add would add now: only Dune.
    windowSize.mockReturnValue({ width: 1280, height: 800, scale: 1, fontScale: 1 });
    await act(async () => {
      useCardsStore.getState().merge([{ id: a.id, changeSeq: 9999 }], { announce: false });
    });
    expect(await screen.findByLabelText('Add 1 item')).toBeTruthy();
  });

  it('gives a card with no cover and no photo a layout of its own', async () => {
    seed([serverRead('Emma', 2, { visibleText: 'EMMA AUSTEN' })]);
    await open();
    expect(await screen.findByTestId('walk-bare')).toBeTruthy();
    expect(screen.getByText('Emma')).toBeTruthy();
    expect(screen.getByText('Read as “EMMA AUSTEN”')).toBeTruthy();
    expect(screen.getByText('No photo for this one.')).toBeTruthy();
  });

  it('shows the matches and the search first in Fix it, and the rest a tap away', async () => {
    seed([pick({ visibleText: 'Alien' })]);
    await open();
    await press('Fix Alien');
    expect(await screen.findByDisplayValue('Alien')).toBeTruthy();
    expect(screen.getByText('Pick one')).toBeTruthy();
    expect(screen.queryByText('Copies')).toBeNull();
    await press('More ways to fix Alien');
    expect(screen.getByText('Copies')).toBeTruthy();
  });

  it('survives a restart at the same card, with its offline answer still counted', async () => {
    const a = serverRead('Emma', 2);
    const b = serverRead('Persuasion', 3);
    seed([a, b]);
    // What a killed app left on the phone: Emma answered offline, Persuasion on screen.
    const storage = new MemoryKeyValueStore();
    createWalkStore({ storage }).getState().update(SESSION, () => ({ order: [a.id, b.id], stack: [{ id: a.id, kind: 'accepted', prevChecked: false }], place: b.id, ended: false }));
    setWalkStore(createWalkStore({ storage }));
    await open();
    expect(await screen.findByText('2 of 2')).toBeTruthy();
    expect((await match()).props.accessibilityLabel).toMatch(/^Persuasion/);
    await press('Skip: Persuasion');
    expect(await screen.findByLabelText('Add 1 item')).toBeTruthy();
  });
});

describe('the newest photo first (#874)', () => {
  const WEEK = 7 * 24 * 60 * 60 * 1000;
  /** Two photos a week apart: the old one holds Emma and Persuasion, the new one Sanditon. Photos are seeded without a still. */
  const twoPhotos = () => {
    const emma = serverRead('Emma', 2);
    const persuasion = serverRead('Persuasion', 3);
    const sanditon = serverRead('Sanditon', 4);
    seed([emma, persuasion, sanditon]);
    seedPhoto([{ row: emma }, { row: persuasion }], { still: false, snapId: 'old', createdAt: Date.now() - WEEK });
    seedPhoto([{ row: sanditon }], { still: false, snapId: 'new', createdAt: Date.now() });
    return { emma, persuasion, sanditon };
  };
  const FROM = /^From /;

  it('walks the photo taken last first, and says where the older photo begins on its first card only', async () => {
    twoPhotos();
    await open();
    await onCard(/^Sanditon/);
    expect(screen.getByText('1 of 3')).toBeTruthy();
    expect(screen.queryByText(FROM)).toBeNull();
    await press('Skip: Sanditon');
    await onCard(/^Emma/);
    expect(screen.getByText('2 of 3')).toBeTruthy();
    expect(screen.getByText(FROM)).toBeTruthy();
    await press('Skip: Emma');
    await onCard(/^Persuasion/);
    expect(screen.getByText('3 of 3')).toBeTruthy();
    expect(screen.queryByText(FROM)).toBeNull();
  });

  it('steps back across the boundary with Undo, the caption going and coming with its card', async () => {
    twoPhotos();
    await open();
    await onCard(/^Sanditon/);
    await press('Skip: Sanditon');
    await onCard(/^Emma/);
    expect(screen.getByText(FROM)).toBeTruthy();
    await press('Undo the last answer');
    await onCard(/^Sanditon/);
    expect(screen.queryByText(FROM)).toBeNull();
    expect(screen.getByText('1 of 3')).toBeTruthy();
    await press('Skip: Sanditon');
    await onCard(/^Emma/);
    expect(screen.getByText(FROM)).toBeTruthy();
    expect(screen.getByText('2 of 3')).toBeTruthy();
  });

  it('keeps the card a walk was left on when a newer photo arrives, and walks the new photo next', async () => {
    const emma = serverRead('Emma', 2);
    const persuasion = serverRead('Persuasion', 3);
    seed([emma, persuasion]);
    seedPhoto([{ row: emma }, { row: persuasion }], { still: false, snapId: 'old', createdAt: Date.now() - WEEK });
    // What a killed app left on the phone: Emma answered, Persuasion on screen.
    const storage = new MemoryKeyValueStore();
    createWalkStore({ storage }).getState().update(SESSION, () => ({ order: [emma.id, persuasion.id], stack: [{ id: emma.id, kind: 'skipped' }], place: persuasion.id, ended: false }));
    setWalkStore(createWalkStore({ storage }));
    await open();
    await onCard(/^Persuasion/);
    expect(screen.getByText('2 of 2')).toBeTruthy();
    // A newer photo's row arrives: the card on screen does not move, and the count takes it in.
    const sanditon = serverRead('Sanditon', 4);
    await act(async () => {
      getPipelineStore().getState().addSnap({
        snapId: 'new',
        libraryId: MOCK_LIBRARY_ID,
        trigger: 'shutter',
        createdAt: Date.now(),
        thumbUri: 'file:///thumb.jpg',
        phase: 'read',
        sent: true,
        sessionId: SESSION,
        items: [{ localId: 'new-0', text: 't', title: 't', payload: { localId: 'new-0' } as never, candidateId: sanditon.id }],
        unreadableCount: 0,
      });
      useCardsStore.getState().merge([sanditon], { announce: false });
    });
    expect(await screen.findByText('2 of 3')).toBeTruthy();
    expect((await match()).props.accessibilityLabel).toMatch(/^Persuasion/);
    await press('Skip: Persuasion');
    await onCard(/^Sanditon/);
    expect(screen.getByText('3 of 3')).toBeTruthy();
  });

  /** A newer photo's row arrives while the walk is open: the phone's receipt names it, and the server's row joins the cards. */
  const arrive = async (row: CandidateDto, snapId = 'new') => {
    await act(async () => {
      getPipelineStore().getState().addSnap({
        snapId,
        libraryId: MOCK_LIBRARY_ID,
        trigger: 'shutter',
        createdAt: Date.now(),
        thumbUri: 'file:///thumb.jpg',
        phase: 'read',
        sent: true,
        sessionId: SESSION,
        items: [{ localId: `${snapId}-0`, text: 't', title: 't', payload: { localId: `${snapId}-0` } as never, candidateId: row.id }],
        unreadableCount: 0,
      });
      scanMock.sessions.get(SESSION)!.candidates.push(row);
      useCardsStore.getState().merge([row], { announce: false });
    });
  };
  const oldPhoto = () => {
    const emma = serverRead('Emma', 2);
    const persuasion = serverRead('Persuasion', 3);
    const sanditon = serverRead('Sanditon', 5);
    seed([emma, persuasion, sanditon]);
    seedPhoto([{ row: emma }, { row: persuasion }, { row: sanditon }], { still: false, snapId: 'old', createdAt: Date.now() - WEEK });
  };

  it('walks a photo that arrives while other cards are unseen right after the card on screen', async () => {
    oldPhoto();
    await open();
    await onCard(/^Emma/);
    await arrive(serverRead('Northanger', 4));
    expect(await screen.findByText('1 of 4')).toBeTruthy();
    await press('Skip: Emma');
    await onCard(/^Northanger/);
    expect(screen.getByText('2 of 4')).toBeTruthy();
  });

  it('puts the caption back on the first card to return to an older photo that a newer one split', async () => {
    oldPhoto();
    await open();
    await onCard(/^Emma/);
    expect(screen.getByText(FROM)).toBeTruthy();
    await press('Skip: Emma');
    await onCard(/^Persuasion/);
    expect(screen.queryByText(FROM)).toBeNull();
    await arrive(serverRead('Northanger', 4));
    await press('Skip: Persuasion');
    await onCard(/^Northanger/);
    expect(screen.queryByText(FROM)).toBeNull();
    await press('Skip: Northanger');
    await onCard(/^Sanditon/);
    expect(screen.getByText(FROM)).toBeTruthy();
  });

  it('keeps the card of a Check them walk on screen when a newer photo adds a matched row', async () => {
    const dune = confident('Dune', 1);
    const heat = confident('Heat', 3);
    seed([dune, heat]);
    seedPhoto([{ row: dune }, { row: heat }], { still: false, snapId: 'old', createdAt: Date.now() - WEEK });
    await open();
    await press('Check the 2 matched by themselves');
    expect(await screen.findByText('1 of 2')).toBeTruthy();
    await onCard(/^Dune/);
    await arrive(confident('Alien', 4));
    expect(await screen.findByText('1 of 3')).toBeTruthy();
    expect((await match()).props.accessibilityLabel).toMatch(/^Dune/);
    await press('Skip: Dune');
    await onCard(/^Alien/);
    expect(screen.getByText('2 of 3')).toBeTruthy();
  });
});

describe('late rows and server skips', () => {
  it('adds a late row to the end of the walk, never before the card on screen', async () => {
    const a = serverRead('Emma', 2);
    seed([a, serverRead('Persuasion', 3)]);
    await open();
    expect(await screen.findByText('1 of 2')).toBeTruthy();
    await act(async () => {
      useCardsStore.getState().merge([serverRead('Aaa first by seq', 4, { seq: 0 })], { announce: false });
    });
    expect(await screen.findByText('1 of 3')).toBeTruthy();
    expect((await match()).props.accessibilityLabel).toMatch(/^Emma/);
  });

  it('drops an unseen row the server skips, and keeps the card on screen with a line', async () => {
    const a = serverRead('Emma', 2);
    const b = serverRead('Persuasion', 3);
    const c = serverRead('Sanditon', 4);
    seed([a, b, c]);
    await open();
    expect(await screen.findByText('1 of 3')).toBeTruthy();
    await act(async () => {
      useCardsStore.getState().skip([{ ...b, decision: 'rejected', skipReason: 'server_did_not_see', changeSeq: 500 }]);
    });
    expect(await screen.findByText('1 of 2')).toBeTruthy();
    await act(async () => {
      useCardsStore.getState().skip([{ ...a, decision: 'rejected', skipReason: 'server_did_not_see', changeSeq: 501 }]);
    });
    expect(await screen.findByText('The server read this shelf differently')).toBeTruthy();
    expect((await match()).props.accessibilityLabel).toMatch(/^Emma/);
    // Add to collection overrides the skip.
    await press('Add to collection: Emma');
    await waitFor(() => expect(onServer(a.id).decision).toBe('accepted'));
    await onCard(/^Sanditon/);
  });
});

describe('an answer the server could not take', () => {
  it('adds a card the server skipped and you added offline: the add wins at Add', async () => {
    const a = serverRead('Emma', 2);
    const b = serverRead('Persuasion', 3);
    seed([a, b]);
    await open();
    await match();
    onServer(a.id).decision = 'rejected';
    await act(async () => {
      useCardsStore.getState().skip([{ ...a, decision: 'rejected', skipReason: 'server_did_not_see', changeSeq: 501 }]);
    });
    expect(await screen.findByText('The server read this shelf differently')).toBeTruthy();
    server.use(http.patch('*/api/v1/scan-sessions/:id/candidates/:cid', () => HttpResponse.error()));
    await press('Add to collection: Emma');
    await onCard(/^Persuasion/);
    server.resetHandlers();
    await press('Add to collection: Persuasion');
    expect(await screen.findByLabelText('Add 2 items')).toBeTruthy();
    await press('Add 2 items');
    expect(await screen.findByText('Added 2 items')).toBeTruthy();
    expect(onServer(a.id).createdItemId).toBeTruthy();
  });
});

describe('the end', () => {
  it('leaves out of Check them the rows you already added on the walk', async () => {
    seed([serverRead('Emma', 2), confident('Dune', 1)]);
    await open();
    await press('Add to collection: Emma');
    expect(await screen.findByText('1 matched by itself.')).toBeTruthy();
    await press('Check the 1 matched by itself');
    expect((await match()).props.accessibilityLabel).toMatch(/^Dune/);
    await press('Add to collection: Dune');
    expect(await screen.findByText('1 matched by itself.')).toBeTruthy();
    expect(screen.queryByTestId('match-reel')).toBeNull();
  });

  it('forgets the walk once its scan is added', async () => {
    seed([confident('Dune', 1), serverRead('Emma', 2)]);
    await open();
    await press('Add to collection: Emma');
    await screen.findByLabelText('Add 2 items');
    expect(getWalkStore().getState().walks[SESSION]).toBeDefined();
    await press('Add 2 items');
    expect(await screen.findByText('Added 2 items')).toBeTruthy();
    expect(getWalkStore().getState().walks[SESSION]).toBeUndefined();
  });

  it('wipes every walk at sign-out', async () => {
    getWalkStore().getState().update(SESSION, (w) => ({ ...w, order: ['x'] }));
    await clearLocalData(makeQueryClient());
    expect(getWalkStore().getState().walks).toEqual({});
  });

  it('walks the confident rows with Check them', async () => {
    const a = confident('Dune', 1);
    const b = confident('Heat', 3);
    seed([a, b]);
    await open();
    await press('Check the 2 matched by themselves');
    expect(await screen.findByText('1 of 2')).toBeTruthy();
    await press('Skip: Dune');
    expect(await screen.findByText('2 of 2')).toBeTruthy();
    await onCard(/^Heat/);
    await press('Add to collection: Heat');
    expect(await screen.findByText('1 matched by itself.')).toBeTruthy();
    expect(screen.getByLabelText('Add 1 item')).toBeTruthy();
  });

  it('never adds the rows you own unless asked', async () => {
    seed([owned(), confident()]);
    await open();
    expect(await screen.findByText('1 you own. Not added.')).toBeTruthy();
    expect(screen.getByLabelText('Add 1 item')).toBeTruthy();
    await press('Check the 1 you own');
    await press('Add another copy of Heat');
    expect(await screen.findByLabelText('Add 2 items')).toBeTruthy();
  });

  it('lets you stop checking at any time', async () => {
    seed([confident('Dune', 1), confident('Heat', 3)]);
    await open();
    await press('Check the 2 matched by themselves');
    await press('Stop checking');
    expect(await screen.findByText('2 matched by themselves.')).toBeTruthy();
  });

  it('opens the whole list with See all', async () => {
    seed([confident('Dune', 1), serverRead('Emma', 2)]);
    await open();
    await match();
    await press('Skip: Emma');
    await press('See all 1');
    expect(await screen.findByText('Ready · 1')).toBeTruthy();
    await press('Back to one at a time');
    expect(await screen.findByText('1 matched by itself.')).toBeTruthy();
  });
});

describe('motion and access', () => {
  it('swaps cards without sliding under Reduce Motion', async () => {
    jest.spyOn(AccessibilityInfo, 'isReduceMotionEnabled').mockResolvedValue(true);
    seed([serverRead('Emma', 2), serverRead('Persuasion', 3)]);
    await open();
    await match();
    await act(async () => {
      fireEvent.press(screen.getByLabelText('Add to collection: Emma'));
    });
    // No slide: the next card is there in the same frame.
    expect(screen.getByTestId('match-reel').props.accessibilityLabel).toMatch(/^Persuasion/);
  });

  it('takes a double tap on Add to collection as one answer under Reduce Motion: the next card is never added unseen', async () => {
    jest.spyOn(AccessibilityInfo, 'isReduceMotionEnabled').mockResolvedValue(true);
    const a = serverRead('Emma', 2);
    const b = serverRead('Persuasion', 3);
    seed([a, b]);
    await open();
    await match();
    await act(async () => {
      fireEvent.press(screen.getByLabelText(/^Add to collection: /));
    });
    await act(async () => {
      fireEvent.press(screen.getByLabelText(/^Add to collection: /));
    });
    await waitFor(() => expect(onServer(a.id).decision).toBe('accepted'));
    expect(screen.getByTestId('match-reel').props.accessibilityLabel).toMatch(/^Persuasion/);
    expect(onServer(b.id).decision).toBe('undecided');
    // The lock always lets go: a deliberate tap a moment later answers the next card.
    await act(async () => {
      await new Promise((r) => setTimeout(r, 400));
    });
    await press('Add to collection: Persuasion');
    await waitFor(() => expect(onServer(b.id).decision).toBe('accepted'));
  });

  it('holds the answers while a card moves', async () => {
    jest.spyOn(AccessibilityInfo, 'isReduceMotionEnabled').mockResolvedValue(false);
    const a = serverRead('Emma', 2);
    const b = serverRead('Persuasion', 3);
    seed([a, b]);
    await open();
    await match();
    await act(async () => {
      fireEvent.press(screen.getByLabelText('Add to collection: Emma'));
    });
    expect(screen.getByLabelText('Add to collection: Emma').props.accessibilityState).toEqual(expect.objectContaining({ disabled: true }));
    expect(screen.getByLabelText('Skip: Emma').props.accessibilityState).toEqual(expect.objectContaining({ disabled: true }));
    await onCard(/^Persuasion/);
    expect(onServer(b.id).decision).toBe('undecided');
  });

  it('slides the old card away before the next one comes in', async () => {
    jest.spyOn(AccessibilityInfo, 'isReduceMotionEnabled').mockResolvedValue(false);
    seed([serverRead('Emma', 2), serverRead('Persuasion', 3)]);
    await open();
    await match();
    await act(async () => {
      fireEvent.press(screen.getByLabelText('Add to collection: Emma'));
    });
    expect(screen.getByTestId('match-reel').props.accessibilityLabel).toMatch(/^Emma/);
    await waitFor(() => expect(screen.getByTestId('match-reel').props.accessibilityLabel).toMatch(/^Persuasion/));
  });

  it('lets VoiceOver hear the progress and the match, and moves focus to the match on each card', async () => {
    const focus = jest.spyOn(AccessibilityInfo, 'sendAccessibilityEvent');
    seed([serverRead('Emma', 2), serverRead('Persuasion', 3)]);
    await open();
    await match();
    expect(screen.getByText('1 of 2').props.accessibilityLiveRegion).toBe('polite');
    const before = focus.mock.calls.length;
    expect(before).toBeGreaterThan(0);
    await press('Add to collection: Emma');
    await waitFor(() => expect(screen.getByTestId('match-reel').props.accessibilityLabel).toMatch(/^Persuasion/));
    await waitFor(() => expect(focus.mock.calls.length).toBeGreaterThan(before));
    expect(focus.mock.calls.at(-1)?.[1]).toBe('focus');
  });

  it('keeps the list on a wide screen', async () => {
    windowSize.mockReturnValue({ width: 1280, height: 800, scale: 1, fontScale: 1 });
    seed([serverRead('Emma', 2), confident()]);
    await open();
    expect(await screen.findByText('Ready · 2')).toBeTruthy();
    expect(screen.queryByTestId('match-reel')).toBeNull();
  });
});

describe("the walk card's copies follow the list's rule", () => {
  const tap = async (label: string | RegExp) => {
    const target = await screen.findByLabelText(label);
    await act(async () => void fireEvent.press(target));
  };
  const settle = () => act(async () => void (await new Promise((resolve) => setTimeout(resolve, 100))));
  /** A card with its details open, and every change of copies held until the test lets it through. */
  const openDetails = async () => {
    // Numbered below the mock session's own sequence, so each answer of the mock is newer than the row.
    const row = serverRead('Emma', 2, { seq: 1, changeSeq: 1 });
    seed([row]);
    await open();
    await tap(/^Fix Emma/);
    await tap(/^More ways to fix/);
    let release: (fails: boolean) => void = () => undefined;
    const held = new Promise<boolean>((resolve) => (release = resolve));
    server.use(
      http.patch('*/api/v1/scan-sessions/:id/candidates/:cid', async ({ request }) => {
        const { copies } = (await request.clone().json()) as { copies?: number };
        if (copies === undefined) return undefined;
        return (await held) ? HttpResponse.error() : undefined;
      }),
    );
    return async (fails = false) => {
      release(fails);
      await settle();
    };
  };

  it('counts quick taps at once, before any answer', async () => {
    const answer = await openDetails();

    await tap('More copies');
    await tap('More copies');

    expect(screen.getByText('3')).toBeTruthy();
    await answer();
    expect(screen.getByText('3')).toBeTruthy();
  });

  it('goes back to the last known number when the change fails', async () => {
    const answer = await openDetails();
    await tap('More copies');
    expect(screen.getByText('2')).toBeTruthy();

    await answer(true);

    expect(screen.queryByText('2')).toBeNull();
    expect(screen.getByText('1')).toBeTruthy();
  });
});
