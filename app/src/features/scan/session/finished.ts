// A scan the server has finished (added or discarded) that the phone still holds, because the answer that would have said so never
// arrived (#964). The server refuses everything sent to it (409 `scan.session_closed`), so the phone lets go of it and goes on
// with a new scan. A scan the server calls open is never let go of.
import type { StoreApi } from 'zustand/vanilla';
import { getScanSession } from '@/api/generated/scanning/scanning';
import { ApiError } from '@/lib/http';
import { useCardsStore } from '../cards/cardsStore';
import { findTray } from '../tray/storage';
import type { TrayStore } from '../tray/trayStore';
import { watchReopen } from './reopened';
import { shownLibraryId } from './shownLibrary';

const CLOSED = 'scan.session_closed';
const GONE = 'scan.session_not_found';

/** A tray that has the scan, and whose it is. */
type Held = { tray: StoreApi<TrayStore>; libraryId?: string };

export const isSessionClosed = (error: unknown): boolean =>
  error instanceof ApiError && error.status === 409 && (error.problem.code === CLOSED || (error.problem.type?.endsWith(CLOSED) ?? false));

/**
 * The server has no such scan (or none for this person). The filters in front of the handlers answer that with no `code`; a 404
 * that names something else is about something in the scan.
 */
export const isSessionGone = (error: unknown): boolean =>
  error instanceof ApiError && error.status === 404 && (error.problem.code === undefined || error.problem.code === GONE);

/** A status that means the scan is over. One this app does not know is not taken to mean that. */
export const isFinished = (status: string): boolean => status === 'committed' || status === 'abandoned';

const held = new Map<string, number>();

/**
 * Keeps a scan on the phone while someone is finding out what became of it: an Add on its way, or one whose answer was lost and can
 * still be sent again, or a screen loading it. Returns what lets it go again (once).
 */
export function holdScan(sessionId: string): () => void {
  held.set(sessionId, (held.get(sessionId) ?? 0) + 1);
  let released = false;
  return () => {
    if (released) return;
    released = true;
    const left = (held.get(sessionId) ?? 1) - 1;
    if (left > 0) held.set(sessionId, left);
    else held.delete(sessionId);
  };
}

/** Whether someone else is finding out what became of this scan. */
export const isHeld = (sessionId: string) => held.has(sessionId);

/** How many items the scan put in the library, as its own rows say. */
export const addedCount = (candidates: readonly { createdItemId?: string | null; copies: number }[]) =>
  candidates.reduce((sum, c) => (c.createdItemId ? sum + c.copies : sum), 0);

/** Every row the cards store holds now, whatever it shows of it. */
export const cardIds = () => {
  const { byId, skipped, holding } = useCardsStore.getState();
  return [byId, skipped, holding].flatMap((rows) => Object.keys(rows));
};

/**
 * The finished scan leaves the phone as it does after Add: its cards, and the lines the server has in full. What the server never
 * took stays and starts the next scan. When the tray has moved on already, only the memory of this scan goes.
 */
export function letGoOfScan(tray: StoreApi<TrayStore>, sessionId: string, libraryId: string | undefined): void {
  const state = tray.getState();
  if (state.sessionId !== sessionId) {
    useCardsStore.getState().closeScan(sessionId, []);
    state.dropSession(sessionId);
    return;
  }
  // The cards are shared by the libraries: with another one shown they are its rows, and stay.
  const shown = shownLibraryId();
  if (libraryId && shown && shown !== libraryId) useCardsStore.getState().closeScan(sessionId, []);
  else useCardsStore.getState().endSession(sessionId, cardIds());
  state.closeSession();
}

/** What the server itself says of a scan now: still open, over (or gone), or nothing that can be relied on. */
export async function askScan(sessionId: string): Promise<'open' | 'over' | 'unknown'> {
  try {
    const response = await getScanSession(sessionId, { since: 2_147_483_647 }); // the status is all that is wanted: no rows
    if (response.status !== 200) return 'unknown';
    if (response.data.status === 'open') return 'open';
    return isFinished(response.data.status) ? 'over' : 'unknown';
  } catch (error) {
    return isSessionGone(error) ? 'over' : 'unknown';
  }
}

/**
 * For a request the server refused: when it was refused because the scan is finished, lets go of it. True when it did.
 * The server is asked once more first, so a late refusal cannot take away a scan that Undo has opened again meanwhile.
 */
export async function letGoIfFinished(error: unknown, sessionId: string, at?: Held): Promise<boolean> {
  if (!isSessionClosed(error) || held.has(sessionId) || !(at ?? findTray(sessionId))) return false;
  const untouched = watchReopen(sessionId);
  if ((await askScan(sessionId)) !== 'over' || !untouched()) return false; // Undo can have put it back since the answer was made
  const found = at ?? findTray(sessionId); // it can have moved meanwhile
  if (!found || held.has(sessionId)) return false;
  letGoOfScan(found.tray, sessionId, found.libraryId);
  return true;
}

/** For a request that rethrows: `request.catch(letGoOnClosed(sessionId))`. */
export const letGoOnClosed =
  (sessionId: string) =>
  async (error: unknown): Promise<never> => {
    await letGoIfFinished(error, sessionId);
    throw error;
  };
