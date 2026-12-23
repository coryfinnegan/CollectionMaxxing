// Photos that came to nothing (#935), one chip per reason, until the person taps it. Shown on the scanner and on Review, since it
// can happen with neither open.
import { useStore } from 'zustand';
import { Chip } from '@/ui';
import { lostLine } from '../cards/copy';
import { getPipelineStore, type LostKind } from '../pipeline/pipelineStore';

const KINDS: readonly LostKind[] = ['unread', 'busy', 'failed'];

export function LostPhotos({ libraryId, store = getPipelineStore() }: { libraryId: string; store?: ReturnType<typeof getPipelineStore> }) {
  const lost = useStore(store, (s) => s.lost);
  return KINDS.map((kind) => {
    const photos = lost.filter((l) => l.libraryId === libraryId && l.kind === kind).length;
    return photos > 0 ? <Chip key={kind} label={lostLine(kind, photos)} onPress={() => store.getState().dismissLost(libraryId, kind)} /> : null;
  });
}
