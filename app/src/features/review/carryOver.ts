// A code can reach the server while Add is on its way. The finished scan holds it undecided, and closing the scan clears its
// line, so it would vanish unseen. The server is asked which codes those are, and they are sent again to the next scan (#964).
import type { StoreApi } from 'zustand/vanilla';
import { withoutDiscarded } from '@/features/scan/session/discards';
import { loadSessionSnapshot } from '@/features/scan/session/sessionApi';
import { watchSignOut } from '@/features/scan/tray/storage';
import type { TrayLine } from '@/features/scan/tray/tray';
import type { TrayStore } from '@/features/scan/tray/trayStore';

/**
 * `lines` are the added scan's tray lines that had no card on screen. Only a row the server still holds undecided and unadded is
 * carried: what was added, skipped, kept or discarded is settled. When the server cannot be
 * asked, nothing is carried.
 */
export async function carryOver(sessionId: string, lines: readonly TrayLine[], tray: StoreApi<TrayStore>): Promise<void> {
  const signedOut = watchSignOut();
  const snapshot = await loadSessionSnapshot(sessionId).catch(() => undefined);
  if (!snapshot || signedOut()) return;
  const late = new Set(
    withoutDiscarded(snapshot.candidates)
      .filter((c) => !c.createdItemId && c.decision === 'undecided')
      .map((c) => c.rawCode),
  );
  const again = lines.filter((l) => late.has(l.code));
  if (again.length > 0) tray.getState().sendAgain(again);
}
