// Item edit: format, platform and edition (#905), status, condition, completeness (games only, #441), location, notes, acquired date, lent-to.
// Saves with If-Match from the ETag the form opened with, and sends only what the person changed. The form holds its
// own snapshot of the item, so a refetch behind it (a refocused browser tab, the refresh after a refused save) never
// swaps the version being edited. A 412 keeps the user's edits on screen and offers Reload, the one thing that takes
// the newer version. A change to the Edition group is a rematch, sent first; the PATCH then carries the ETag the rematch
// returned. If the rematch is refused nothing else is sent. A save that changed only the Edition group sends no PATCH.
import { useQuery } from '@tanstack/react-query';
import { useState } from 'react';
import { View } from 'react-native';
import { listPlatforms } from '@/api/generated/catalog/catalog';
import type { ItemCompleteness, ItemCondition, ItemDto, ItemStatus, ReleaseFormat } from '@/api/generated/models';
import { localDateString } from '@/lib/dates';
import { ApiError } from '@/lib/http';
import { useGoBackOr } from '@/lib/navigation';
import { AcquiredField } from './AcquiredField';
import { completenesses, completenessLabels, conditionLabels, conditions, formatLabels } from '@/features/library/labels';
import { flattenTree } from '@/features/locations/tree';
import { useActiveLibraryId, useLocationsList } from '@/features/locations/useLocations';
import { LibraryLoading } from '@/features/onboarding/LibraryLoading';
import { friendlyError } from '@/lib/problem';
import { spacing } from '@/theme/tokens';
import { Button, Card, Chip, EmptyState, ListRow, LoadingState, Screen, Sheet, Text, TextField } from '@/ui';
import { breadcrumb } from './breadcrumb';
import { buildRematch, EDITION_MAX, editionFromRelease, editionProblem, otherCopiesNote, PARTIAL_SAVE, type EditionForm } from './edition';
import { buildPatch, formFromItem, isEmptyPatch, isValidDate, lentToMissing, type ItemForm } from './etag';
import { formatsForKind } from './formatsByKind';
import { StatusChips } from './StatusChips';
import { useItemDetail, useItemMutations, useSavedNote } from './useItem';

/** `startAs` opens the form with that status already chosen: Lend… on the item screen opens it as Lent out, ready for a name. */
export function ItemEditScreen({ id, startAs }: { id: string; startAs?: ItemStatus }) {
  const { libraryId, isLoading } = useActiveLibraryId();
  if (isLoading || !libraryId) {
    return (
      <Screen>
        <LibraryLoading label="Loading this item…" />
      </Screen>
    );
  }
  return <EditLoader libraryId={libraryId} id={id} startAs={startAs} />;
}

function EditLoader({ libraryId, id, startAs }: { libraryId: string; id: string; startAs?: ItemStatus }) {
  const { detail, etag, isLoading, error, refetch } = useItemDetail(libraryId, id);
  if (isLoading) {
    return (
      <Screen>
        <LoadingState label="Loading this item…" />
      </Screen>
    );
  }
  // Only a missing item is an error here. A refetch that fails behind an open form leaves the form alone.
  if (!detail || !etag) {
    return (
      <Screen>
        <EmptyState
          title="Couldn't load this item"
          body={friendlyError(error)}
          actionLabel="Try again"
          onAction={() => refetch()}
        />
      </Screen>
    );
  }
  return <EditForm libraryId={libraryId} id={id} detail={detail} etag={etag} refetch={refetch} startAs={startAs} />;
}

type FormProps = {
  libraryId: string;
  id: string;
  startAs?: ItemStatus;
  detail: NonNullable<ReturnType<typeof useItemDetail>['detail']>;
  etag: string;
  refetch: ReturnType<typeof useItemDetail>['refetch'];
};

/** The version of the item the form opened with: what edits are measured against, and the ETag a save carries. */
type Snapshot = { item: ItemDto; etag: string; edition: EditionForm };

function EditForm({ libraryId, id, detail, etag, refetch, startAs }: FormProps) {
  // Taken once, when the form opens. The live `detail` and `etag` move whenever the item is refetched; this does not,
  // except when the person taps Reload on the "someone changed this" card.
  const [snapshot, setSnapshot] = useState<Snapshot>(() => ({ item: detail.item, etag, edition: editionFromRelease(detail.release) }));
  const leave = useGoBackOr(`/item/${id}`);
  const { locations } = useLocationsList(libraryId);
  const { update, rematch } = useItemMutations(libraryId);
  const platforms = useQuery({
    queryKey: ['catalog-platforms'],
    enabled: detail.work.kind === 'game',
    queryFn: async () => {
      const response = await listPlatforms();
      return response.status === 200 ? response.data.items : [];
    },
  });
  const [edition, setEdition] = useState<EditionForm>(snapshot.edition);
  const [editionError, setEditionError] = useState<string | null>(null);
  const setSavedNote = useSavedNote((s) => s.setNote);
  const [saving, setSaving] = useState(false);
  const [form, setForm] = useState<ItemForm>(() => ({ ...formFromItem(snapshot.item), ...(startAs ? { status: startAs } : {}) }));
  const [picking, setPicking] = useState(false);
  const [conflict, setConflict] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [dateError, setDateError] = useState<string | null>(null);
  const [lentToError, setLentToError] = useState<string | null>(null);
  const set = <K extends keyof ItemForm>(key: K, value: ItemForm[K]) => setForm((f) => ({ ...f, [key]: value }));

  const save = () => {
    setError(null);
    setConflict(false);
    // The native picker can only produce a real date; this guards the web's typed field.
    if (!isValidDate(form.acquiredOn.trim())) {
      setDateError('Use the format 2024-06-02.');
      return;
    }
    setDateError(null);
    if (lentToMissing(form, snapshot.item)) {
      setLentToError('Say who has it.');
      return;
    }
    setLentToError(null);
    const patch = buildPatch({ ...form, acquiredOn: form.acquiredOn.trim() }, snapshot.item, localDateString());
    const rematchBody = buildRematch(edition, snapshot.edition);
    if (edition.edition.trim().length > EDITION_MAX) {
      setEditionError(editionProblem('item.edition_too_long'));
      return;
    }
    setEditionError(null);
    // Nothing changed, so there is nothing that could write over anyone else's version.
    if (isEmptyPatch(patch) && Object.keys(rematchBody).length === 0) {
      leave();
      return;
    }
    void submit(rematchBody, patch);
  };

  /** The rematch first, then the PATCH with the ETag the rematch returned. A refused rematch ends it: nothing else is sent. */
  const submit = async (rematchBody: ReturnType<typeof buildRematch>, patch: ReturnType<typeof buildPatch>) => {
    setSaving(true);
    let item = snapshot.item;
    let current = snapshot.etag;
    let others: number | null | undefined;
    let rematchDone = false;
    const saved: EditionForm = { ...edition, edition: edition.edition.trim() };
    try {
      if (Object.keys(rematchBody).length > 0) {
        const answer = await rematch.mutateAsync({ id, data: rematchBody, etag: current });
        item = answer.item;
        current = answer.etag;
        others = answer.item.otherCopiesOnRelease;
        rematchDone = true;
        // The rematch is done: a retry after a failed PATCH must not send it again.
        setSnapshot({ item, etag: current, edition: saved });
      }
      if (!isEmptyPatch(patch)) {
        const answer = await update.mutateAsync({ id, data: patch, etag: current });
        if (answer.status === 200) {
          item = answer.data;
          current = answer.headers.get('etag') ?? current;
        }
      }
      // The item view says it, since the form closes like after every other save.
      const note = otherCopiesNote(others, edition.format, saved.edition);
      if (note) setSavedNote({ itemId: id, message: note });
      leave();
    } catch (e) {
      if (e instanceof ApiError && e.status === 412) setConflict(true);
      if (rematchDone) setError(PARTIAL_SAVE);
      else if (!(e instanceof ApiError && e.status === 412)) {
        setError((e instanceof ApiError ? editionProblem(e.problem.code) : null) ?? friendlyError(e));
      }
    } finally {
      setSaving(false);
    }
  };

  const reload = async () => {
    const result = await refetch();
    // A failed refetch still carries the data it had before; that is not the newer version.
    const fresh = !result.isError && result.data?.status === 200 ? result.data : undefined;
    const freshEtag = fresh?.headers.get('etag');
    if (!fresh || !freshEtag) {
      setError("Couldn't reload. Check your connection and try again.");
      return;
    }
    const freshEdition = editionFromRelease(fresh.data.release);
    setSnapshot({ item: fresh.data.item, etag: freshEtag, edition: freshEdition });
    setForm(formFromItem(fresh.data.item));
    setEdition(freshEdition);
    setEditionError(null);
    setError(null);
    setConflict(false);
  };

  return (
    <Screen subtitle={detail.item.customTitle ?? detail.work.title} keyboardAvoiding>
      {conflict ? (
        <Card>
          <Text tone="danger" accessibilityRole="alert">Someone changed this. Reload?</Text>
          <Text variant="caption" tone="muted">
            Your edits are still here. Reloading replaces them with the latest version.
          </Text>
          <Button label="Reload" variant="secondary" onPress={reload} />
        </Card>
      ) : null}

      {formatsForKind(detail.work.kind).length > 0 ? (
        <Group label="Format">
          {formatsForKind(detail.work.kind).map((f: ReleaseFormat) => (
            <Chip key={f} label={formatLabels[f]} accessibilityLabel={`Format ${formatLabels[f]}`} selected={edition.format === f} onPress={() => setEdition((e) => ({ ...e, format: f }))} />
          ))}
        </Group>
      ) : null}
      {detail.work.kind === 'game' && (platforms.data ?? []).length > 0 ? (
        <Group label="Platform">
          {(platforms.data ?? []).map((p) => (
            <Chip key={p.id} label={p.name} accessibilityLabel={`Platform ${p.name}`} selected={edition.platform === p.name} onPress={() => setEdition((e) => ({ ...e, platform: p.name }))} />
          ))}
        </Group>
      ) : null}
      <TextField label="Edition" value={edition.edition} onChangeText={(v) => setEdition((e) => ({ ...e, edition: v }))} placeholder="For example, Steelbook" error={editionError} />

      <Group label="Status">
        <StatusChips value={form.status} onChange={(s) => set('status', s)} />
      </Group>

      {form.status === 'lent' ? (
        <TextField label="Lent to" value={form.lentTo} onChangeText={(v) => set('lentTo', v)} placeholder="Sam" error={lentToError} />
      ) : null}

      <Group label="Condition">
        <Chip label="Not set" accessibilityLabel="Condition not set" selected={form.condition === null} onPress={() => set('condition', null)} />
        {conditions.map((c: Exclude<ItemCondition, null>) => (
          <Chip key={c} label={conditionLabels[c]} accessibilityLabel={`Condition ${conditionLabels[c]}`} selected={form.condition === c} onPress={() => set('condition', c)} />
        ))}
      </Group>

      {detail.work.kind === 'game' ? (
        <Group label="Completeness">
          <Chip label="Not set" accessibilityLabel="Completeness not set" selected={form.completeness === null} onPress={() => set('completeness', null)} />
          {completenesses.map((c: Exclude<ItemCompleteness, null>) => (
            <Chip key={c} label={completenessLabels[c]} accessibilityLabel={`Completeness ${completenessLabels[c]}`} selected={form.completeness === c} onPress={() => set('completeness', c)} />
          ))}
        </Group>
      ) : null}

      <View style={{ gap: spacing.sm }}>
        <Text variant="label">Location</Text>
        <Button
          label={breadcrumb(locations, form.locationId)}
          accessibilityLabel={`Location: ${breadcrumb(locations, form.locationId)}. Change`}
          variant="secondary"
          onPress={() => setPicking(!picking)}
        />
        {picking ? (
          <Sheet title="Pick a location" onClose={() => setPicking(false)}>
            <ListRow
              title="Not placed"
              onPress={() => {
                set('locationId', null);
                setPicking(false);
              }}
            />
            {flattenTree(locations).map(({ location, depth }) => (
              <ListRow
                key={location.id}
                title={location.name}
                depth={depth}
                onPress={() => {
                  set('locationId', location.id);
                  setPicking(false);
                }}
              />
            ))}
          </Sheet>
        ) : null}
      </View>

      <AcquiredField value={form.acquiredOn} onChange={(v) => set('acquiredOn', v)} error={dateError} />
      <TextField label="Notes" value={form.notes} onChangeText={(v) => set('notes', v)} multiline />

      {error ? (
        <Text tone="danger" accessibilityRole="alert">
          {error}
        </Text>
      ) : null}

      <View style={{ flexDirection: 'row', gap: spacing.sm }}>
        <Button label="Save changes" haptic="commit" onPress={save} busy={saving} />
        <Button label="Cancel" variant="secondary" onPress={leave} />
      </View>
    </Screen>
  );
}

function Group({ label, children }: { label: string; children: React.ReactNode }) {
  return (
    <View style={{ gap: spacing.sm }}>
      <Text variant="label">{label}</Text>
      <View style={{ flexDirection: 'row', flexWrap: 'wrap', gap: spacing.sm }}>{children}</View>
    </View>
  );
}
