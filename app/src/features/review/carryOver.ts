// A code can reach the server while Add is on its way. The finished scan holds it undecided, and closing the scan clears its
// line, so it would vanish unseen. The server is asked which codes those are, and they are sent again to the next scan (#964).
import type { StoreApi } from 'zustand/vanilla';
import { withoutDiscarded } from '@/features/scan/session/discards';
import { loadSessionSnapshot } from '@/features/scan/session/sessionApi';
import { watchSignOut } from '@/features/scan/tray/storage';
import type { TrayLine } from '@/features/scan/tray/tray';
import type { TrayStore } from '@/features/scan/tray/trayStore';

/** The codes an Add left behind, until it is known that they go to the next scan. */
export type Late = { sessionId: string; send(): void; drop(): void };

/**
 * `lines` are the added scan's tray lines that had no card on screen. Nothing is sent while Undo can still bring that scan back,
 * which has these codes: `send` once it cannot, `drop` when it has or may have. A sign-out forgets them.
 */
export function holdLate(sessionId: string, lines: readonly TrayLine[], tray: StoreApi<TrayStore>): Late {
  const signedOut = watchSignOut();
  let over = false;
  return {
    sessionId,
    drop: () => {
      over = true;
    },
    send: () => {
      if (over) return;
      over = true;
      void carryOver(sessionId, lines, tray, signedOut);
    },
  };
}

/**
 * Only a row the server holds unadded and not rejected is carried, whether or not its lookup has finished: what was added,
 * skipped, kept or discarded is settled. When the server cannot be asked, nothing is carried.
 */
async function carryOver(sessionId: string, lines: readonly TrayLine[], tray: StoreApi<TrayStore>, signedOut: () => boolean): Promise<void> {
  const snapshot = await loadSessionSnapshot(sessionId).catch(() => undefined);
  if (!snapshot || signedOut()) return;
  const late = new Set(
    withoutDiscarded(snapshot.candidates)
      .filter((c) => !c.createdItemId && c.decision !== 'rejected')
      .map((c) => c.rawCode),
  );
  const again = lines.filter((l) => late.has(l.code));
  if (again.length > 0) tray.getState().sendAgain(again);
}
