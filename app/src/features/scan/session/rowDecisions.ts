// A decision or a search answers with its own row, but the server may then choose that photo's card again, so other rows go or
// appear (#941). Whoever shows the session's rows watches the decisions and fetches the rest. A fetch that answers late must not
// undo what the person has done since, so every decision is numbered and the latest action wins.
import type { CandidateDto } from '@/api/generated/models';

let order = 0;
/** Decisions on a row still being sent, and the number at which its last one was answered. */
const sending = new Map<string, number>();
const answered = new Map<string, number>();

/** A decision on a row is being sent; call what this returns when it has been answered, or has failed. */
export function recordDecision(candidateId: string): () => void {
  sending.set(candidateId, (sending.get(candidateId) ?? 0) + 1);
  return () => {
    sending.set(candidateId, (sending.get(candidateId) ?? 1) - 1);
    answered.set(candidateId, ++order);
  };
}

/**
 * One reader's view of its fetches: call it as a fetch starts, and what it returns with the rows that came back. The answer is the
 * rows still safe to apply (none decided since the fetch started), or null for a fetch older than one already applied.
 */
export function snapshotGate() {
  let applied = 0;
  return () => {
    const started = ++order;
    return <T extends { id: string }>(rows: readonly T[]): T[] | null => {
      if (started < applied) return null;
      applied = started;
      return rows.filter((row) => !sending.get(row.id) && (answered.get(row.id) ?? 0) < started);
    };
  };
}

type Decided = (rows: readonly CandidateDto[]) => Promise<void>;
/** Called as a decision is made, so it can note what is shown now; what it returns is called with the rows decided. */
type Watcher = (sessionId: string) => Decided;

const watchers = new Set<Watcher>();

export function watchDecisions(watcher: Watcher): () => void {
  watchers.add(watcher);
  return () => void watchers.delete(watcher);
}

export function deciding(sessionId: string): Decided {
  const decided = [...watchers].map((watch) => watch(sessionId));
  return async (rows) => void (await Promise.all(decided.map((after) => after(rows))));
}
