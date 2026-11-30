// The note a save leaves on the item view ("Saved. You already have 1 on Blu-ray."), shown once as a toast for a few seconds.
// The view takes the note out of the store as soon as it has it, so leaving and coming back never shows it again. It may
// already be mounted under the edit screen (going back reveals it), so it listens to the store as well as reading it on mount.
import { useEffect, useState } from 'react';
import { Snackbar } from '@/ui';
import { useSavedNote } from './useItem';

const VISIBLE_MS = 6_000;

const takeFor = (id: string): string | null => {
  const { note, setNote } = useSavedNote.getState();
  if (note?.itemId !== id) return null;
  setNote(null);
  return note.message;
};

export function SavedNote({ id }: { id: string }) {
  const [message, setMessage] = useState<string | null>(() => takeFor(id));

  useEffect(() => {
    // A note that arrived between render and subscribing, and every one after it.
    const take = () => {
      const taken = takeFor(id);
      if (taken) setMessage(taken);
    };
    take();
    return useSavedNote.subscribe(take);
  }, [id]);

  useEffect(() => {
    if (!message) return;
    const timer = setTimeout(() => setMessage(null), VISIBLE_MS);
    return () => clearTimeout(timer);
  }, [message]);

  return message ? <Snackbar message={message} /> : null;
}
