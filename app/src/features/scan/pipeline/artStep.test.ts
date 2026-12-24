// The server refuses distances that name a release twice (`scan.art_distance_duplicate`), so each release is sent once (#961).
import type { CandidateDto } from '@/api/generated/models';
import { compareArtwork } from './artStep';
import { FakeArt } from './testKit';

jest.mock('@/lib/auth/session', () => ({ ...jest.requireActual('@/lib/auth/session'), authHeaders: async () => ({}) }));

const candidate = (...alternatives: [string, string][]) =>
  ({ alternatives: alternatives.map(([releaseId, art]) => ({ releaseId, artworkUrl: `/media/covers/${art}` })) }) as unknown as CandidateDto;

const compare = (art: FakeArt, of: CandidateDto) => {
  jest.spyOn(global, 'fetch').mockResolvedValue({ ok: true } as Response);
  return compareArtwork(art.deps, of, { uri: 'file:///snaps/crop.jpg' });
};

afterEach(() => jest.restoreAllMocks());

describe('compareArtwork with a release listed twice', () => {
  it('sends it once, with the distance of its closest picture', async () => {
    const art = new FakeArt();
    art.distances.set('near', 0.2).set('far', 0.7).set('other', 0.5);

    await expect(compare(art, candidate(['r1', 'far'], ['r2', 'other'], ['r1', 'near']))).resolves.toEqual([
      { releaseId: 'r1', distance: 0.2 },
      { releaseId: 'r2', distance: 0.5 },
    ]);
  });

  it('still compares three releases', async () => {
    const art = new FakeArt();

    const distances = await compare(art, candidate(['r1', 'a'], ['r1', 'a'], ['r2', 'b'], ['r3', 'c'], ['r4', 'd']));

    expect(distances!.map((d) => d.releaseId)).toEqual(['r1', 'r2', 'r3']);
    expect(art.downloads).toHaveLength(3); // the same picture is fetched once
  });
});

describe('compareArtwork with the closest picture first', () => {
  it('keeps that distance', async () => {
    const art = new FakeArt();
    art.distances.set('near', 0.2).set('far', 0.7);

    await expect(compare(art, candidate(['r1', 'near'], ['r1', 'far']))).resolves.toEqual([{ releaseId: 'r1', distance: 0.2 }]);
  });

  it('counts a release listed again after three others', async () => {
    const art = new FakeArt();
    art.distances.set('near', 0.2);

    const distances = await compare(art, candidate(['r1', 'a'], ['r2', 'b'], ['r3', 'c'], ['r1', 'near']));

    expect(distances![0]).toEqual({ releaseId: 'r1', distance: 0.2 });
    expect(distances).toHaveLength(3);
  });
});
