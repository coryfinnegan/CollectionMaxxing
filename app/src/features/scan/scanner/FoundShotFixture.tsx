// E2E-only fixture: the scanner after a shelf snap, as the phone shows it (#872): the photo with each found spine outlined, the count
// line, the two buttons and the bar. Reached as /scan-found, which production builds redirect away from; nothing links here. The pieces
// are the real ones: only the photo (the first one in the phone's snap store, which the visual spec seeds with a drawn shelf) and the
// counts are fixed. The scanner itself has no web camera, so this is the way to look at the held photo in a browser.
// First: this module needs Unistyles configured before it runs (#305).
import '@/theme/unistyles';
import { View } from 'react-native';
import { StyleSheet } from 'react-native-unistyles';
import { getSnapStore } from '../pipeline/snapStore';
import { ReceiptBar } from '../tray/ReceiptBar';
import { FoundPanel, FoundPhoto } from './FoundShot';

const nop = () => undefined;

export function FoundShotFixture() {
  const snap = getSnapStore().list()[0];
  if (!snap) return null;
  const boxes = snap.items.map((item) => ({ key: item.localId, box: item.box }));
  return (
    <View style={styles.screen}>
      <FoundPhoto uri={snap.stillUri} size={{ width: snap.width, height: snap.height }} boxes={boxes} />
      <FoundPanel phase="final" count={boxes.length} onKeepScanning={nop} onReview={nop} />
      <ReceiptBar online items={45} processing={14} problem={null} notice={null} counters={{ captured: 45, added: 2, toReview: 45, owned: 3, skipped: 0 }} onReview={nop} />
    </View>
  );
}

const styles = StyleSheet.create((theme) => ({
  screen: { flex: 1, backgroundColor: theme.fixed.black },
}));
