// The library the app is really showing. The one saved on the phone can be one the person no longer has (removed from it, or
// another account signed in), and the app then shows their first: compare with this, never with the saved id (#964).
import { useEffect } from 'react';
import { useLibraries } from '@/features/onboarding/useLibraries';
import { useLibraryStore } from '@/state/library';

/** The libraries of whoever is signed in, as last listed. */
let listed: string[] = [];

/** The saved library while it is one of theirs, else their first (useActiveLibraryId's rule). The saved one until a list is here. */
export function shownLibraryId(): string | null {
  const saved = useLibraryStore.getState().activeLibraryId;
  if (listed.length === 0 || (saved && listed.includes(saved))) return saved;
  return listed[0]!;
}

/** Keeps `shownLibraryId` right for as long as the screen that uses it is up. */
export function useShownLibrary(): void {
  const { libraries, loaded } = useLibraries();
  const ids = libraries.map((l) => l.id).join(',');
  useEffect(() => {
    if (loaded) listed = ids ? ids.split(',') : [];
  }, [loaded, ids]);
}
