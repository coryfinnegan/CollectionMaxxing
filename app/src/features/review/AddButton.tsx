// Review's one Add. While a photo has no card yet it waits, says why, and offers to add without that photo: adding closes the
// scan, and offline or with a slow server the wait has no end the person can see (#935).
import type { StyleProp, ViewStyle } from 'react-native';
import { Button, Text } from '@/ui';
import { addLabel } from './plan';
import type { Review } from './RowSheets';

export function AddButton({ review, style }: { review: Review; style?: StyleProp<ViewStyle> }) {
  const unread = review.unreadPhotos;
  return (
    <>
      {unread > 0 ? (
        <Text tone="muted">
          {unread === 1
            ? '1 photo is still being read. Adding now leaves it out.'
            : `${unread} photos are still being read. Adding now leaves them out.`}
        </Text>
      ) : null}
      <Button label={addLabel(review.count)} haptic="commit" busy={review.committing} disabled={review.count === 0 || unread > 0} style={style} onPress={() => void review.commit()} />
      {unread > 0 && review.count > 0 ? (
        <Button label={unread === 1 ? 'Add without it' : 'Add without them'} variant="secondary" disabled={review.committing} onPress={() => void review.commit({ without: true })} />
      ) : null}
    </>
  );
}
