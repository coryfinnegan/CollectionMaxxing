// Settings: Recognition, Appearance and Security. The iPhone shows all three; the web shows Appearance and Security.
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { useRouter } from 'expo-router';
import { useEffect, useState } from 'react';
import { logout } from '@/features/auth/api';
import { navigateTo } from '@/features/auth/navigation';
import { LibrarySwitcher } from '@/features/onboarding/LibrarySwitcher';
import { LeaveLibraryCard } from '@/features/onboarding/LeaveLibraryCard';
import { isWeb } from '@/lib/auth/session';
import { friendlyError } from '@/lib/problem';
import { Button, Card, ListRow, Screen, Text } from '@/ui';
import { EvalsRow } from '@/features/evals/EvalsRow';
import { AppearanceSection } from './AppearanceSection';
import { GetIphoneAppRow } from './GetIphoneAppRow';
import { useLockSetting } from './appLock';
import { clearLocalData } from './localData';
import { getBiometrics, getReaders, type Readers } from './services';
import { signOutThisDevice } from './unpair';

/** Who reads a photo, as the library's server says it can. */
function readingLines({ shelves, covers }: Readers): { what: string[]; note: string } {
  if (shelves && covers)
    return {
      what: ["Shelves and covers: your library's server"],
      note: "The photo goes to your library's server to be read. If it can't be reached, this iPhone reads the text on it.",
    };
  if (shelves)
    return {
      what: ["Shelves: your library's server", 'Covers: printed text'],
      note: "A shelf photo goes to your library's server to be read. This iPhone reads the text on a cover, and on a shelf when the server can't be reached.",
    };
  return { what: ['Shelves and covers: printed text'], note: 'This iPhone reads the text on each photo.' };
}

export function RecognitionSection() {
  const [readers, setReaders] = useState<Readers>();
  useEffect(() => {
    let live = true;
    const show = (next: Readers) => live && setReaders(next);
    // What the cached config says first, then what the server says now. Neither can be read where the camera module is missing.
    void (async () => {
      show(getReaders().current());
      show(await getReaders().refresh());
    })().catch(() => undefined);
    return () => {
      live = false;
    };
  }, []);
  const lines = readers && readingLines(readers);
  return (
    <Card>
      <Text variant="heading">Recognition</Text>
      {lines?.what.map((line) => (
        <Text key={line}>{line}</Text>
      ))}
      {lines ? <Text tone="muted">{lines.note}</Text> : null}
      <EvalsRow />
    </Card>
  );
}

function FaceIdRow() {
  const enabled = useLockSetting((s) => s.enabled);
  const setEnabled = useLockSetting((s) => s.set);
  const reload = useLockSetting((s) => s.reload);
  const [canLock, setCanLock] = useState(true);
  useEffect(() => {
    reload();
    void getBiometrics().isAvailable().then(setCanLock);
  }, [reload]);
  return (
    <>
      <Text>{enabled ? 'Face ID lock is on. CollectionMaxxing asks for Face ID when you open it or come back after a short while.' : 'Face ID lock is off.'}</Text>
      {!canLock ? <Text tone="muted">Set up Face ID or a passcode in iOS Settings to use the lock.</Text> : null}
      <Button
        label={enabled ? 'Turn off Face ID lock' : 'Turn on Face ID lock'}
        variant="secondary"
        onPress={() => setEnabled(!enabled)}
      />
    </>
  );
}

export function SecuritySection() {
  const router = useRouter();
  const queryClient = useQueryClient();
  const [confirming, setConfirming] = useState(false);
  const [message, setMessage] = useState<string | null>(null);

  const signOut = useMutation({
    // Every registered clearer runs (the offline "do I own this?" copy must not outlive the sign-in), then the query cache.
    mutationFn: async () => {
      const { logoutUrl } = await logout();
      await clearLocalData(queryClient);
      return logoutUrl;
    },
    // Leave for Auth0's sign-out, which brings the browser back to the sign-in page.
    onSuccess: (logoutUrl) => navigateTo(logoutUrl),
    onError: (e) => setMessage(friendlyError(e)),
  });

  const signOutDevice = useMutation({
    mutationFn: () => signOutThisDevice(queryClient),
    onSuccess: () => router.replace('/login'),
    onError: (e) => setMessage(friendlyError(e)),
  });

  if (isWeb()) {
    return (
      <Card>
        <Text variant="heading">Security</Text>
        {message ? <Text tone="danger" accessibilityRole="alert">{message}</Text> : null}
        <Button label="Sign out" variant="secondary" busy={signOut.isPending} onPress={() => signOut.mutate()} />
      </Card>
    );
  }
  return (
    <Card>
      <Text variant="heading">Security</Text>
      <FaceIdRow />
      {message ? <Text tone="danger" accessibilityRole="alert">{message}</Text> : null}
      {confirming ? (
        <>
          <Text>This signs this iPhone out of your library and removes its saved sign-in, offline items and scan tray. Your library on the server isn&apos;t touched. You&apos;ll sign in again to use it.</Text>
          <Button label="Sign out and remove local data" variant="danger" busy={signOutDevice.isPending} onPress={() => signOutDevice.mutate()} />
          <Button label="Cancel" variant="secondary" onPress={() => setConfirming(false)} />
        </>
      ) : (
        <Button label="Sign out of this iPhone" variant="secondary" onPress={() => setConfirming(true)} />
      )}
    </Card>
  );
}

/** iPhone: the library list (with several), New library and Join a library. Web has these in the sidebar. */
function LibrariesSection() {
  return (
    <Card>
      <Text variant="heading">Libraries</Text>
      <LibrarySwitcher />
    </Card>
  );
}

export function SettingsScreen() {
  const router = useRouter();
  return (
    <Screen title="Settings" subtitle={isWeb() ? 'Preferences for this browser.' : 'Recognition, appearance and security on this iPhone.'}>
      {isWeb() ? null : <RecognitionSection />}
      <AppearanceSection />
      {isWeb() ? <Card><GetIphoneAppRow /></Card> : null}
      <Card><ListRow title="Devices and browsers" subtitle="Your browsers and iPhones" onPress={() => router.push('/me/devices')} chevron /></Card>
      {isWeb() ? <Card><ListRow title="Sign-in methods" subtitle="Google and Apple accounts" onPress={() => router.push('/me/sign-in-methods')} chevron /></Card> : null}
      {isWeb() ? null : <LibrariesSection />}
      <LeaveLibraryCard />
      <SecuritySection />
      <Card><ListRow title="About and privacy" onPress={() => router.push('/about')} chevron /></Card>
    </Screen>
  );
}
