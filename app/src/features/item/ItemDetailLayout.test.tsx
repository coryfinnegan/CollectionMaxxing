// The item view (#896): a header band, one action row of at most two buttons, "Your copy" as plain rows, the copies, and a
// More sheet for the rare actions, with Delete asking first.
import { fireEvent, screen, waitFor, within } from '@testing-library/react-native';
import { HttpResponse, http } from 'msw';
import { mockMe } from '@/mocks/data';
import { itemsState, resetItems } from '@/mocks/items';
import { server } from '@/mocks/server';
import { localDateString } from '@/lib/dates';
import { renderWithProviders } from '@/test/render';
import { ItemDetailScreen } from './ItemDetailScreen';
import { useUndoStore } from './useItem';

const mockRouter = { push: jest.fn(), back: jest.fn(), replace: jest.fn(), canGoBack: jest.fn(() => true) };
jest.mock('expo-router', () => ({
  useRouter: () => mockRouter,
  useLocalSearchParams: () => ({}),
}));

const entryOf = (title: string) => itemsState.entries.find((e) => e.work.title === title)!;

type Sent = { ifMatch: string | null; body: unknown };
let sent: Promise<Sent>[] = [];
const patches = () => Promise.all(sent);

beforeEach(() => {
  resetItems();
  useUndoStore.setState({ deleted: null });
  mockRouter.push.mockClear();
  mockRouter.back.mockClear();
  sent = [];
  server.events.on('request:start', ({ request }) => {
    if (request.method === 'PATCH') {
      sent.push(request.clone().json().then((body) => ({ ifMatch: request.headers.get('If-Match'), body })));
    }
  });
});
afterEach(() => server.events.removeAllListeners());

const asViewer = () =>
  server.use(http.get('*/api/v1/me', () => HttpResponse.json({ ...mockMe(), memberships: [{ ...mockMe().memberships[0]!, role: 'viewer' }] })));

async function openItem(title: string) {
  await renderWithProviders(<ItemDetailScreen id={entryOf(title).item.id} />);
  await screen.findByText('Status');
}

/** Every button that is not inside a sheet, by its label. */
const buttonLabels = () => screen.getAllByRole('button').map((b) => b.props.accessibilityLabel as string);

describe('the action row', () => {
  it('shows an owned item exactly two buttons, Edit and Lend it, and More holds the rest', async () => {
    await openItem('Dune');
    await screen.findByLabelText('More');

    expect(buttonLabels().filter((l) => ['Edit', 'Lend it', 'I got it', 'Found it', 'Got it back'].includes(l))).toEqual(['Edit', 'Lend it']);

    await fireEvent.press(screen.getByLabelText('More'));
    for (const label of ['Mark as missing', 'Sold or gave it away', 'Delete']) expect(screen.getByLabelText(label)).toBeTruthy();
  });

  it('puts the move that fits first and Edit second on a wishlist item, with no Location row and no copies', async () => {
    await openItem('Blade Runner');

    const row = buttonLabels().filter((l) => ['I got it', 'Edit', 'Lend it'].includes(l));
    expect(row).toEqual(['I got it', 'Edit']);
    expect(screen.queryByText('Location')).toBeNull();
    expect(screen.queryByText('Also in your library')).toBeNull();
  });

  it('puts Got it back first on a sold item', async () => {
    await openItem('Tetris');

    expect(buttonLabels().filter((l) => ['Got it back', 'Edit'].includes(l))).toEqual(['Got it back', 'Edit']);
  });

  it('shows a viewer the facts and no actions at all, not even More', async () => {
    asViewer();
    await openItem('Dune');
    await waitFor(() => expect(screen.queryByLabelText('Edit')).toBeNull());

    for (const label of ['Edit', 'Lend it', 'More', 'Delete']) expect(screen.queryByLabelText(label)).toBeNull();
    expect(screen.getByText('Owned')).toBeTruthy();
  });
});

describe('Lend it', () => {
  it('asks who, and saves the lent status with the name without opening the edit form', async () => {
    await openItem('Dune');

    await fireEvent.press(await screen.findByLabelText('Lend it'));
    await fireEvent.changeText(screen.getByLabelText('Lent to'), ' Sam ');
    await fireEvent.press(screen.getByLabelText('Lend it'));

    await waitFor(() => expect(entryOf('Dune').item.status).toBe('lent'));
    const [patch] = await patches();
    expect(patch.ifMatch).toBe('"v1"');
    expect(patch.body).toEqual({ status: 'lent', lentTo: 'Sam', lentOn: localDateString() });
    expect(mockRouter.push).not.toHaveBeenCalled();
    expect(await screen.findByText('Lent to Sam')).toBeTruthy();
  });

  it('will not lend without a name', async () => {
    await openItem('Dune');

    await fireEvent.press(await screen.findByLabelText('Lend it'));
    await fireEvent.press(screen.getByLabelText('Lend it'));

    expect(await screen.findByText('Say who has it.')).toBeTruthy();
    expect(await patches()).toEqual([]);
    expect(entryOf('Dune').item.status).toBe('owned');
  });

  it('can be closed without lending', async () => {
    await openItem('Dune');
    await fireEvent.press(await screen.findByLabelText('Lend it'));

    await fireEvent.press(screen.getByLabelText('Close Lend it'));

    expect(screen.queryByLabelText('Lent to')).toBeNull();
    expect(await patches()).toEqual([]);
  });

  it('Undo takes the lend back', async () => {
    await openItem('Dune');
    await fireEvent.press(await screen.findByLabelText('Lend it'));
    await fireEvent.changeText(screen.getByLabelText('Lent to'), 'Sam');
    await fireEvent.press(screen.getByLabelText('Lend it'));
    await screen.findByText('Lent to Sam');

    await fireEvent.press(screen.getByLabelText('Undo'));

    await waitFor(() => expect(entryOf('Dune').item.status).toBe('owned'));
  });
});

describe('Delete', () => {
  it('asks first, and Keep it deletes nothing', async () => {
    await openItem('Dune');
    await fireEvent.press(await screen.findByLabelText('More'));
    await fireEvent.press(screen.getByLabelText('Delete'));

    expect(screen.getByText('Delete Dune?')).toBeTruthy();
    expect(entryOf('Dune').item.deletedAt).toBeNull();
    await fireEvent.press(screen.getByLabelText('Keep it'));

    expect(screen.queryByText('Delete Dune?')).toBeNull();
    expect(entryOf('Dune').item.deletedAt).toBeNull();
    expect(mockRouter.back).not.toHaveBeenCalled();
  });

  it('deletes on Delete, and Undo brings it back', async () => {
    await openItem('Dune');
    await fireEvent.press(await screen.findByLabelText('More'));
    await fireEvent.press(screen.getByLabelText('Delete'));
    await fireEvent.press(screen.getByLabelText('Delete'));

    await waitFor(() => expect(mockRouter.back).toHaveBeenCalled());
    expect(entryOf('Dune').item.deletedAt).not.toBeNull();
    expect(useUndoStore.getState().deleted?.title).toBe('Dune');
  });

  it('Undo brings the deleted item back', async () => {
    mockRouter.canGoBack.mockReturnValue(false); // the screen stays up, so its Undo snackbar is on screen
    await openItem('Dune');
    await fireEvent.press(await screen.findByLabelText('More'));
    await fireEvent.press(screen.getByLabelText('Delete'));
    await fireEvent.press(screen.getByLabelText('Delete'));
    await waitFor(() => expect(entryOf('Dune').item.deletedAt).not.toBeNull());

    await fireEvent.press(await screen.findByLabelText('Undo'));

    await waitFor(() => expect(entryOf('Dune').item.deletedAt).toBeNull());
    expect(useUndoStore.getState().deleted).toBeNull();
  });
});

describe('the header band', () => {
  it('with no cover shows the placeholder band, the title and the facts line, and no creators line', async () => {
    await openItem('The Matrix');

    expect(screen.getByTestId('Detail header')).toBeTruthy();
    expect(screen.getAllByText('The Matrix').length).toBeGreaterThan(0);
    expect(screen.getByText('DVD · 1999')).toBeTruthy();
    expect(screen.queryByText('The Wachowskis')).toBeNull();
  });

  it('shows the creators under the cover, with the title and the facts line', async () => {
    entryOf('The Matrix').work.creators = ['The Wachowskis', 'Joel Silver'];
    await openItem('The Matrix');

    expect(screen.getByText('The Wachowskis, Joel Silver')).toBeTruthy();
    expect(screen.getByText('DVD · 1999')).toBeTruthy();
    expect(screen.getAllByText('The Matrix').length).toBeGreaterThan(0);
  });
});

describe('Your copy', () => {
  it('leaves out a row with nothing set', async () => {
    await openItem('Dune');

    expect(screen.getByText('Status')).toBeTruthy();
    for (const label of ['Condition', 'Completeness', 'Acquired', 'Lent to', 'Tags', 'Notes']) expect(screen.queryByText(label)).toBeNull();
    expect(screen.queryByText('Not set')).toBeNull();
  });

  it('shows the rows that are set', async () => {
    const dune = entryOf('Dune').item;
    dune.condition = 'mint';
    dune.acquiredOn = '2024-06-03';
    dune.notes = 'Signed';
    await openItem('Dune');

    expect(screen.getByText('Mint')).toBeTruthy();
    expect(screen.getByText('2024-06-03')).toBeTruthy();
    expect(screen.getByText('Signed')).toBeTruthy();
  });

  it('shows Lent to on a lent item', async () => {
    await openItem('GoldenEye 007');

    expect(screen.getByText('Lent to')).toBeTruthy();
    expect(screen.getByText('Sam')).toBeTruthy();
  });

  it('shows Completeness for a game and never for a film', async () => {
    entryOf('Super Mario 64').item.completeness = 'complete';
    await openItem('Super Mario 64');
    expect(screen.getByText('Completeness')).toBeTruthy();
    expect(screen.getByText('Complete')).toBeTruthy();
  });

  it('never shows Completeness on a film', async () => {
    entryOf('The Matrix').item.completeness = 'complete';
    await openItem('The Matrix');

    expect(screen.queryByText('Completeness')).toBeNull();
  });

  it('shows the tags an item has', async () => {
    entryOf('Dune').item.tagIds = ['f0000000-0000-4000-8000-000000000001', 'f0000000-0000-4000-8000-000000000002'];
    await openItem('Dune');

    expect(await screen.findByText('Tags')).toBeTruthy();
    expect(await screen.findByText('Favorites')).toBeTruthy();
    expect(screen.getByText('To lend')).toBeTruthy();
  });

  it('opens the Move sheet from the Location row, and moving still works', async () => {
    await openItem('Dune');

    await fireEvent.press(await screen.findByRole('button', { name: /Location/ }));
    expect(screen.getByText('Move to')).toBeTruthy();
    await fireEvent.press(await screen.findByLabelText('Shelf 1'));

    await waitFor(() => expect(entryOf('Dune').item.locationId).toBe('a0000000-0000-4000-8000-000000000002'));
    expect((await patches())[0]!.ifMatch).toBe('"v1"');
  });

  it('shows the format once', async () => {
    await openItem('The Matrix');

    expect(screen.getAllByText(/DVD/)).toHaveLength(1);
    expect(screen.queryByText(/Movies/)).toBeNull();
  });
});

describe('the copies', () => {
  it('names the other copies under their own heading', async () => {
    const dune = entryOf('Dune');
    itemsState.entries.push({ ...dune, item: { ...dune.item, id: 'c0000000-0000-4000-8000-999999999998' } });
    await openItem('Dune');

    expect(await screen.findByText('Also in your library')).toBeTruthy();
    expect(screen.getByText('2 copies of this work')).toBeTruthy();
    const copies = within(screen.getByTestId('Other copies'));
    await fireEvent.press(copies.getAllByRole('button')[0]!);
    expect(mockRouter.push).toHaveBeenCalledWith('/item/c0000000-0000-4000-8000-999999999998');
  });
});
