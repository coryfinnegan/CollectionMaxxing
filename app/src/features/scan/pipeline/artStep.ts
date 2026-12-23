// Close calls (docs/02 "Artwork comparison with Apple feature prints", item 2): the server says two or three releases are
// too close to tell apart by text. The phone downloads their artwork thumbnails from the server's own cover route,
// feature-prints them and the item's crop, and reports only the distances. Nothing here uploads a picture, and any failure
// leaves the card as it was (Pick one): the step returns undefined and the caller does nothing.
import type { CandidateDto } from '@/api/generated/models';
import type { FeaturePrint, Rect } from '@/native/cm-vision';
import { authHeaders } from '@/lib/auth/session';
import { ownMediaUrl as ownArtworkUrl } from '@/lib/media';
import type { ArtDistance } from './pipelineApi';

export { ownArtworkUrl };

/** The few alternatives worth comparing. */
export const MAX_COMPARED = 3;

export interface ArtVision {
  featurePrint(imageUri: string, cropBox?: Rect): Promise<FeaturePrint>;
  featurePrintDistance(a: FeaturePrint, b: FeaturePrint): Promise<number>;
}

export interface ArtDeps {
  vision: ArtVision;
  /** Fetches a picture from this server into the phone's temp storage and returns where it is. The request carries the sign-in. */
  download(request: { url: string; headers: Record<string, string> }): Promise<string>;
  /** Deletes a downloaded thumbnail once it has been compared. */
  discard(uri: string): Promise<void>;
}

/** What the item looks like on the phone: its crop, or its box on the still. */
export interface ItemPicture {
  uri: string;
  box?: Rect;
}

interface Alternative {
  releaseId: string;
  artworkUrl: string;
}

/**
 * The artwork the server offered, for the first few releases. A release can be listed more than once. The alternatives arrive as loose JSON, so every field is checked. */
export function artworkOf(candidate: Pick<CandidateDto, 'alternatives'>): Alternative[] {
  const raw = candidate.alternatives as unknown;
  if (!Array.isArray(raw)) return [];
  const out: Alternative[] = [];
  const releases = new Set<string>();
  for (const entry of raw) {
    const { releaseId, artworkUrl } = (entry ?? {}) as Record<string, unknown>;
    if (typeof releaseId !== 'string' || typeof artworkUrl !== 'string') continue;
    if (!releases.has(releaseId) && releases.size === MAX_COMPARED) continue;
    releases.add(releaseId);
    if (!out.some((a) => a.releaseId === releaseId && a.artworkUrl === artworkUrl)) out.push({ releaseId, artworkUrl });
  }
  return out;
}

/**
 * One distance per release, its closest picture's, between the item and the artwork offered, or undefined when any step fails or there is nothing to
 * compare. All or nothing: a partial set would score some alternatives with the art term and others without.
 */
export async function compareArtwork(deps: ArtDeps, candidate: CandidateDto, picture: ItemPicture): Promise<ArtDistance[] | undefined> {
  const alternatives = artworkOf(candidate);
  if (alternatives.length === 0) return undefined;
  const downloaded: string[] = [];
  try {
    const mine = await deps.vision.featurePrint(picture.uri, picture.box);
    const distances = new Map<string, number>(); // the server refuses a release named twice
    for (const alternative of alternatives) {
      const url = ownArtworkUrl(alternative.artworkUrl);
      if (!url) return undefined;
      const uri = await deps.download({ url, headers: await authHeaders('GET') });
      downloaded.push(uri);
      const theirs = await deps.vision.featurePrint(uri);
      const distance = await deps.vision.featurePrintDistance(mine, theirs);
      if (!Number.isFinite(distance)) return undefined;
      distances.set(alternative.releaseId, Math.min(distance, distances.get(alternative.releaseId) ?? distance));
    }
    return Array.from(distances, ([releaseId, distance]) => ({ releaseId, distance }));
  } catch {
    return undefined;
  } finally {
    await Promise.all(downloaded.map((uri) => deps.discard(uri).catch(() => undefined)));
  }
}
