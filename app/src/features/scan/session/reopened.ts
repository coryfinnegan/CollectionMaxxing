// How often Undo has put a scan back on the phone. An answer about a scan that was asked for before that says nothing about it
// any more (#964). Its own file, so the tray store can tell without knowing who listens.
const times = new Map<string, number>();

export const noteReopened = (sessionId: string) => {
  times.set(sessionId, (times.get(sessionId) ?? 0) + 1);
};

/** Call before asking the server about a scan. What it returns is true while Undo has not touched that scan since. */
export function watchReopen(sessionId: string): () => boolean {
  const before = times.get(sessionId) ?? 0;
  return () => (times.get(sessionId) ?? 0) === before;
}
