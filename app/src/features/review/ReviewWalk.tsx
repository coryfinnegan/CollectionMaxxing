// Review one at a time (#833), on a narrow screen: only the rows that need the person, each lit on its own shelf photo with a large
// cover, answered with a button, then the next. The confident rows wait at the end with the one Add ("Check them" walks them too).
import { useEffect, useMemo, useRef, useState } from 'react';
import { useWindowDimensions } from 'react-native';
import { useStore } from 'zustand';
import type { CandidateDto, ReleaseDto } from '@/api/generated/models';
import { useLocationsList } from '@/features/locations/useLocations';
import { useCardsStore } from '@/features/scan/cards/cardsStore';
import { LostPhotos } from '@/features/scan/tray/LostPhotos';
import { getPipelineStore } from '@/features/scan/pipeline/pipelineStore';
import { getSnapStore } from '@/features/scan/pipeline/snapStore';
import { EmptyState, LoadingState, Screen, Snackbar, Text } from '@/ui';
import { CommitCelebration } from './CommitCelebration';
import { alternativeCoverOf, alternativesOf, groupOf, ownedCountOf, preselectedOf } from './grouping';
import type { MatchOption } from './MatchReel';
import { placeOf, type Place } from './placement';
import { pairCropUri, thumbForLocalId } from './provisionals';
import type { ReviewProps } from './ReviewList';
import type { Review } from './RowSheets';
import { motionMs } from '@/ui/motion';
import {
  aheadOf,
  answerWalk,
  captionFor,
  confident,
  currentOf,
  emptyWalk,
  joinWalk,
  orderRows,
  progressLabel,
  progressOf,
  rememberPhotos,
  shelfPosition,
  undoWalk,
  walkQueue,
  type Answer,
  type WalkState,
} from './walk';
import { WalkCard, type CardModel, type WalkKind } from './WalkCard';
import { WalkEnd } from './WalkEnd';

/**
 * After any answer the answers hold this long, with or without motion: a double tap is one answer, never an answer to the next
 * card the person has not seen. A timer lets go, never an animation, so the buttons cannot stick.
 */
const CHECKING_AGAIN = 'Checking that photo again…';
export const ANSWER_LOCK_MS = 2 * motionMs.quick;

type Checking = { kind: Exclude<WalkKind, 'needs'>; walk: WalkState };

export function ReviewWalk({ review, libraryId, onOpenResult, onScanBarcode, onSnapCover, onSeeAll }: ReviewProps & { review: Review; onSeeAll(): void }) {
  const { locations } = useLocationsList(libraryId);
  const { width, fontScale } = useWindowDimensions();
  const byId = useCardsStore((s) => s.byId);
  const cardsSkipped = useCardsStore((s) => s.skipped);
  const snaps = useStore(getPipelineStore(), (s) => s.snaps);
  // The snap store is read alongside the receipts: a photo's still and boxes are saved as its receipt moves on.
  // eslint-disable-next-line react-hooks/exhaustive-deps
  const stored = useMemo(() => [...getSnapStore().list()], [snaps]);
  const [checking, setChecking] = useState<Checking | null>(null);
  const [direction, setDirection] = useState<'forward' | 'back'>('forward');

  const places = useMemo(() => {
    const out: Record<string, Place | null> = {};
    // Rows the person skipped stay placed, so the walk still knows which photo each answered card came from (the caption).
    for (const c of [...review.list, ...Object.values(cardsSkipped), ...review.skipped.map((r) => r.candidate)]) out[c.id] = placeOf(c, { snaps, stored });
    return out;
  }, [review.list, review.skipped, cardsSkipped, snaps, stored]);
  // The list first: it shows the number of copies asked for, which the raw row does not have yet.
  const find = (id: string): CandidateDto | undefined => review.list.find((c) => c.id === id) ?? byId[id] ?? cardsSkipped[id] ?? review.skipped.find((r) => r.candidate.id === id)?.candidate;
  const exists = (id: string) => !!byId[id] || (!!cardsSkipped[id] && !review.serverGone.has(id));

  // The rows that need the person join the saved walk at its end; the order already walked never changes.
  const queue = walkQueue(review.list, review.draft, places).map((c) => c.id);
  const queueKey = queue.join('|');
  const needs = new Set(queue);
  const walk = joinWalk(review.walk, queue);
  const { updateWalk } = review;
  useEffect(() => {
    if (queue.length > 0) updateWalk((w) => joinWalk(w, queue));
    // The key stands for the queue.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [queueKey, updateWalk]);
  const current = currentOf(walk, (id) => needs.has(id), exists);
  // The card on screen is the walk's place: it stays on screen if the server skips it or Fix it rematches it, and the walk comes
  // back to it after a trip to the camera or a restart.
  useEffect(() => {
    if (current && current !== walk.place) updateWalk((w) => ({ ...w, place: current }));
  }, [current, walk.place, updateWalk]);
  // Each card's photo is noted in the walk while it is known: a row's receipt goes once it is answered.
  useEffect(() => {
    if (rememberPhotos(walk, places) !== walk) updateWalk((w) => rememberPhotos(w, places));
  }, [walk, places, updateWalk]);
  const reachedEnd = !current && !review.loading && !review.settling;
  useEffect(() => {
    // Nothing to review (or the scan was just added) is not the end of a walk: no walk is saved for it.
    if (reachedEnd && !walk.ended && review.sessionId && review.list.length > 0) updateWalk((w) => ({ ...w, ended: true }));
  }, [reachedEnd, walk.ended, review.sessionId, review.list.length, updateWalk]);
  const atEnd = walk.ended || reachedEnd;

  // "Check them": the same card walk over the confident rows, or the rows you own. It lives only while it runs.
  const checkIds = useMemo(() => {
    if (!checking) return [];
    // Rows already answered on the walk are not checked again: the count on the end and this walk agree.
    const answered = new Set(review.walk.stack.map((a) => a.id));
    const rows = (checking.kind === 'owned' ? review.groups.owned : review.list.filter((c) => confident(c, review.draft))).filter((c) => !answered.has(c.id));
    return orderRows(rows, places).map((c) => c.id);
  }, [checking, review.groups.owned, review.list, review.draft, review.walk.stack, places]);
  const checkSet = new Set(checkIds);
  const checkWalk = checking ? joinWalk(checking.walk, checkIds) : null;
  // A check walk with nothing left is over: the end shows again.
  const checkCurrent = checkWalk ? currentOf(checkWalk, (id) => checkSet.has(id), exists) : null;
  // Like the main walk, a check walk keeps what it has joined and the card on screen: a row that arrives later (a newer photo's) is
  // placed among the cards not yet seen, never in front of the card the person is on.
  if (checking && checkWalk) {
    const shown = currentOf(checkWalk, (id) => checkSet.has(id), exists);
    if (checkWalk !== checking.walk || (shown && shown !== checkWalk.place)) setChecking({ ...checking, walk: { ...checkWalk, place: shown ?? checkWalk.place } });
  }

  const reading = review.reading;

  const photos = useMemo(() => {
    // In the order the walk visits them: the photo taken last is Photo 1.
    const seen = new Set<string>();
    for (const id of walk.order) {
      const place = places[id];
      if (place?.still) seen.add(place.snapId);
    }
    return [...seen];
  }, [walk.order, places]);

  // The photo of every card the walk knows, answered ones included (see rememberPhotos), and when the walk opened.
  const known = { ...walk.seen, ...Object.fromEntries(Object.entries(places).filter(([, p]) => !!p)) };
  const [now] = useState(() => Date.now());

  const modelOf = (c: CandidateDto, kind: WalkKind): CardModel => {
    const place = places[c.id] ?? null;
    const pre = preselectedOf(c);
    const alternatives = groupOf(c) === 'pick' ? alternativesOf(c) : [];
    const options: MatchOption[] =
      alternatives.length > 0
        ? alternatives.map((r) => ({ release: r, coverUri: alternativeCoverOf(r), owned: ownedCountOf(r) > 0 ? `You own ${ownedCountOf(r)}` : null, reason: pre?.releaseId === r.id ? pre.reason : null }))
        : c.release
          ? [{ release: c.release, coverUri: alternativeCoverOf(c.release), owned: c.alreadyOwnedCount > 0 ? `You own ${c.alreadyOwnedCount}${c.ownedAt[0] ? ` · ${c.ownedAt[0]}` : ''}` : null, reason: null }]
          : [];
    const staged = review.draft.picks[c.id] ?? pre?.releaseId;
    const initialIndex = Math.max(0, options.findIndex((o) => o.release.id === staged));
    const photoIndex = place ? photos.indexOf(place.snapId) : -1;
    const thumb = thumbForLocalId(snaps, c.localId);
    return {
      c,
      kind,
      place,
      options,
      initialIndex,
      serverSkipped: !byId[c.id] && !!cardsSkipped[c.id],
      position: shelfPosition(c, [...review.list, ...Object.values(cardsSkipped)], places),
      from: kind === 'needs' ? captionFor(c.id, walk.order, known, now) : null,
      photo: photos.length > 1 && photoIndex >= 0 ? { index: photoIndex + 1, count: photos.length } : null,
      cropUri: place?.cropUri ?? pairCropUri(c, thumb),
      ...(thumb ? { localThumb: thumb } : {}),
    };
  };

  const lock = useRef(false);
  /** One answer at a time: taps inside the lock are dropped. */
  const once =
    <A extends unknown[]>(answer: (...args: A) => unknown) =>
    (...args: A) => {
      if (lock.current) return;
      lock.current = true;
      setTimeout(() => {
        lock.current = false;
      }, ANSWER_LOCK_MS);
      void answer(...args);
    };

  /** Records an answer on the walk that is running. */
  const record = (answer: Answer) => {
    setDirection('forward');
    if (checking) setChecking({ ...checking, walk: answerWalk(joinWalk(checking.walk, checkIds), answer) });
    else updateWalk((w) => answerWalk(w, answer));
  };
  const onAdd = (c: CandidateDto, release: ReleaseDto | null) => {
    const prev = review.draft.checked[c.id];
    record({ id: c.id, kind: 'accepted', ...(release ? { releaseId: release.id } : {}), ...(checking ? (prev === undefined ? {} : { prevChecked: prev }) : { prevChecked: prev ?? false }) });
    void review.accept(c, release);
  };
  const onNotThis = async (c: CandidateDto) => {
    const prev = review.draft.checked[c.id];
    if (await review.skip(c)) record({ id: c.id, kind: 'skipped', ...(prev === undefined ? {} : { prevChecked: prev }) });
  };
  const onLeave = (c: CandidateDto) => {
    const prev = review.draft.checked[c.id];
    review.tick(c, false);
    record({ id: c.id, kind: 'left', ...(prev === undefined ? {} : { prevChecked: prev }) });
  };
  const onFixed = (c: CandidateDto) => {
    // Picking another match in Fix it accepts the row on the server: that is this card's answer.
    const fresh = useCardsStore.getState().byId[c.id];
    if (fresh?.decision === 'accepted' && c.decision !== 'accepted') {
      review.tick(fresh, true);
      record({ id: c.id, kind: 'accepted', prevChecked: false });
    }
  };
  const onUndo = async () => {
    setDirection('back');
    if (!checking) return review.undoLast(find);
    const { state, answer } = undoWalk(joinWalk(checking.walk, checkIds));
    if (answer && (await review.reverse(answer, find(answer.id)))) setChecking({ ...checking, walk: state });
  };
  const onCheck = (kind: Checking['kind']) => {
    setDirection('forward');
    setChecking({ kind, walk: emptyWalk() });
  };

  const extras = (
    <>
      {review.celebration ? <CommitCelebration key={review.celebration.key} message={review.celebration.message} onDone={review.dismissCelebration} /> : null}
      {review.toast ? <Snackbar message={review.toast.message} actionLabel={review.toast.canUndo ? 'Undo' : undefined} onAction={() => void review.undo()} /> : null}
    </>
  );

  // Nothing to show until the server says what it chose instead of the discarded card: not the end, and not nothing.
  if (review.settling && !(checking ? checkCurrent : current)) {
    return (
      <Screen>
        <LoadingState label={CHECKING_AGAIN} />
        {extras}
      </Screen>
    );
  }

  if (review.list.length === 0 && review.skipped.length === 0) {
    return (
      <Screen>
        {review.loading ? <LoadingState label="Loading what you scanned…" /> : null}
        {review.loadError ? (
          <Text tone="danger" accessibilityRole="alert">
            {review.loadError}
          </Text>
        ) : null}
        <LostPhotos libraryId={libraryId} />
        {review.committing && !review.loading ? <LoadingState label="Loading…" /> : null}
        {review.loading || review.committing || review.lost ? null : reading ? (
          // A photo still being read is not nothing.
          <LoadingState label={reading} />
        ) : (
          <EmptyState title="Nothing to review." body="Scan something and it shows up here." animation="empty-library" />
        )}
        {extras}
      </Screen>
    );
  }

  const cardId = checking ? checkCurrent : atEnd ? null : current;
  const card = cardId ? find(cardId) : undefined;
  if (card) {
    const running = checking && checkWalk ? checkWalk : walk;
    const stillNeeds = checking ? (id: string) => checkSet.has(id) : (id: string) => needs.has(id);
    return (
      <WalkCard
        model={modelOf(card, checking?.kind ?? 'needs')}
        direction={direction}
        progress={progressLabel(progressOf(running, stillNeeds, card.id))}
        canUndo={running.stack.length > 0}
        onUndo={once(onUndo)}
        reading={checking ? null : reading}
        review={review}
        locations={locations}
        onAdd={once(onAdd)}
        onNotThis={once(onNotThis)}
        onLeave={once(onLeave)}
        onFixed={onFixed}
        onStop={checking ? () => setChecking(null) : undefined}
        onOpenPhoto={onOpenResult}
        onScanBarcode={review.canAdd ? onScanBarcode : undefined}
        onSnapCover={review.canAdd ? onSnapCover : undefined}
        width={width}
        fontScale={fontScale}
      />
    );
  }

  const answered = walk.stack;
  const ownedUnticked = review.groups.owned.filter((c) => !review.isChecked(c)).length;
  return (
    <Screen>
      {review.loadError ? (
        <Text tone="danger" accessibilityRole="alert">
          {review.loadError}
        </Text>
      ) : null}
      <WalkEnd
        review={review}
        locations={locations}
        counts={{
          confident: review.list.filter((c) => confident(c, review.draft) && !answered.some((a) => a.id === c.id)).length,
          picked: answered.filter((a) => a.kind === 'accepted' && !!byId[a.id]).length,
          owned: ownedUnticked,
          walked: answered.length,
        }}
        more={walk.ended ? aheadOf(walk, (id) => needs.has(id), null).length : 0}
        reading={reading}
        onMore={() => updateWalk((w) => ({ ...w, ended: false }))}
        onCheck={onCheck}
        onSeeAll={onSeeAll}
        onUndo={(checkWalk ?? walk).stack.length > 0 && review.canAdd ? once(onUndo) : undefined}
      />
      <LostPhotos libraryId={libraryId} />
      {extras}
    </Screen>
  );
}
