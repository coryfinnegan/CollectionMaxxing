// A decision or a search answers with its own row, but the server may then choose that photo's card again, so other rows go or
// appear (#941). Whoever shows the session's rows watches the decisions and fetches the rest.
import type { CandidateDto } from '@/api/generated/models';

type Decided = (row: CandidateDto) => Promise<void>;
/** Called as a decision is sent, so it can note what is shown now; what it returns is called with the server's answer. */
type Watcher = (sessionId: string, candidateId: string) => Decided;

const watchers = new Set<Watcher>();

export function watchDecisions(watcher: Watcher): () => void {
  watchers.add(watcher);
  return () => void watchers.delete(watcher);
}

export function deciding(sessionId: string, candidateId: string): Decided {
  const decided = [...watchers].map((watch) => watch(sessionId, candidateId));
  return async (row) => void (await Promise.all(decided.map((after) => after(row))));
}
