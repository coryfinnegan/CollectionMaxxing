// "Your copy": this item's own facts as plain rows. A row with nothing set is not shown; the Location row opens the Move sheet.
// First: this module needs Unistyles configured before it runs (#305).
import '@/theme/unistyles';
import { Pressable, View } from 'react-native';
import { StyleSheet } from 'react-native-unistyles';
import type { ItemDto, LocationDto, WorkKind } from '@/api/generated/models';
import { completenessLabels, conditionLabels, statusLabels } from '@/features/library/labels';
import { isInCollection } from '@/features/library/statuses';
import { Card, Chip, Text } from '@/ui';
import { breadcrumb } from './breadcrumb';

type YourCopyProps = {
  item: ItemDto;
  kind: WorkKind;
  locations: readonly LocationDto[];
  /** The names of the tags this item has, once they are known. */
  tagNames: string[];
  /** Only an editor can move the item, so only an editor gets a Location row that opens the Move sheet. */
  canEdit: boolean;
  onMove: () => void;
};

export function YourCopy({ item, kind, locations, tagNames, canEdit, onMove }: YourCopyProps) {
  // An item you have always has a place to be put; a wishlisted or sold one shows a place only if it has one.
  const showLocation = item.locationId !== null || (canEdit && isInCollection(item.status));
  return (
    <Card>
      <Text variant="heading">Your copy</Text>
      <Row label="Status" value={statusLabels[item.status]} />
      {showLocation ? <Row label="Location" value={breadcrumb(locations, item.locationId)} onPress={canEdit ? onMove : undefined} /> : null}
      {item.condition ? <Row label="Condition" value={conditionLabels[item.condition]} /> : null}
      {kind === 'game' && item.completeness ? <Row label="Completeness" value={completenessLabels[item.completeness]} /> : null}
      {item.acquiredOn ? <Row label="Acquired" value={item.acquiredOn} /> : null}
      {item.status === 'lent' && item.lentTo ? <Row label="Lent to" value={item.lentTo} /> : null}
      {tagNames.length > 0 ? (
        <View style={styles.row}>
          <Text tone="muted" style={styles.label}>
            Tags
          </Text>
          <View style={styles.tags}>
            {tagNames.map((name) => (
              <Chip key={name} label={name} />
            ))}
          </View>
        </View>
      ) : null}
      {item.notes ? <Row label="Notes" value={item.notes} /> : null}
    </Card>
  );
}

function Row({ label, value, onPress }: { label: string; value: string; onPress?: () => void }) {
  const body = (
    <View style={styles.row}>
      <Text tone="muted" style={styles.label}>
        {label}
      </Text>
      <Text style={styles.value}>{value}</Text>
      {onPress ? (
        <View accessibilityElementsHidden importantForAccessibility="no-hide-descendants" aria-hidden>
          <Text tone="muted">›</Text>
        </View>
      ) : null}
    </View>
  );
  return onPress ? (
    // The name starts with the visible label and carries the value, so a screen reader hears what is set and what the row does.
    <Pressable accessibilityRole="button" accessibilityLabel={`${label}, ${value}`} accessibilityHint="Choose a new location" onPress={onPress} style={styles.pressable}>
      {body}
    </Pressable>
  ) : (
    <View accessible accessibilityLabel={`${label}, ${value}`}>
      {body}
    </View>
  );
}

const styles = StyleSheet.create((theme) => ({
  row: { flexDirection: 'row', alignItems: 'center', gap: theme.spacing.md },
  pressable: { minHeight: 44, justifyContent: 'center' },
  label: { width: 110 },
  value: { flex: 1 },
  tags: { flex: 1, flexDirection: 'row', flexWrap: 'wrap', gap: theme.spacing.sm },
}));
