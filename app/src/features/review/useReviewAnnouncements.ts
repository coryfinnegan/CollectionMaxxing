// What happens on Review without a tap is said to VoiceOver, which ignores live regions: a photo still being read, and a card that
// arrives once it has been.
import { useEffect, useRef } from 'react';
import { announceForScreenReader } from '@/lib/a11y/announce';
import { titleOf, type Review } from './RowSheets';

export function useReviewAnnouncements({ reading, list, loading }: Pick<Review, 'reading' | 'list' | 'loading'>) {
  useEffect(() => {
    if (reading) announceForScreenReader(reading);
  }, [reading]);

  // The rows already known. Undefined until the session has loaded: what was there when Review opened is not news.
  const known = useRef<Set<string> | undefined>(undefined);
  useEffect(() => {
    if (loading) return;
    if (known.current) {
      const fresh = list.filter((c) => !known.current!.has(c.id));
      if (fresh.length > 0) announceForScreenReader(fresh.map((c) => `Added to review: ${titleOf(c)}`).join('. '));
    }
    known.current = new Set([...(known.current ?? []), ...list.map((c) => c.id)]);
  }, [list, loading]);
}
