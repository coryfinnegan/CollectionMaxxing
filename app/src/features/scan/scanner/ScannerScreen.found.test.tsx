// After a shelf snap the photo stays on screen (#872): each found spine outlined, one line saying how many, and two ways on.
// Driven with the real pipeline against the mock server; the phone's reader is scripted and held so each stage can be looked at.
import { act, fireEvent, screen, waitFor } from '@testing-library/react-native';
import { AccessibilityInfo } from 'react-native';
import { setHapticDriver } from '@/lib/haptics';
import type { CandidateDto } from '@/api/generated/models';
import { candidate } from '@/features/review/testData';
import { MOCK_LIBRARY_ID } from '@/mocks/data';
import { identifyMock } from '@/mocks/identify';
import { scanMock } from '@/mocks/scan';
import { renderWithProviders } from '@/test/render';
import { DEFAULT_AUTO_SNAP_CONFIG } from '../autosnap/defaults';
import { STEADY_TEXT_VIEW } from '../autosnap/FakeFrameSignals';
import type { Resizer } from '../autosnap/snapPhoto';
import { useCardsStore } from '../cards/cardsStore';
import { stopShelfUploads } from '../pipeline/shelfUpgrade';
import { FakeShelfFiles, makeKit, readItem, readingOf, resetKit } from '../pipeline/testKit';
import { ReceiptBar } from '../tray/ReceiptBar';
import { DEV_CODES } from './devCodes';
import { ScannerScreen } from './ScannerScreen';
import { FakeScannerSource } from './ScannerSource';

const mockRouter = { push: jest.fn(), back: jest.fn(), replace: jest.fn() };
jest.mock('expo-router', () => ({ useRouter: () => mockRouter }));

const tuning = { retryMs: 20, pollMs: 20, resendMs: 40, flashMs: 50 };
const resize: Resizer = async (photo, target) => ({ uri: `${photo.uri}#resized`, width: target?.width ?? photo.width, height: target?.height ?? photo.height });

const spine = (title: string, i: number) => readItem(title, { box: { x: 0.05 + i * 0.15, y: 0.1, width: 0.1, height: 0.7 } });
const three = [spine('Dune', 0), spine('Emma', 1), spine('Ulysses', 2)];

const gate = () => {
  let release: () => void = () => undefined;
  const hold = new Promise<void>((resolve) => (release = resolve));
  return { hold, release };
};

/** Every queue a test made is stopped afterwards, so no timer outlives it. */
const kitStores: object[] = [];
const hung: (() => void)[] = [];

/** A scanner whose reader is held (so "reading" can be looked at) and whose server reader never answers (so "about" can). */
async function shelfScanner({ shelfReader = true, items = three, flashMs = 50 }: { shelfReader?: boolean; items?: ReturnType<typeof readItem>[]; flashMs?: number } = {}) {
  const kit = makeKit();
  kitStores.push(kit.store);
  const files = new FakeShelfFiles(kit.fs);
  files.enabled = shelfReader;
  // The server's read never answers while a test looks at "About N". The upload's 150 s timer must not outlive the test, so each held
  // upload is failed in afterEach (it then ends as a given-up upload and clears its timer).
  kit.deps.shelf = { ...files.shelf, shrink: () => new Promise((_, reject) => void hung.push(() => reject(new Error('the test is over')))) };
  const reading = gate();
  kit.reader.hold = reading.hold;
  kit.reader.script(readingOf(items));
  const source = new FakeScannerSource();
  await renderWithProviders(
    <ScannerScreen libraryId={MOCK_LIBRARY_ID} source={source} pipeline={kit.deps} tuning={tuning} autoSnapTuning={{ flashMs, resize }} />,
  );
  return { kit, source, readingDone: reading.release };
}

const snapId = (kit: ReturnType<typeof makeKit>) => kit.store.getState().snaps[0]!.snapId;
const shoot = () => act(async () => void fireEvent.press(screen.getByLabelText('Take picture')));
const layOut = (width = 300, height = 400) =>
  act(async () => void fireEvent(screen.getByTestId('found-photo'), 'layout', { nativeEvent: { layout: { x: 0, y: 0, width, height } } }));

beforeEach(() => {
  scanMock.reset();
  identifyMock.reset();
  useCardsStore.getState().reset();
  jest.spyOn(AccessibilityInfo, 'announceForAccessibility').mockImplementation(() => undefined);
});

afterEach(async () => {
  for (const store of kitStores.splice(0)) stopShelfUploads(store);
  for (const fail of hung.splice(0)) fail();
  await act(async () => void (await Promise.resolve()));
  resetKit();
  scanMock.reset();
  identifyMock.reset();
  jest.restoreAllMocks();
});

describe('the photo held after a shelf snap', () => {
  it('keeps the photo with "Reading the shelf…", then "About 3 found", then "5 found" once the server read lands', async () => {
    const { kit, readingDone } = await shelfScanner();
    await shoot();

    expect(await screen.findByTestId('found-photo')).toBeTruthy();
    expect(screen.getByText('Reading the shelf…')).toBeTruthy();
    expect(screen.queryByLabelText('Take picture')).toBeNull();

    await act(async () => readingDone());
    expect(await screen.findByText('About 3 found')).toBeTruthy();
    await waitFor(() => expect(kit.store.getState().snaps[0]!.shelfUpload).toBe(true)); // the server's read is on its way

    // The server's read lands: two more standing rows from this photo, and the snap leaves the shelf queue.
    const segmentId = kit.store.getState().snaps[0]!.segmentId!;
    const extra = (i: number): CandidateDto => candidate({ source: 'picture_server_model', segmentId, box: { x: 0.6 + i * 0.1, y: 0.1, w: 0.08, h: 0.7 } });
    await act(async () => {
      useCardsStore.getState().merge([extra(0), extra(1)]);
      kit.store.getState().setShelfUpload(snapId(kit), false);
    });
    expect(await screen.findByText('5 found')).toBeTruthy();
    // One Review button: the bar is hidden, and the button says what the bar's would (the session's items), not this photo's count.
    expect(screen.getAllByLabelText('Review 3 items')).toHaveLength(1);
  });

  it('outlines each found spine on the photo as the phone reads, and says nothing aloud about the outlines', async () => {
    await shelfScanner();
    await shoot();
    await screen.findByTestId('found-photo');
    await waitFor(() => expect(screen.getByTestId('found-photo')).toBeTruthy());
    await layOut();

    await waitFor(() => expect(screen.getAllByTestId('found-box', { includeHiddenElements: true })).toHaveLength(3));
    for (const box of screen.getAllByTestId('found-box', { includeHiddenElements: true })) expect(box.props.importantForAccessibility).toBe('no-hide-descendants');
  });

  it("outlines a box from the PC's reader in the soft style, never the exact one, and fills it in when it lands (#924)", async () => {
    const { kit, readingDone } = await shelfScanner();
    await shoot();
    await screen.findByTestId('found-photo');
    await act(async () => readingDone());
    await screen.findByText('About 3 found');
    await layOut();
    const segmentId = kit.store.getState().snaps[0]!.segmentId!;
    const row = candidate({ source: 'picture_server_model', segmentId });
    await act(async () => void useCardsStore.getState().merge([row]));
    expect(await screen.findByText('About 4 found')).toBeTruthy();
    // The row is there first, with no box: nothing soft yet, and the three exact outlines are as before.
    expect(screen.queryAllByTestId('found-box-soft', { includeHiddenElements: true })).toHaveLength(0);
    expect(screen.getAllByTestId('found-box', { includeHiddenElements: true })).toHaveLength(3);

    // A few seconds later the same row gains its box through the change feed.
    await act(async () => void useCardsStore.getState().merge([{ ...row, changeSeq: row.changeSeq + 1, box: { x: 0.6, y: 0.1, w: 0.08, h: 0.7 }, boxSource: 'server' }]));
    const soft = await screen.findAllByTestId('found-box-soft', { includeHiddenElements: true });
    expect(soft).toHaveLength(1);
    expect(soft[0]!.props.importantForAccessibility).toBe('no-hide-descendants');
    expect(screen.getAllByTestId('found-box', { includeHiddenElements: true })).toHaveLength(3); // exact outlines unchanged
    expect(screen.getByText('About 4 found')).toBeTruthy(); // the count does not move
  });

  it('keeps an outline from the phone-side reading exact even when its row has a box', async () => {
    const { kit, readingDone } = await shelfScanner();
    await shoot();
    await screen.findByTestId('found-photo');
    await act(async () => readingDone());
    await screen.findByText('About 3 found');
    await layOut();
    const segmentId = kit.store.getState().snaps[0]!.segmentId!;
    await act(async () => void useCardsStore.getState().merge([candidate({ source: 'picture_server_model', segmentId, box: { x: 0.6, y: 0.1, w: 0.08, h: 0.7 }, boxSource: 'rect' })]));
    expect(await screen.findAllByTestId('found-box', { includeHiddenElements: true })).toHaveLength(4);
    expect(screen.queryAllByTestId('found-box-soft', { includeHiddenElements: true })).toHaveLength(0);
  });

  it('counts a row the phone sent with no box (a wide leftover piece) but outlines only the boxed ones (#884)', async () => {
    const { readingDone } = await shelfScanner({ items: [...three, readItem('Hold On')] });
    await shoot();
    await screen.findByTestId('found-photo');
    await act(async () => readingDone());
    await screen.findByText('About 4 found');
    await layOut();
    expect(screen.getAllByTestId('found-box', { includeHiddenElements: true })).toHaveLength(3);
  });

  it('announces the count line to VoiceOver as it changes', async () => {
    const { readingDone } = await shelfScanner();
    await shoot();
    await screen.findByText('Reading the shelf…');
    await act(async () => readingDone());
    await screen.findByText('About 3 found');

    const spoken = (AccessibilityInfo.announceForAccessibility as jest.Mock).mock.calls.map((c) => c[0]);
    expect(spoken).toEqual(expect.arrayContaining(['Reading the shelf…', 'About 3 found']));
  });

  it('does not count or outline a skipped row', async () => {
    const { kit, readingDone } = await shelfScanner();
    await shoot();
    await screen.findByTestId('found-photo');
    await act(async () => readingDone());
    await screen.findByText('About 3 found');
    await layOut();
    expect(screen.getAllByTestId('found-box', { includeHiddenElements: true })).toHaveLength(3);

    const skipped = candidate({ source: 'picture_apple_model', localId: three[1]!.localId, decision: 'rejected' });
    await act(async () => useCardsStore.setState({ skipped: { [skipped.id]: skipped } }));

    expect(await screen.findByText('About 2 found')).toBeTruthy();
    expect(screen.getAllByTestId('found-box', { includeHiddenElements: true })).toHaveLength(2);
    expect(kit.store.getState().snaps[0]!.items).toHaveLength(3); // still queued: only the count and the outlines leave it out
  });

  it('counts down when the server read moves phone rows to skipped: "About 3 found", then "2 found"', async () => {
    const { kit, readingDone } = await shelfScanner();
    await shoot();
    await screen.findByTestId('found-photo');
    await act(async () => readingDone());
    await screen.findByText('About 3 found');
    await waitFor(() => expect(kit.store.getState().snaps[0]!.shelfUpload).toBe(true));
    await layOut();

    const skipped = candidate({ source: 'picture_apple_model', localId: three[2]!.localId, decision: 'rejected' });
    await act(async () => {
      useCardsStore.setState({ skipped: { [skipped.id]: skipped } });
      kit.store.getState().setShelfUpload(snapId(kit), false);
    });

    expect(await screen.findByText('2 found')).toBeTruthy();
    expect(screen.getAllByTestId('found-box', { includeHiddenElements: true })).toHaveLength(2);
  });

  it('goes from "Reading the shelf…" to "3 found", never "About", when the server has no reader', async () => {
    const { readingDone } = await shelfScanner({ shelfReader: false });
    await shoot();
    expect(await screen.findByText('Reading the shelf…')).toBeTruthy();
    await act(async () => readingDone());

    expect(await screen.findByText('3 found')).toBeTruthy();
    expect(screen.queryByText('About 3 found')).toBeNull();
  });

  it('"Keep scanning" brings the camera back at once, and the rows stay queued', async () => {
    const { kit, readingDone } = await shelfScanner();
    await shoot();
    await screen.findByText('Reading the shelf…'); // both buttons work from the first moment
    fireEvent.press(screen.getByLabelText('Keep scanning'));

    await waitFor(() => expect(screen.queryByTestId('found-photo')).toBeNull());
    expect(screen.getByLabelText('Take picture')).toBeTruthy();
    await act(async () => readingDone());
    await waitFor(() => expect(kit.store.getState().snaps[0]!.phase).toBe('read'));
    expect(kit.store.getState().snaps[0]!.items).toHaveLength(3);
    expect(screen.queryByTestId('found-photo')).toBeNull();
  });

  it('"Review 3 items" opens Review, and is the only Review button on screen', async () => {
    const { readingDone } = await shelfScanner();
    await shoot();
    await screen.findByTestId('found-photo');
    await act(async () => readingDone());
    await screen.findByText('About 3 found');

    expect(screen.getAllByLabelText(/^Review/)).toHaveLength(1);
    fireEvent.press(screen.getByLabelText('Review 3 items'));

    expect(mockRouter.push).toHaveBeenCalledWith('/review');
  });

  it('takes automatic pictures when no photo is held, not while one is, and again after "Keep scanning"', async () => {
    const kit = makeKit();
    kit.reader.hold = gate().hold; // every read stays "reading": nothing here depends on its answer
    kit.reader.script(readingOf(three), readingOf(three));
    const source = new FakeScannerSource();
    await renderWithProviders(
      <ScannerScreen
        libraryId={MOCK_LIBRARY_ID}
        source={source}
        pipeline={kit.deps}
        tuning={tuning}
        autoSnapConfig={{ ...DEFAULT_AUTO_SNAP_CONFIG, cooldownMs: 0 }}
        autoSnapTuning={{ flashMs: 50, resize }}
      />,
    );
    const viewA = { ...STEADY_TEXT_VIEW, viewHash: '0123456789abcdef' };
    const viewB = { ...STEADY_TEXT_VIEW, viewHash: 'fedcba9876543210' }; // far from A, so the cooldown ends at once
    const settle = () => act(async () => void (await new Promise((resolve) => setTimeout(resolve, 60))));
    const steadyOn = async (view: typeof viewA) => {
      await act(async () => {
        for (let i = 0; i < 3; i++) source.signals.emit(view);
      });
      await settle();
    };

    // No photo held: steady frames take a picture by themselves (an automatic one, which never freezes the screen).
    await steadyOn(viewA);
    expect(source.captures).toBe(1);
    expect(screen.queryByTestId('found-photo')).toBeNull();

    // A shutter picture holds its photo; steady frames of a new view take nothing while it is on screen.
    await shoot();
    await screen.findByTestId('found-photo');
    expect(source.captures).toBe(2);
    await steadyOn(viewB);
    expect(source.captures).toBe(2);
    expect(kit.store.getState().snaps).toHaveLength(2);

    // "Keep scanning": the camera and auto-snap are back.
    await act(async () => void fireEvent.press(screen.getByLabelText('Keep scanning')));
    await steadyOn(viewB);
    expect(source.captures).toBe(3);
  });

  it('reads no barcode behind the held photo, and reads again after "Keep scanning"', async () => {
    const { source } = await shelfScanner();
    await shoot();
    await screen.findByTestId('found-photo');

    await act(async () => source.inject([{ value: DEV_CODES.duneOwned, symbology: 'ean-13' }]));
    await act(async () => void (await new Promise((resolve) => setTimeout(resolve, 100))));
    expect(scanMock.barcodeRequests).toHaveLength(0);
    expect(Object.keys(useCardsStore.getState().byId).length).toBe(0);

    await act(async () => void fireEvent.press(screen.getByLabelText('Keep scanning')));
    await act(async () => source.inject([{ value: DEV_CODES.duneOwned, symbology: 'ean-13' }]));
    await waitFor(() => expect(scanMock.barcodeRequests.length).toBeGreaterThan(0));
  });
});

describe('what keeps the camera', () => {
  it('shows no held photo for a snap of one item, and gives the camera back when the read finds only one', async () => {
    const { readingDone } = await shelfScanner({ items: [spine('Dune', 0)] });
    await shoot();
    await act(async () => readingDone());

    await waitFor(() => expect(screen.queryByTestId('found-photo')).toBeNull());
    expect(screen.getByLabelText('Take picture')).toBeTruthy();
  });

  it('shows "Nice scan!" and buzzes for a shelf-kind snap read as one item, while its photo is held and once the camera is back', async () => {
    const ticks: string[] = [];
    setHapticDriver({ tap: () => undefined, mediumTap: () => undefined, longTap: () => undefined, tick: () => void ticks.push('tick'), success: () => undefined, wait: async () => undefined });
    try {
      const { readingDone } = await shelfScanner({ items: [spine('Dune', 0)], flashMs: 5000 });
      await shoot();
      // The photo is held while the phone reads, and the flash is drawn over it: it is not hidden (and so lost) while the photo is up.
      await screen.findByTestId('found-photo');
      expect(screen.getByText('Nice scan!')).toBeTruthy();
      expect(ticks).toContain('tick');

      await act(async () => readingDone());
      await waitFor(() => expect(screen.queryByTestId('found-photo')).toBeNull()); // one item: the camera is back...
      expect(screen.getByText('Nice scan!')).toBeTruthy(); // ...and the flash is still there
    } finally {
      setHapticDriver(null);
    }
  });

  it('shows no held photo for a cover or a barcode scan', async () => {
    const kit = makeKit();
    await renderWithProviders(<ScannerScreen libraryId={MOCK_LIBRARY_ID} source={new FakeScannerSource()} pipeline={kit.deps} tuning={tuning} />);
    for (const shotKind of ['single_cover', 'loose_item', 'barcode'] as const) {
      await act(async () => {
        kit.store.getState().addSnap({
          snapId: `snap-${shotKind}`,
          libraryId: MOCK_LIBRARY_ID,
          trigger: 'shutter',
          shotKind,
          createdAt: 1,
          thumbUri: 'file:///x.jpg',
          phase: 'reading',
          sent: false,
          items: [],
          unreadableCount: 0,
        });
      });
    }
    expect(screen.queryByTestId('found-photo')).toBeNull();
    expect(screen.getByLabelText('Take picture')).toBeTruthy();
  });
});

describe('the bar under the photo', () => {
  it('lets its line wrap instead of cutting it off mid-word', async () => {
    await renderWithProviders(
      <ReceiptBar
        online
        items={45}
        processing={14}
        problem={null}
        notice={null}
        counters={{ captured: 45, toReview: 45, owned: 3, added: 2, skipped: 0 }}
        onReview={() => undefined}
      />,
    );
    // No line limit: at 375 pt the long line ("45 items · 14 processing · 45 to review · …") wraps rather than ending in an ellipsis.
    expect(screen.getByText(/45 items · 14 processing · 45 to review/).props.numberOfLines).toBeUndefined();
  });
});
