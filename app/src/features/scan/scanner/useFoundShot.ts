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
  // Snaps already here when the screen opened (or already weighed) never freeze it: only a picture taken now does.
  const seen = useRef<Set<string> | undefined>(undefined);
  seen.current ??= new Set(snaps.map((s) => s.snapId));
  const [heldId, setHeldId] = useState<string | null>(null);

  useEffect(() => {
    const known = seen.current!;
    for (const snap of snaps) {
      if (known.has(snap.snapId)) continue;
      known.add(snap.snapId);
      if (enabled && deps && snap.libraryId === deps.libraryId && snap.trigger === 'shutter' && isShelfSnap(snap)) setHeldId(snap.snapId);
    }
  }, [snaps, enabled, deps]);

  const snap = heldId ? snaps.find((s) => s.snapId === heldId) : undefined;
  // A photo that held a single item (or nothing) is a single-item scan after all: the camera comes back as it always did.
  const aloneAfterRead = !!snap && snap.phase === 'read' && snap.items.length <= 1;
  useEffect(() => {
    if (heldId && (!snap || aloneAfterRead)) setHeldId(null);
  }, [heldId, snap, aloneAfterRead]);

  const shelfReader = !!deps?.shelf?.enabled();
  const stored = snap ? deps?.snaps.get(snap.snapId) : undefined;
  const shot = useMemo<FoundShot | undefined>(() => {
    if (!snap || aloneAfterRead) return undefined;
    return {
      snap,
      uri: snap.thumbUri,
      ...(stored ? { size: { width: stored.width, height: stored.height } } : {}),
      rows: foundRows(snap, Object.values(byId), Object.values(skipped)),
      phase: foundPhase(snap, shelfReader),
    };
  }, [snap, aloneAfterRead, stored, byId, skipped, shelfReader]);

  return { shot, release: () => setHeldId(null) };
}
