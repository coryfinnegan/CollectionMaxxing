// The item view's small sheets: Lend it (who has it), More (the rare actions) and the Delete confirmation.
// First: this module needs Unistyles configured before it runs (#305).
import '@/theme/unistyles';
import { useState } from 'react';
import { View } from 'react-native';
import { StyleSheet } from 'react-native-unistyles';
import { Button, ListRow, Sheet, TextField } from '@/ui';
import { STATUS_MOVES, type StatusMoveName } from './statusMoves';

/** Asks who has it, and lends on the spot: no edit form. */
export function LendSheet({ busy, onLend, onClose }: { busy: boolean; onLend: (name: string) => void; onClose: () => void }) {
  const [name, setName] = useState('');
  const [error, setError] = useState<string | null>(null);
  const submit = () => {
    if (!name.trim()) {
      setError('Say who has it.');
      return;
    }
    setError(null);
    onLend(name.trim());
  };
  return (
    <Sheet title="Lend it" onClose={onClose}>
      <TextField label="Lent to" value={name} onChangeText={setName} placeholder="Sam" error={error} autoFocus returnKeyType="done" onSubmitEditing={submit} />
      <Button label="Lend it" haptic="commit" busy={busy} onPress={submit} />
    </Sheet>
  );
}

type MoreSheetProps = {
  /** The status moves an item in this state has under More (Mark as missing, Sold or gave it away). */
  moves: StatusMoveName[];
  /** Whether the barcode scan is on offer (the phone, an edition not yet checked). */
  canScan: boolean;
  disabled: boolean;
  onMove: (name: StatusMoveName) => void;
  onScan: () => void;
  onDelete: () => void;
  onClose: () => void;
};

/** The rare actions, with Delete last and apart. */
export function MoreSheet({ moves, canScan, disabled, onMove, onScan, onDelete, onClose }: MoreSheetProps) {
  return (
    <Sheet title="More" onClose={onClose}>
      {moves.map((name) => (
        <ListRow key={name} title={STATUS_MOVES[name].label} onPress={disabled ? undefined : () => onMove(name)} />
      ))}
      {canScan ? <ListRow title="Scan the barcode" onPress={onScan} /> : null}
      {/* The last row's own bottom line is the divider above Delete; with no rows there is no line at all. */}
      <Button label="Delete" variant="danger" accessibilityHint="Asks you to confirm first" onPress={onDelete} />
    </Sheet>
  );
}

/** Delete asks first. Keep it is the way out. */
export function DeleteSheet({ title, busy, onDelete, onKeep }: { title: string; busy: boolean; onDelete: () => void; onKeep: () => void }) {
  return (
    <Sheet title={`Delete ${title}?`} onClose={onKeep}>
      <View style={styles.buttons}>
        <Button label="Delete" variant="danger" haptic="commit" busy={busy} accessibilityHint="Deletes it. Undo is offered after" onPress={onDelete} />
        <Button label="Keep it" variant="secondary" onPress={onKeep} />
      </View>
    </Sheet>
  );
}

const styles = StyleSheet.create((theme) => ({
  buttons: { flexDirection: 'row', gap: theme.spacing.sm },
}));
