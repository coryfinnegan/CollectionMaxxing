// Mock scan sessions. They behave like the real API (docs/04): an Idempotency-Key on barcode batches replays the
// same answer, each code gets its own result (a bad code is one `error` candidate, not a failed batch), slow
// lookups start `pending` and resolve later, every candidate carries ownership, a viewer cannot accept (403),
// and the events endpoint is a real stream that tests can drive and drop.
import { HttpResponse, http } from 'msw';
import type { CandidateDto, CreateScanSessionRequest, OwnershipDto, ProvisionalDto, ReleaseDto } from '@/api/generated/models';
import { DEV_CODES } from '@/features/scan/scanner/devCodes';
import { MOCK_LIBRARY_ID, newMockId } from './data';

const problem = (status: number, title: string) =>
  HttpResponse.json({ title, status }, { status, headers: { 'Content-Type': 'application/problem+json' } });

/** The server's own words for a refusal (ProblemResults.ToProblem): a 409 names its reason in `code` and `type`. */
export const conflict = (code: string, detail: string) =>
  HttpResponse.json(
    { type: `urn:collectionmaxxing:problem:${code}`, title: 'Conflict', status: 409, detail, code },
    { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
  );

/** What the real API answers to a write on a scan that was added or discarded (ScanningErrors.SessionClosed). */
export const sessionClosed = () => conflict('scan.session_closed', 'This scan session is already finished. Start a new one to scan more.');

/** A scan that is deleted or not this person's: the endpoint filters answer before any handler, with no `code`. */
export const sessionNotFound = () =>
  HttpResponse.json(
    { type: 'https://tools.ietf.org/html/rfc9110#section-15.5.5', title: 'Not found', status: 404, detail: "That scan session doesn't exist." },
    { status: 404, headers: { 'Content-Type': 'application/problem+json' } },
  );
/** A 404 about something in a scan (ScanningErrors) names it in `code`. */
const notFound = (code: string, detail: string) =>
  HttpResponse.json(
    { type: `urn:collectionmaxxing:problem:${code}`, title: 'Not found', status: 404, detail, code },
    { status: 404, headers: { 'Content-Type': 'application/problem+json' } },
  );
export const candidateNotFound = () => notFound('scan.candidate_not_found', "That scanned item doesn't exist in this session.");

type Known = {
  release: ReleaseDto;
  /** The copies in the library (owned, lent or missing). */
  owned: { itemId: string; locationPath: string; status?: 'owned' | 'missing' }[];
  /** The library's wishlist item for this release, and its most recent sold copy (never part of `owned`). */
  wishlistItemId?: string;
  soldItemId?: string;
  /** Starts pending and resolves when a test (or the dev timer) calls `resolvePending`. */
  slow?: boolean;
};

const release = (n: number, title: string, format: ReleaseDto['format'], platform: string | null, year: number, creators: string[]): ReleaseDto => ({
  id: `c1000000-0000-4000-8000-${String(n).padStart(12, '0')}`,
  workId: `c2000000-0000-4000-8000-${String(n).padStart(12, '0')}`,
  title,
  format,
  platform: platform ? { id: `c3000000-0000-4000-8000-${String(n).padStart(12, '0')}`, name: platform, shortName: platform, manufacturer: null } : null,
  region: null,
  edition: null,
  publisher: null,
  releaseDate: null,
  year,
  creators,
  pageCount: null,
  runtimeMinutes: null,
  coverUrl: null,
  source: 'user',
  identifiers: [],
});

const known = (): Record<string, Known> => ({
  [DEV_CODES.duneOwned]: {
    release: release(1, 'Dune', 'paperback', null, 1990, ['Frank Herbert']),
    owned: [{ itemId: 'd0000000-0000-4000-8000-000000000001', locationPath: 'Living room › Shelf 2' }],
  },
  [DEV_CODES.mario64New]: { release: release(2, 'Super Mario 64', 'game_cartridge', 'Nintendo 64', 1996, []), owned: [] },
  [DEV_CODES.ghostbustersNew]: { release: release(3, 'Ghostbusters', 'vhs', null, 1984, []), owned: [] },
  [DEV_CODES.goldeneyeOwned]: {
    release: release(4, 'GoldenEye 007', 'game_cartridge', 'Nintendo 64', 1997, []),
    owned: [{ itemId: 'd0000000-0000-4000-8000-000000000002', locationPath: 'Game room › Shelf 1' }],
  },
  [DEV_CODES.slow]: { release: release(5, 'Zelda: Ocarina of Time', 'game_cartridge', 'Nintendo 64', 1998, []), owned: [], slow: true },
  [DEV_CODES.wishlisted]: {
    release: release(6, 'Metroid Prime', 'game_disc', 'GameCube', 2002, []),
    owned: [],
    wishlistItemId: 'd0000000-0000-4000-8000-000000000006',
  },
  [DEV_CODES.sold]: {
    release: release(7, 'Tetris', 'game_cartridge', 'Game Boy', 1989, []),
    owned: [],
    soldItemId: 'd0000000-0000-4000-8000-000000000007',
  },
  [DEV_CODES.missing]: {
    release: release(8, 'Pong', 'game_cartridge', 'Atari 2600', 1977, []),
    owned: [{ itemId: 'd0000000-0000-4000-8000-000000000008', locationPath: 'Game room › Shelf 1', status: 'missing' }],
  },
});

export type MockSession = {
  id: string;
  libraryId: string;
  seq: number;
  candidates: CandidateDto[];
  /** Idempotency-Key -> the answer already given. */
  answers: Map<string, CandidateDto[]>;
  status: 'open' | 'committed' | 'abandoned';
  /** What the session was created with; a session seeded without one is a blank home scan. */
  context?: CreateScanSessionRequest;
  /** Rows kept as unverified (#345): open and resolved, in keep order. Absent in seeds that never keep. */
  provisionals?: ProvisionalDto[];
};

type Stream = { sessionId: string; controller: ReadableStreamDefaultController<Uint8Array> };

const encoder = new TextEncoder();

export const scanMock = {
  sessions: new Map<string, MockSession>(),
  streams: new Set<Stream>(),
  catalog: known(),
  /** Set to `'viewer'` to make PATCH answer 403, as the real API does for a viewer. */
  role: 'owner' as 'owner' | 'editor' | 'viewer',
  /** Every barcode request the server received, so tests can assert nothing was sent twice. */
  barcodeRequests: [] as { sessionId: string; key: string | null; codes: string[]; candidateId: string | null }[],

  reset() {
    for (const s of this.streams) {
      try {
        s.controller.close();
      } catch {
        // already closed
      }
    }
    this.sessions.clear();
    this.streams.clear();
    this.catalog = known();
    this.role = 'owner';
    this.barcodeRequests = [];
  },

  /** Resolves every pending candidate (the slow lookup finished). */
  resolvePending(sessionId?: string) {
    for (const session of this.sessions.values()) {
      if (sessionId && session.id !== sessionId) continue;
      for (const c of session.candidates.filter((x) => x.resolution === 'pending')) {
        const entry = this.catalog[c.rawCode ?? ''];
        if (!entry) continue;
        Object.assign(c, resolved(entry), c.decision === 'undecided' ? null : { decision: c.decision }, { changeSeq: ++session.seq }); // a decision already made is theirs
        emit(session, 'candidate.updated', c);
      }
    }
  },

  /** Closes every open event stream, like a dropped connection. */
  dropStreams() {
    for (const s of this.streams) {
      try {
        s.controller.close();
      } catch {
        // already closed
      }
    }
    this.streams.clear();
  },
};

/**
 * Like the server (CandidateResolver): a matched release the library does not own yet comes back already accepted; the person unticks
 * what they don't want. One on the wishlist (and not owned) comes back skipped, with its wishlist item named: Got it is how it comes in.
 */
const resolved = (entry: Known): Partial<CandidateDto> => {
  const onWishlist = entry.owned.length === 0 && !!entry.wishlistItemId;
  return {
    resolution: 'matched',
    score: 1,
    release: entry.release,
    alreadyOwnedCount: entry.owned.length,
    ownedAt: entry.owned.map((o) => o.locationPath),
    wishlistItemId: entry.wishlistItemId ?? null,
    soldItemId: entry.soldItemId ?? null,
    decision: onWishlist ? 'rejected' : entry.owned.length === 0 ? 'accepted' : 'undecided',
  };
};

/** The session's live counters, bucketed like the server: added, then owned, then rejected, else to review. */
function countSession(session: MockSession) {
  const open = (session.provisionals ?? []).filter((p) => p.resolvedAt === null).length;
  const counters = { captured: open, added: 0, toReview: open, owned: 0, skipped: 0 };
  for (const c of session.candidates) {
    counters.captured += 1;
    if (c.createdItemId != null) counters.added += 1;
    else if (c.alreadyOwnedCount > 0) counters.owned += 1;
    else if (c.decision === 'rejected') counters.skipped += 1;
    else counters.toReview += 1;
  }
  return counters;
}

function emit(session: MockSession, event: string, candidate: CandidateDto) {
  const text = `event: ${event}\nid: ${candidate.changeSeq}\ndata: ${JSON.stringify(candidate)}\n\n`;
  for (const stream of scanMock.streams) {
    if (stream.sessionId !== session.id) continue;
    try {
      stream.controller.enqueue(encoder.encode(text));
    } catch {
      scanMock.streams.delete(stream);
    }
  }
}

const newCandidate = (session: MockSession, code: string, symbology: string | null, copies: number): CandidateDto => {
  const entry = scanMock.catalog[code];
  const base: CandidateDto = {
    id: newMockId(),
    seq: ++session.seq,
    source: 'barcode',
    shotKind: 'barcode',
    segmentId: null,
    rawCode: code,
    symbology,
    visibleText: null,
    localId: null,
    box: null,
    boxSource: null,
    resolution: 'not_found',
    tier: null,
    score: null,
    artDistance: null,
    needsArt: false,
    needsCoverVerify: false,
    release: null,
    inferred: null,
    alternatives: null,
    decision: 'undecided',
    copies,
    alreadyOwnedCount: 0,
    ownedAt: [],
    createdItemId: null,
    changeSeq: session.seq,
    edits: null,
    userEdited: false,
    pendingReason: null,
    retryAfter: null,
    guidanceCode: null,
    cropUrl: null,
  };
  if (code === DEV_CODES.unreadable) return { ...base, resolution: 'error', guidanceCode: 'scan_barcode' };
  if (!entry) return { ...base, guidanceCode: 'shoot_cover' };
  if (entry.slow) return { ...base, resolution: 'pending', alreadyOwnedCount: entry.owned.length };
  return { ...base, ...resolved(entry) };
};

const ownershipFor = (code: string): OwnershipDto => {
  const entry = scanMock.catalog[code];
  const owned = entry?.owned ?? [];
  return {
    owned: owned.length > 0,
    count: owned.length,
    sameWorkOtherFormat: [],
    copies: owned.map((o) => ({
      itemId: o.itemId,
      releaseId: entry!.release.id,
      workId: entry!.release.workId,
      title: entry!.release.title,
      format: entry!.release.format,
      platform: entry!.release.platform?.name ?? null,
      status: o.status ?? 'owned',
      locationId: null,
      locationPath: o.locationPath,
    })),
    wishlistItemId: entry?.wishlistItemId ?? null,
    soldItemId: entry?.soldItemId ?? null,
  };
};

export const handlers = [
  http.post('*/api/v1/libraries/:libraryId/scan-sessions', async ({ params, request }) => {
    if (params.libraryId !== MOCK_LIBRARY_ID) return problem(404, 'Not found');
    const text = await request.text();
    const context = (text ? JSON.parse(text) : {}) as CreateScanSessionRequest;
    const session: MockSession = { id: newMockId(), libraryId: MOCK_LIBRARY_ID, seq: 0, candidates: [], answers: new Map(), status: 'open', context, provisionals: [] };
    scanMock.sessions.set(session.id, session);
    return HttpResponse.json({ id: session.id }, { status: 201 });
  }),

  http.get('*/api/v1/scan-sessions/:id', ({ params, request }) => {
    const session = scanMock.sessions.get(String(params.id));
    if (!session) return sessionNotFound();
    const since = Number(new URL(request.url).searchParams.get('since') ?? 0);
    return HttpResponse.json({
      id: session.id,
      libraryId: session.libraryId,
      status: session.status,
      defaultLocationId: session.context?.defaultLocationId ?? null,
      defaultStatus: session.context?.defaultStatus ?? null,
      mediaHint: session.context?.mediaHint ?? 'mixed',
      channel: session.context?.channel ?? 'home',
      createdAt: '2026-10-01T12:00:00Z',
      committedAt: null,
      candidates: session.candidates.filter((c) => c.changeSeq > since),
      provisionals: (session.provisionals ?? []).filter((p) => p.resolvedAt === null),
      counters: countSession(session),
    });
  }),

  http.delete('*/api/v1/scan-sessions/:id', ({ params }) => {
    const session = scanMock.sessions.get(String(params.id));
    if (!session) return sessionNotFound();
    if (scanMock.role === 'viewer') return problem(403, 'Forbidden');
    if (session.status === 'committed') return conflict('scan.already_committed', 'This scan session was already added to the library.');
    session.status = 'abandoned';
    return new HttpResponse(null, { status: 204 });
  }),

  http.get('*/api/v1/scan-sessions/:id/events', ({ params, request }) => {
    const session = scanMock.sessions.get(String(params.id));
    if (!session) return sessionNotFound();
    const last = Number(request.headers.get('Last-Event-ID') ?? 0);
    let stream: Stream | undefined;
    const body = new ReadableStream<Uint8Array>({
      start(controller) {
        // Replay what the client missed, then stay open for new events.
        for (const c of session.candidates.filter((x) => x.changeSeq > last)) {
          controller.enqueue(encoder.encode(`event: candidate.added\nid: ${c.changeSeq}\ndata: ${JSON.stringify(c)}\n\n`));
        }
        stream = { sessionId: session.id, controller };
        scanMock.streams.add(stream);
      },
      cancel() {
        if (stream) scanMock.streams.delete(stream);
      },
    });
    return new HttpResponse(body, { headers: { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-cache' } });
  }),

  http.post('*/api/v1/scan-sessions/:id/barcodes', async ({ params, request }) => {
    const session = scanMock.sessions.get(String(params.id));
    if (!session) return sessionNotFound();
    const body = (await request.json()) as {
      codes?: { value?: string | null; symbology?: string | null; copies?: number | null }[];
      candidateId?: string | null;
    };
    const codes = body.codes ?? [];
    const key = request.headers.get('Idempotency-Key');
    const boundId = body.candidateId ?? null;
    scanMock.barcodeRequests.push({ sessionId: session.id, key, codes: codes.map((c) => c.value ?? ''), candidateId: boundId });
    if (boundId) {
      // A bound capture (Review's "Scan barcode"): the row upgrades in place, through the same answers as a fresh scan.
      const bound = session.candidates.find((c) => c.id === boundId);
      if (!bound) return candidateNotFound();
      if (session.status !== 'open') return sessionClosed();
      const value = codes[0]?.value?.trim();
      if (codes.length !== 1 || !value) return problem(400, 'A bound batch carries one code.');
      bound.rawCode = value;
      bound.symbology = codes[0].symbology ?? null;
      bound.alternatives = null;
      const entry = scanMock.catalog[value];
      if (!entry) {
        Object.assign(bound, { resolution: 'not_found', score: null, release: null, pendingReason: null, retryAfter: null, guidanceCode: 'shoot_cover', changeSeq: ++session.seq });
      } else if (entry.slow) {
        Object.assign(bound, { resolution: 'pending', score: null, release: null, pendingReason: null, retryAfter: null, guidanceCode: null, changeSeq: ++session.seq });
      } else {
        Object.assign(bound, resolved(entry), { guidanceCode: null, changeSeq: ++session.seq });
      }
      emit(session, 'candidate.updated', bound);
      return HttpResponse.json({ candidates: [bound] });
    }
    if (codes.length > 50) return problem(422, 'At most 50 codes per request.');
    const replay = key ? session.answers.get(key) : undefined;
    if (replay) return HttpResponse.json({ candidates: replay });
    if (session.status !== 'open') return sessionClosed(); // after the replay, like the server

    const answer: CandidateDto[] = [];
    // The server makes one line of a code that is in the batch twice, with its copies added up. A code the scan already has
    // keeps the copies it has: only a decision or the commit changes them.
    const batch = new Map<string, { value: string; symbology: string | null; copies: number }>();
    for (const code of codes) {
      const value = code.value?.trim();
      if (!value) continue;
      const before = batch.get(value);
      batch.set(value, { value, symbology: before ? before.symbology : (code.symbology ?? null), copies: (before?.copies ?? 0) + (code.copies ?? 1) });
    }
    for (const { value, symbology, copies } of batch.values()) {
      const existing = session.candidates.find((c) => c.rawCode === value);
      if (existing) {
        answer.push(existing);
        continue;
      }
      const candidate = newCandidate(session, value, symbology, copies);
      session.candidates.push(candidate);
      emit(session, 'candidate.added', candidate);
      answer.push(candidate);
    }
    if (key) session.answers.set(key, answer);
    return HttpResponse.json({ candidates: answer });
  }),

  http.patch('*/api/v1/scan-sessions/:id/candidates/:cid', async ({ params, request }) => {
    if (scanMock.role === 'viewer') return problem(403, 'Forbidden');
    const session = scanMock.sessions.get(String(params.id));
    const candidate = session?.candidates.find((c) => c.id === params.cid);
    if (!session) return sessionNotFound();
    if (!candidate) return candidateNotFound();
    if (session.status !== 'open') return sessionClosed();
    const body = (await request.json()) as { decision?: CandidateDto['decision'] | null; copies?: number | null };
    if (body.decision) candidate.decision = body.decision;
    if (body.copies) candidate.copies = body.copies;
    candidate.changeSeq = ++session.seq;
    emit(session, 'candidate.updated', candidate);
    return HttpResponse.json(candidate);
  }),

  http.get('*/api/v1/libraries/:libraryId/ownership', ({ request }) => {
    const code = new URL(request.url).searchParams.get('code');
    if (!code) return problem(400, 'Give a code, a release or a work.');
    return HttpResponse.json(ownershipFor(code));
  }),
];
