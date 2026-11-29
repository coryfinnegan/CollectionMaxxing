// Which shelf snap the scanner is holding on screen (#872), and what it has found. A shutter picture that is a shelf snap (`isShelfSnap`)
// freezes here until "Keep scanning" (or Review, which leaves the screen); a single item, a barcode and a picture imported from Photos
// never do. Nothing here starts, stops or waits on any work: the read, the lookups and the server upload run as they always did.
import { useEffect, useMemo, useRef, useState } from 'react';
import { useStore } from 'zustand';
import { useCardsStore } from '../cards/cardsStore';
import type { FoundPhase } from '../cards/copy';
import type { PipelineDeps } from '../pipeline/SnapPipeline';
import { getPipelineStore, type PicSnap } from '../pipeline/pipelineStore';
import { isShelfSnap } from '../pipeline/shelfUpgrade';
import { foundPhase, foundRows, type FoundRow } from './foundOnSnap';

export interface FoundShot {
  snap: PicSnap;
  /** The still (the store's copy once it is kept) and its size, when known. */
  uri: string;
  size?: { width: number; height: number };
  rows: FoundRow[];
  phase: FoundPhase;
}

export function useFoundShot({ deps, enabled }: { deps: PipelineDeps | undefined; enabled: boolean }) {
  const store = deps?.store ?? getPipelineStore();
  const snaps = useStore(store, (s) => s.snaps);
  const byId = useCardsStore((s) => s.byId);
  const skipped = useCardsStore((s) => s.skipped);
  const [heldId, setHeldId] = useState<string | null>(null);
  const held = useRef<string | null>(null);
  const hold = (snapId: string | null) => {
    held.current = snapId;
    setHeldId(snapId);
  };

  // Only a picture taken while the screen is open freezes it: snaps already here (or already weighed) never do. Watching the store, not
  // rendering, decides, so a snap that is read and gone between two renders is still weighed.
  useEffect(() => {
    if (!deps || !enabled) return;
    const known = new Set(store.getState().snaps.map((s) => s.snapId));
    return store.subscribe((state) => {
      for (const snap of state.snaps) {
        if (known.has(snap.snapId)) continue;
        known.add(snap.snapId);
        if (snap.libraryId === deps.libraryId && snap.trigger === 'shutter' && isShelfSnap(snap)) hold(snap.snapId);
      }
      const now = held.current ? state.snaps.find((s) => s.snapId === held.current) : undefined;
      // A photo that held a single item (or nothing) is a single-item scan after all: the camera comes back as it always did.
      if (held.current && (!now || (now.phase === 'read' && now.items.length <= 1))) hold(null);
    });
  }, [store, deps, enabled]);

  const snap = heldId ? snaps.find((s) => s.snapId === heldId) : undefined;
  const stored = snap ? deps?.snaps.get(snap.snapId) : undefined;
  const shot = useMemo<FoundShot | undefined>(() => {
    if (!snap) return undefined;
    return {
      snap,
      uri: snap.thumbUri,
      ...(stored ? { size: { width: stored.width, height: stored.height } } : {}),
      rows: foundRows(snap, Object.values(byId), Object.values(skipped)),
      phase: foundPhase(snap, !!deps?.shelf?.enabled()), // asked only while a photo is held: it reads the server's cached config
    };
  }, [snap, stored, byId, skipped, deps]);

  return { shot, release: () => hold(null) };
}
