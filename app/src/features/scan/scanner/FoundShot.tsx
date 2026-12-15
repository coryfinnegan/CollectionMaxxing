// The shelf photo that stays on screen after a snap (#872): your own picture in the camera's place with each found spine outlined, one
// line saying how many, and the two ways on. The outlines are decoration; the count line is what VoiceOver reads (announced as it changes).
// First: this module needs Unistyles configured before it runs (#305).
import '@/theme/unistyles';
import { useEffect, useState } from 'react';
import { Image, View, type LayoutChangeEvent } from 'react-native';
import { StyleSheet } from 'react-native-unistyles';
import type { Rect } from '@/native/cm-vision';
import { announceForScreenReader } from '@/lib/a11y/announce';
import { Button, Text } from '@/ui';
import { foundLine, KEEP_SCANNING_LABEL, type FoundPhase } from '../cards/copy';
import { boxOverlay, type Size } from '../detail/overlay';

/** The photo, drawn contained in the space between the controls and the buttons, with each box outlined in the lit style, and the PC reader's approximate boxes in a softer one: dashed and pale (#924). */
export function FoundPhoto({ uri, size, boxes }: { uri: string; size: Size | undefined; boxes: { key: string; box?: Rect; soft?: boolean }[] }) {
  const [frame, setFrame] = useState<Size | undefined>();
  const onLayout = (event: LayoutChangeEvent) => {
    const { width, height } = event.nativeEvent.layout;
    setFrame((was) => (was && was.width === width && was.height === height ? was : { width, height }));
  };
  return (
    <View testID="found-photo" onLayout={onLayout} style={styles.photo}>
      <Image source={{ uri }} resizeMode="contain" style={styles.fill} accessibilityLabel="Your photo of the shelf" accessibilityIgnoresInvertColors />
      {frame && size
        ? [...boxes].sort((a, b) => Number(!!b.soft) - Number(!!a.soft)).map(({ key, box, soft }) => {
            const placed = boxOverlay(box, frame, size);
            return placed ? (
              <View
                key={key}
                testID={soft ? 'found-box-soft' : 'found-box'}
                accessible={false}
                importantForAccessibility="no-hide-descendants"
                style={styles.outline(placed)}
              >
                <View style={soft ? styles.softLine : styles.lit} />
              </View>
            ) : null;
          })
        : null}
    </View>
  );
}

/** The count line and the two buttons. Both work from the first moment: nothing here waits for a read. */
export function FoundPanel({
  phase,
  count,
  reviewLabel,
  reviewDisabled = false,
  onKeepScanning,
  onReview,
}: {
  phase: FoundPhase;
  /** How many this photo found: the line above the buttons. */
  count: number;
  /** The bar's own Review label (it counts the whole scan), so the one Review button says what Review will show. */
  reviewLabel: string;
  reviewDisabled?: boolean;
  onKeepScanning(): void;
  onReview(): void;
}) {
  const line = foundLine(phase, count);
  // VoiceOver ignores live regions: say the line whenever it changes.
  useEffect(() => {
    announceForScreenReader(line);
  }, [line]);
  return (
    <View style={styles.panel}>
      <Text variant="label" style={styles.line} accessibilityLiveRegion="polite">
        {line}
      </Text>
      <View style={styles.buttons}>
        <View style={styles.cell}>
          <Button label={KEEP_SCANNING_LABEL} variant="onDark" onPress={onKeepScanning} />
        </View>
        <View style={styles.cell}>
          <Button label={reviewLabel} onPress={onReview} disabled={reviewDisabled} />
        </View>
      </View>
    </View>
  );
}

const styles = StyleSheet.create((theme) => ({
  photo: { flex: 1, alignSelf: 'stretch' },
  fill: { width: '100%', height: '100%' },
  // The lit look of Review's photo window: a black hairline around a bright amber frame, readable on any shelf.
  outline: (placed: { left: number; top: number; width: number; height: number }) => ({
    position: 'absolute' as const,
    left: placed.left - 1,
    top: placed.top - 1,
    width: placed.width + 2,
    height: placed.height + 2,
    borderWidth: 1,
    borderColor: theme.fixed.black,
    borderRadius: theme.radius.sm + 1,
  }),
  lit: { flex: 1, borderWidth: 2, borderColor: theme.fixed.highlight, borderRadius: theme.radius.sm },
  softLine: { flex: 1, borderWidth: 1, borderStyle: 'dashed', borderColor: theme.fixed.white, borderRadius: theme.radius.sm },
  panel: { alignSelf: 'stretch', alignItems: 'center', gap: theme.spacing.md, paddingHorizontal: theme.spacing.lg, paddingBottom: theme.spacing.md },
  line: { color: theme.fixed.white, textAlign: 'center' },
  buttons: { flexDirection: 'row', gap: theme.spacing.md, alignSelf: 'stretch' },
  cell: { flex: 1 },
}));
