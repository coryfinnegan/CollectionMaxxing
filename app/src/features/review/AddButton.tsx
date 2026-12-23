// Review's one Add. While a photo has no card yet it waits, says why, and offers to add without that photo: adding closes the
// scan, and offline or with a slow server the wait has no end the person can see (#935).
import type { StyleProp, ViewStyle } from 'react-native';
import { Button, Text } from '@/ui';
import { addLabel } from './plan';
import type { Review } from './RowSheets';

export function AddButton({ review, style }: { review: Review; style?: StyleProp<ViewStyle> }) {
  const unread = review.unreadPhotos;
  const unsent = review.unsentPhotos;
  const reading = unread - unsent;
  return (
    <>
      {reading > 0 ? (
        <Text tone="muted">
          {reading === 1 ? '1 photo is still being read. Adding now leaves it out.' : `${reading} photos are still being read. Adding now leaves them out.`}
        </Text>
      ) : null}
      {unsent > 0 ? (
        <Text tone="muted">
          {unsent === 1 ? "1 photo hasn't been sent yet. It goes into your next scan." : `${unsent} photos haven't been sent yet. They go into your next scan.`}
        </Text>
      ) : null}
      <Button label={addLabel(review.count)} haptic="commit" busy={review.committing} disabled={review.count === 0 || unread > 0} style={style} onPress={() => void review.commit()} />
      {unread > 0 && review.count > 0 ? (
        <Button label={`${addLabel(review.count)} without ${unread === 1 ? 'it' : 'them'}`} variant="secondary" disabled={review.committing} onPress={() => void review.commit({ without: true })} />
      ) : null}
    </>
  );
}
