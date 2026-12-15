// The Edition group of the edit form (#905): format, platform and edition, saved through :rematch before the item PATCH.
import { act, fireEvent, screen, waitFor } from '@testing-library/react-native';
import { HttpResponse, http } from 'msw';
import type { ReleaseFormat } from '@/api/generated/models';
import { itemsState, resetItems } from '@/mocks/items';
import { server } from '@/mocks/server';
import { renderWithProviders } from '@/test/render';
import { ItemDetailScreen } from './ItemDetailScreen';
import { ItemEditScreen } from './ItemEditScreen';
import { useSavedNote } from './useItem';

const mockRouter = { push: jest.fn(), back: jest.fn(), replace: jest.fn(), canGoBack: jest.fn(() => true) };
jest.mock('expo-router', () => ({
  useRouter: () => mockRouter,
  useLocalSearchParams: () => ({ id: 'c0000000-0000-4000-8000-000000000001' }),
}));

const MATRIX = 'c0000000-0000-4000-8000-000000000001'; // a film on DVD
const DUNE = 'c0000000-0000-4000-8000-000000000003'; // a book
const MARIO = 'c0000000-0000-4000-8000-000000000004'; // a game, Nintendo 64
const entry = (id = MATRIX) => itemsState.entries.find((e) => e.item.id === id)!;

type Call = { method: 'rematch' | 'patch'; ifMatch: string | null; body: Record<string, unknown> };
let calls: Call[] = [];
let pending: Promise<void>[] = [];
/** What the next rematch answers: a problem code, or the item with `otherCopiesOnRelease`. */
let refuse: { status: number; code?: string } | null = null;
let otherCopies: number | null = null;

const problem = ({ status, code }: { status: number; code?: string }) =>
  HttpResponse.json({ title: 'Nope', status, ...(code ? { code } : {}) }, { status, headers: { 'Content-Type': 'application/problem+json' } });

beforeEach(() => {
  resetItems();
  useSavedNote.setState({ note: null });
  calls = [];
  pending = [];
  refuse = null;
  otherCopies = null;
  mockRouter.back.mockClear();
  mockRouter.canGoBack.mockReturnValue(true);
  server.events.on('request:start', ({ request }) => {
    const path = new URL(request.url).pathname;
    const method = request.method === 'PATCH' ? 'patch' : request.method === 'POST' && path.endsWith(':rematch') ? 'rematch' : null;
    if (!method) return;
    const clone = request.clone();
    const ifMatch = request.headers.get('If-Match');
    pending.push(clone.json().then((body) => void calls.push({ method, ifMatch, body })));
  });
  // The server's rematch for a format, platform or edition (#901): the item moves to the matching release, the verified mark resets.
  server.use(
    http.post(/\/items\/([^/]+):rematch$/, async ({ request }) => {
      const id = new URL(request.url).pathname.split('/').pop()!.replace(':rematch', '');
      const e = entry(id);
      if (request.headers.get('If-Match') !== `"v${e.version}"`) return problem({ status: 412 });
      if (refuse) return problem(refuse);
      const body = (await request.json()) as { format?: ReleaseFormat; platform?: string; edition?: string };
      if (body.format) e.release.format = body.format;
      if (body.platform) e.release.platform = { id: `p-${body.platform}`, name: body.platform, shortName: body.platform, manufacturer: null };
      if (body.edition !== undefined) e.release.edition = body.edition.trim() || null;
      e.item.editionVerified = false;
      e.version += 1;
      return HttpResponse.json({ ...e.item, otherCopiesOnRelease: otherCopies }, { headers: { ETag: `"v${e.version}"` } });
    }),
  );
});
afterEach(() => server.events.removeAllListeners());

const sent = async () => {
  await Promise.all(pending);
  return calls;
};
const press = async (label: string) => fireEvent.press(await screen.findByLabelText(label));
const open = async (id = MATRIX) => {
  await renderWithProviders(<ItemEditScreen id={id} />);
  await screen.findByLabelText('Notes');
};

describe('the Edition group', () => {
  it('offers a film the video formats and no cartridge, with the current one chosen', async () => {
    await open();
    expect(screen.getByLabelText('Edition')).toBeTruthy();
    for (const label of ['VHS', 'Betamax', 'LaserDisc', 'DVD', 'Blu-ray', '4K Blu-ray']) expect(screen.getByLabelText(`Format ${label}`)).toBeTruthy();
    expect(screen.queryByLabelText('Format Cartridge')).toBeNull();
    expect(screen.queryByLabelText('Format Paperback')).toBeNull();
    expect(screen.getByLabelText('Format DVD').props.accessibilityState).toMatchObject({ selected: true });
    expect(screen.getByLabelText('Format VHS').props.accessibilityState).toMatchObject({ selected: false });
    expect(screen.queryByLabelText('Platform Nintendo 64')).toBeNull();
  });

  it('comes first in the form', async () => {
    await open();
    const labels = screen.getAllByText(/^(Format|Status|Condition|Location|Notes)$/).map((n) => n.props.children);
    expect(labels.slice(0, 2)).toEqual(['Format', 'Status']);
  });

  it('offers a game its formats and the platforms, with the current ones chosen', async () => {
    await open(MARIO);
    expect(screen.getByLabelText('Format Cartridge').props.accessibilityState).toMatchObject({ selected: true });
    expect(screen.getByLabelText('Format Game disc')).toBeTruthy();
    expect(screen.queryByLabelText('Format DVD')).toBeNull();
    expect((await screen.findByLabelText('Platform Nintendo 64')).props.accessibilityState).toMatchObject({ selected: true });
    expect(screen.getByLabelText('Platform Game Boy')).toBeTruthy();
  });

  it('offers a book its formats and no platform', async () => {
    await open(DUNE);
    expect(screen.getByLabelText('Format Paperback').props.accessibilityState).toMatchObject({ selected: true });
    expect(screen.getByLabelText('Format Hardcover')).toBeTruthy();
    expect(screen.queryByLabelText('Format DVD')).toBeNull();
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 30));
    });
    expect(screen.queryByLabelText('Platform Nintendo 64')).toBeNull();
    expect(screen.queryByText('Platform')).toBeNull();
  });

  it('shows the edition the item has', async () => {
    entry().release.edition = 'Steelbook';
    await open();
    expect(screen.getByDisplayValue('Steelbook')).toBeTruthy();
  });
});

describe('saving the Edition group', () => {
  it('sends the rematch with If-Match, then the PATCH with the ETag the rematch returned, and the item view shows the new format', async () => {
    await open();
    await press('Format Blu-ray');
    await fireEvent.changeText(screen.getByLabelText('Notes'), 'Slipcover');
    await press('Save changes');
    await waitFor(() => expect(mockRouter.back).toHaveBeenCalled());

    expect(await sent()).toEqual([
      { method: 'rematch', ifMatch: '"v1"', body: { format: 'bluray' } },
      { method: 'patch', ifMatch: '"v2"', body: { notes: 'Slipcover' } },
    ]);
    expect(entry().item.notes).toBe('Slipcover');

    await renderWithProviders(<ItemDetailScreen id={MATRIX} />);
    expect(await screen.findByText(/Blu-ray/)).toBeTruthy();
    expect(screen.getByText('Edition not checked')).toBeTruthy();
  });

  it('sends only what changed: a platform, and an edition trimmed', async () => {
    await open(MARIO);
    await press('Platform Game Boy');
    await fireEvent.changeText(screen.getByLabelText('Edition'), '  Player’s Choice ');
    await press('Save changes');
    await waitFor(() => expect(mockRouter.back).toHaveBeenCalled());
    expect(await sent()).toEqual([{ method: 'rematch', ifMatch: '"v1"', body: { platform: 'Game Boy', edition: 'Player’s Choice' } }]);
  });

  it('clears the edition with an empty one', async () => {
    entry().release.edition = 'Steelbook';
    await open();
    await fireEvent.changeText(screen.getByLabelText('Edition'), '');
    await press('Save changes');
    await waitFor(() => expect(mockRouter.back).toHaveBeenCalled());
    expect(await sent()).toEqual([{ method: 'rematch', ifMatch: '"v1"', body: { edition: '' } }]);
  });

  it('sends no PATCH when only the edition group changed: the rematch is the whole save', async () => {
    await open();
    await press('Format VHS');
    await press('Save changes');
    await waitFor(() => expect(mockRouter.back).toHaveBeenCalled());
    expect((await sent()).map((c) => c.method)).toEqual(['rematch']);
  });

  it('sends no rematch when only the notes changed', async () => {
    await open();
    await fireEvent.changeText(screen.getByLabelText('Notes'), 'Only notes');
    await press('Save changes');
    await waitFor(() => expect(mockRouter.back).toHaveBeenCalled());
    expect((await sent()).map((c) => c.method)).toEqual(['patch']);
  });

  it('sends nothing when the format is changed and changed back', async () => {
    await open();
    await press('Format VHS');
    await press('Format DVD');
    await press('Save changes');
    await waitFor(() => expect(mockRouter.back).toHaveBeenCalled());
    expect(await sent()).toEqual([]);
  });

  it.each([
    ['item.format_does_not_fit', "That format doesn't fit this item. Pick another."],
    ['item.platform_not_for_kind', 'Only games have a platform.'],
    ['item.platform_unknown', "We don't know that platform. Pick one from the list."],
    ['item.edition_too_long', 'Keep the edition to 200 characters or fewer.'],
    ['item.edition_or_release', "Couldn't change the edition. Try again."],
  ])('keeps the form open with a plain message for %s, and sends no PATCH', async (code, message) => {
    refuse = { status: 400, code };
    await open();
    await press('Format Blu-ray');
    await fireEvent.changeText(screen.getByLabelText('Notes'), 'Not saved');
    await press('Save changes');

    expect(await screen.findByText(message)).toBeTruthy();
    expect(mockRouter.back).not.toHaveBeenCalled();
    expect(screen.getByDisplayValue('Not saved')).toBeTruthy();
    expect((await sent()).map((c) => c.method)).toEqual(['rematch']);
    expect(entry().item.notes).toBeNull();
  });

  it('shows the reload path for a stale ETag and sends no PATCH', async () => {
    await open();
    entry().version += 1;
    await press('Format Blu-ray');
    await fireEvent.changeText(screen.getByLabelText('Notes'), 'Mine');
    await press('Save changes');

    expect(await screen.findByText('Someone changed this. Reload?')).toBeTruthy();
    expect(screen.getByDisplayValue('Mine')).toBeTruthy();
    expect((await sent()).map((c) => c.method)).toEqual(['rematch']);
    expect(mockRouter.back).not.toHaveBeenCalled();
  });

  it('closes like any save, and the item view says it was saved and what the library already holds', async () => {
    otherCopies = 1;
    await open();
    await press('Format Blu-ray');
    await press('Save changes');
    await waitFor(() => expect(mockRouter.back).toHaveBeenCalled());
    // Nothing was merged: one rematch.
    expect((await sent()).map((c) => c.method)).toEqual(['rematch']);

    await renderWithProviders(<ItemDetailScreen id={MATRIX} />);
    expect(await screen.findByText('Saved. You already have 1 on Blu-ray.')).toBeTruthy();
  });

  it('shows the saved note once: a second visit to the same item does not bring it back', async () => {
    otherCopies = 1;
    await open();
    await press('Format Blu-ray');
    await press('Save changes');
    await waitFor(() => expect(mockRouter.back).toHaveBeenCalled());

    const first = await renderWithProviders(<ItemDetailScreen id={MATRIX} />);
    expect(await screen.findByText('Saved. You already have 1 on Blu-ray.')).toBeTruthy();
    // Leave within the six seconds, then come back.
    await act(async () => first.unmount());
    await renderWithProviders(<ItemDetailScreen id={MATRIX} />);
    await screen.findByText('The Matrix');
    expect(screen.queryByText(/Saved\. You already have/)).toBeNull();
  });

  it('does not show the saved note on another item', async () => {
    otherCopies = 1;
    await open();
    await press('Format Blu-ray');
    await press('Save changes');
    await waitFor(() => expect(mockRouter.back).toHaveBeenCalled());

    await renderWithProviders(<ItemDetailScreen id={DUNE} />);
    await screen.findByText('Dune');
    expect(screen.queryByText(/Saved\. You already have/)).toBeNull();
  });

  it('names the edition in that note, with the right count', async () => {
    otherCopies = 2;
    await open();
    await fireEvent.changeText(screen.getByLabelText('Edition'), 'Steelbook');
    await press('Save changes');
    await waitFor(() => expect(mockRouter.back).toHaveBeenCalled());

    await renderWithProviders(<ItemDetailScreen id={MATRIX} />);
    expect(await screen.findByText('Saved. You already have 2 on DVD, Steelbook.')).toBeTruthy();
  });

  it('says nothing about other copies when there are none', async () => {
    otherCopies = 0;
    await open();
    await press('Format Blu-ray');
    await press('Save changes');
    await waitFor(() => expect(mockRouter.back).toHaveBeenCalled());
    await renderWithProviders(<ItemDetailScreen id={MATRIX} />);
    await screen.findByText('The Matrix');
    expect(screen.queryByText(/You already have/)).toBeNull();
  });

  it('refuses an edition of 201 characters in the app, sending nothing, and sends 200', async () => {
    await open();
    await fireEvent.changeText(screen.getByLabelText('Edition'), 'x'.repeat(201));
    await press('Save changes');
    expect(await screen.findByText('Keep the edition to 200 characters or fewer.')).toBeTruthy();
    expect(await sent()).toEqual([]);
    expect(mockRouter.back).not.toHaveBeenCalled();

    await fireEvent.changeText(screen.getByLabelText('Edition'), 'x'.repeat(200));
    await press('Save changes');
    await waitFor(() => expect(mockRouter.back).toHaveBeenCalled());
    expect(await sent()).toEqual([{ method: 'rematch', ifMatch: '"v1"', body: { edition: 'x'.repeat(200) } }]);
  });

  it('says the format was saved and the rest was not, when the PATCH fails after the rematch', async () => {
    server.use(http.patch(/\/items\/[^/]+$/, () => problem({ status: 500 })));
    await open();
    await press('Format Blu-ray');
    await fireEvent.changeText(screen.getByLabelText('Notes'), 'Not saved');
    await press('Save changes');

    expect(await screen.findByText('Your format and edition changes were saved, but the rest was not. Try saving again.')).toBeTruthy();
    expect(mockRouter.back).not.toHaveBeenCalled();
    expect(screen.getByDisplayValue('Not saved')).toBeTruthy();
    // A retry sends only the PATCH.
    await press('Save changes');
    await waitFor(() => expect(calls.filter((c) => c.method === 'patch')).toHaveLength(2));
    expect(calls.filter((c) => c.method === 'rematch')).toHaveLength(1);
  });

  it('shows no Format label for a kind with no formats', async () => {
    entry().work.kind = 'other';
    await open();
    expect(screen.queryByText('Format')).toBeNull();
    expect(screen.getByLabelText('Edition')).toBeTruthy();
  });
});
