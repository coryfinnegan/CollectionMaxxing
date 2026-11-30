// The note a save leaves on the item view ("Saved. You already have 1 on Blu-ray."), shown as a toast for a few seconds.
import { useEffect } from 'react';
import { Snackbar } from '@/ui';
import { useSavedNote } from './useItem';

const VISIBLE_MS = 6_000;

export function SavedNote({ id }: { id: string }) {
  const note = useSavedNote((s) => s.note);
  const setNote = useSavedNote((s) => s.setNote);
  useEffect(() => {
    if (!note) return;
    const timer = setTimeout(() => setNote(null), VISIBLE_MS);
    return () => clearTimeout(timer);
  }, [note, setNote]);
  return note?.itemId === id ? <Snackbar message={note.message} /> : null;
}
