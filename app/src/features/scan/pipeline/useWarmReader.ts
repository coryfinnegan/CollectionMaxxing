// Wakes the shelf reader while the scanner is showing (#832), and when the app comes to the front signed in (#873).
import { useEffect } from 'react';
import { AppState } from 'react-native';
import { getRecognition } from '../recognition/device';
import { appReaderWarmer, type ReaderWarmer } from './warmReader';

export function useWarmReader(active: boolean, warmer?: ReaderWarmer): void {
  useEffect(() => {
    if (!active) return undefined;
    const current = warmer ?? appReaderWarmer(() => getRecognition().store.shelfReader());
    current.opened();
    return () => current.closed();
  }, [active, warmer]);
}

/** Wakes the reader when the app comes to the foreground while signed in; the warmer keeps the floor and checks that the server reads shelves. */
export function useWarmReaderOnForeground(signedIn: boolean, warmer?: ReaderWarmer): void {
  useEffect(() => {
    if (!signedIn) return undefined;
    const current = warmer ?? appReaderWarmer(() => getRecognition().store.shelfReader());
    const subscription = AppState.addEventListener('change', (state) => {
      if (state === 'active') current.foregrounded();
    });
    return () => subscription.remove();
  }, [signedIn, warmer]);
}
