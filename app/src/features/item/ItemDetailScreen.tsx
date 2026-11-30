// Item detail (#896): a header band, one action row of at most two buttons (the move that fits where the item is, then Edit; or
// Edit and Lend it), "Your copy" as plain rows, the other copies, and a More sheet with the rare actions and Delete (which asks first).
// A move is one tap, one PATCH, with Undo.
// First: this module needs Unistyles configured before it runs (#305).
import '@/theme/unistyles';
import { useQuery } from '@tanstack/react-query';
import { useRouter } from 'expo-router';
import { useEffect, useState } from 'react';
import { Platform, View } from 'react-native';
import { StyleSheet, useUnistyles } from 'react-native-unistyles';
import { listTags } from '@/api/generated/tags/tags';
import type { ItemDetailDto, UpdateItemRequest } from '@/api/generated/models';
import { formatLabels, statusLabels } from '@/features/library/labels';
import { isInCollection } from '@/features/library/statuses';
import { flattenTree } from '@/features/locations/tree';
import { useActiveLibraryId, useLocationsList } from '@/features/locations/useLocations';
import { LibraryLoading } from '@/features/onboarding/LibraryLoading';
import { useMyRole } from '@/features/me/useMyRole';
import { boundScanStore } from '@/features/review/boundScan';
import { useReduceMotion } from '@/lib/a11y/useReduceMotion';
import { localDateString } from '@/lib/dates';
import { ApiError } from '@/lib/http';
import { useGoBackOr } from '@/lib/navigation';
import { friendlyError } from '@/lib/problem';
import { Button, Cover, EmptyState, ListRow, LoadingState, Screen, Sheet, Snackbar, Text } from '@/ui';
import { sharedCoverTag } from '@/ui/motion';
import { breadcrumb } from './breadcrumb';
import { headerThemeFromCover } from './coverColor';
import { DeleteSheet, LendSheet, MoreSheet } from './ItemSheets';
import { movesFor, patchFor, restoreOf, STATUS_MOVES, type StatusMoveName } from './statusMoves';
import { SavedNote } from './SavedNote';
import { UndoSnackbar } from './UndoSnackbar';
import { useCoverAccent } from './useCoverAccent';
import { useItemDetail, useItemMutations, useUndoStore } from './useItem';
import { YourCopy } from './YourCopy';

const MOVE_TOAST_MS = 10_000;

/** A move that worked: what the toast says, and the patch (with the version it produced) that takes it back. */
type DoneMove = { message: string; restore: UpdateItemRequest; etag: string | null };

export function ItemDetailScreen({ id }: { id: string }) {
  const { libraryId, isLoading } = useActiveLibraryId();
  if (isLoading || !libraryId) {
    return (
      <Screen>
        <LibraryLoading label="Loading this item…" />
      </Screen>
    );
  }
  return <Detail libraryId={libraryId} id={id} />;
}

function Detail({ libraryId, id }: { libraryId: string; id: string }) {
  const router = useRouter();
  const reduceMotion = useReduceMotion();
  const { theme } = useUnistyles();
  const { detail, etag, isLoading, isError, error, refetch } = useItemDetail(libraryId, id);
  const { locations } = useLocationsList(libraryId);
  const { update, remove } = useItemMutations(libraryId);
  const { canEdit } = useMyRole();
  const leave = useGoBackOr('/library');
  const setDeleted = useUndoStore((s) => s.setDeleted);
  const [moving, setMoving] = useState(false);
  const [lending, setLending] = useState(false);
  /** The sheet under the More button: its rows, or the Delete confirmation that follows them. */
  const [menu, setMenu] = useState<'more' | 'delete' | null>(null);
  // Tag names are the library's; the item itself carries only ids. Shared with the table's cache key.
  const tags = useQuery({
    queryKey: ['library-tags', libraryId],
    queryFn: async () => (await listTags(libraryId)).data as { items: { id: string; name: string }[] },
    select: (data) => data.items,
    enabled: (detail?.item.tagIds.length ?? 0) > 0,
  });
  const [message, setMessage] = useState<string | null>(null);
  const [done, setDone] = useState<DoneMove | null>(null);
  useEffect(() => {
    if (!done) return;
    const timer = setTimeout(() => setDone(null), MOVE_TOAST_MS);
    return () => clearTimeout(timer);
  }, [done]);
  // The header band takes its color from the cover when it can; without a cover
  // (or an unreadable one) it is the token surface, and either way the text on
  // it was contrast-checked. Detail screens only: lists never derive color.
  const accent = useCoverAccent(id, detail ? (detail.release.coverUrl ?? detail.work.coverUrl) : null);
  const header = accent ? headerThemeFromCover(accent, theme.fixed.white, theme.colors.ink) : null;

  if (isLoading) {
    return (
      <Screen>
        <LoadingState label="Loading this item…" />
      </Screen>
    );
  }
  if (isError || !detail || !etag) {
    return (
      <Screen>
        <EmptyState title="Couldn't load this item" body={friendlyError(error)} actionLabel="Try again" onAction={() => refetch()} />
        {/* The item this screen just deleted answers 404 from here on; Undo must outlive that. */}
        <UndoSnackbar />
      </Screen>
    );
  }

  const { item, work, release } = detail;
  const moves = movesFor(item.status);
  // "Also in your library" is what you have: a wishlisted or sold copy of the same work is not one of the copies.
  const otherCopies = detail.otherCopies.filter((copy) => isInCollection(copy.status));
  const copiesInLibrary = otherCopies.length + (isInCollection(item.status) ? 1 : 0);
  const title = item.customTitle ?? work.title;
  const facts = [formatLabels[release.format], release.platform?.name, release.year ?? work.originalYear, release.publisher]
    .filter(Boolean)
    .join(' · ');
  const coverUri = release.coverUrl ?? work.coverUrl;

  const move = (locationId: string | null) => {
    setMessage(null);
    update.mutate(
      { id, data: { locationId }, etag },
      {
        onSuccess: () => {
          setMoving(false);
          refetch();
        },
        onError: (e) => setMessage(friendlyError(e)),
      },
    );
  };

  // One tap, one PATCH with the version this screen loaded; the toast offers Undo, which sends the old values back.
  const runMove = (name: StatusMoveName) => {
    setMessage(null);
    setDone(null);
    const patch = patchFor(name);
    const restore = restoreOf(item, patch);
    update.mutate(
      { id, data: patch, etag },
      {
        onSuccess: (response) => setDone({ message: STATUS_MOVES[name].done, restore, etag: response.headers.get('etag') }),
        onError: (e) => setMessage(friendlyError(e)),
      },
    );
  };

  // Lend it: the same one PATCH as the edit form sends (status, borrower, the local day), saved at once, with Undo.
  const lend = (name: string) => {
    setMessage(null);
    setDone(null);
    const patch: UpdateItemRequest = { status: 'lent', lentTo: name, lentOn: localDateString() };
    const restore = restoreOf(item, patch);
    update.mutate(
      { id, data: patch, etag },
      {
        onSuccess: (response) => {
          setLending(false);
          setDone({ message: `Lent to ${name}`, restore, etag: response.headers.get('etag') });
        },
        onError: (e) => setMessage(friendlyError(e)),
      },
    );
  };

  const undoMove = () => {
    if (!done?.etag) return;
    setMessage(null);
    update.mutate(
      { id, data: done.restore, etag: done.etag },
      {
        onSuccess: () => setDone(null),
        onError: (e) => {
          setDone(null);
          setMessage(e instanceof ApiError && e.status === 412 ? "Couldn't undo. It changed since, so it stays as it is." : friendlyError(e));
        },
      },
    );
  };

  const del = () => {
    setMessage(null);
    remove.mutate(
      { id, etag },
      {
        onSuccess: () => {
          setDeleted({ libraryId, id, title });
          // With no history (a fresh load) this lands on the library, where the Undo snackbar waits.
          leave();
        },
        onError: (e) => setMessage(friendlyError(e)),
      },
    );
  };

  const canScan = canEdit && Platform.OS !== 'web' && !item.editionVerified;
  const scan = () => {
    boundScanStore.getState().bind({ libraryId, itemId: id, title, kind: 'itemBarcode' });
    router.push('/scanner');
  };
  const heroText = header ? styles.heroText(header.text) : undefined;
  const tagNames = (tags.data ?? []).filter((tag) => item.tagIds.includes(tag.id)).map((tag) => tag.name);

  return (
    <Screen title={title} showTitleOnPhone subtitle={facts} subtitleVariant="mono">
      <View style={styles.heroBand(header?.background ?? theme.colors.surface)} testID="Detail header">
        <Cover title={title} uri={coverUri} width={160} sharedTag={sharedCoverTag(reduceMotion, id)} />
        {work.creators.length ? (
          <Text variant="caption" tone="muted" style={heroText}>
            {work.creators.join(', ')}
          </Text>
        ) : null}
      </View>

      {item.editionVerified ? null : (
        <View style={styles.edition}>
          <Text variant="caption" tone="muted">
            Edition not checked
          </Text>
          {/* While More is open its own Scan the barcode row is the one on screen. */}
          {canScan && !menu ? <Button label="Scan the barcode" variant="secondary" style={styles.inline} onPress={scan} /> : null}
        </View>
      )}

      {message ? (
        <Text tone="danger" accessibilityRole="alert">
          {message}
        </Text>
      ) : null}

      {/* Viewers look; only owners and editors change things (the server refuses the rest with a 403). */}
      {canEdit && !lending ? (
        <View style={styles.actions}>
          {moves.primary ? (
            <Button label={STATUS_MOVES[moves.primary].label} haptic="commit" style={styles.fill} busy={update.isPending} onPress={() => runMove(moves.primary!)} />
          ) : null}
          <Button label="Edit" variant={moves.primary ? 'secondary' : 'primary'} style={styles.fill} onPress={() => router.push(`/item/${id}/edit`)} />
          {item.status === 'owned' ? <Button label="Lend it" variant="secondary" style={styles.fill} onPress={() => setLending(true)} /> : null}
        </View>
      ) : null}

      {canEdit && lending ? <LendSheet busy={update.isPending} onLend={lend} onClose={() => setLending(false)} /> : null}

      <YourCopy item={item} kind={work.kind} locations={locations} tagNames={tagNames} canEdit={canEdit} onMove={() => setMoving(true)} />

      {canEdit && moving ? (
        <Sheet title="Move to" onClose={() => setMoving(false)}>
          {flattenTree(locations).map(({ location, depth }) => (
            <ListRow
              key={location.id}
              title={location.name}
              depth={depth}
              subtitle={location.id === item.locationId ? 'Here now' : undefined}
              onPress={() => move(location.id)}
            />
          ))}
        </Sheet>
      ) : null}

      <OtherCopies
        copies={otherCopies}
        count={copiesInLibrary}
        locations={locations}
        onOpen={(copyId) => router.push(`/item/${copyId}`)}
      />

      {canEdit && menu === null ? <Button label="More" variant="secondary" onPress={() => setMenu('more')} /> : null}
      {canEdit && menu === 'more' ? (
        <MoreSheet
          moves={moves.more}
          canScan={canScan}
          disabled={update.isPending}
          onMove={(name) => {
            setMenu(null);
            runMove(name);
          }}
          onScan={() => {
            setMenu(null);
            scan();
          }}
          onDelete={() => setMenu('delete')}
          onClose={() => setMenu(null)}
        />
      ) : null}
      {canEdit && menu === 'delete' ? <DeleteSheet title={title} busy={remove.isPending} onDelete={del} onKeep={() => setMenu(null)} /> : null}

      {done ? <Snackbar message={done.message} actionLabel={done.etag ? 'Undo' : undefined} onAction={undoMove} /> : null}
      <SavedNote id={id} />
      <UndoSnackbar />
    </Screen>
  );
}

function OtherCopies({
  copies,
  count,
  locations,
  onOpen,
}: {
  copies: ItemDetailDto['otherCopies'];
  count: number;
  locations: Parameters<typeof breadcrumb>[0];
  onOpen: (itemId: string) => void;
}) {
  if (copies.length === 0) return null;
  return (
    <View style={styles.copies} testID="Other copies">
      <Text variant="heading">Also in your library</Text>
      <Text tone="muted">{`${count} ${count === 1 ? 'copy' : 'copies'} of this work`}</Text>
      {copies.map((copy) => (
        <ListRow
          key={copy.itemId}
          title={[formatLabels[copy.format], copy.platform].filter(Boolean).join(' · ')}
          subtitle={`${statusLabels[copy.status]} · ${breadcrumb(locations, copy.locationId)}`}
          onPress={() => onOpen(copy.itemId)}
        />
      ))}
    </View>
  );
}

const styles = StyleSheet.create((theme) => ({
  // The derived band color arrives per item, so it is a dynamic value; the shape stays in the sheet.
  heroBand: (backgroundColor: string) => ({
    alignItems: 'center',
    gap: theme.spacing.sm,
    padding: theme.spacing.lg,
    borderRadius: theme.radius.lg,
    backgroundColor,
  }),
  heroText: (color: string) => ({ color }),
  edition: { alignItems: 'center', gap: theme.spacing.sm },
  inline: { flexGrow: 0 },
  // The buttons of the action row share its width equally; a lone one takes it all.
  fill: { flex: 1 },
  actions: { flexDirection: 'row', gap: theme.spacing.sm },
  copies: { gap: theme.spacing.sm },
}));
