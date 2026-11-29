// The held-photo fixture route: /scan-found renders the scanner's photo, count and buttons for the visual spec in E2E builds and sends
// production browsers to the library. The flag is inlined at build time and the fixture module is required inside the branch (never
// imported at the top), so a production export drops the fixture.
import { Redirect, Stack } from 'expo-router';

export default function Route() {
  if (process.env.EXPO_PUBLIC_E2E === '1') {
    // eslint-disable-next-line @typescript-eslint/no-require-imports
    const { FoundShotFixture } = require('@/features/scan/scanner/FoundShotFixture') as typeof import('@/features/scan/scanner/FoundShotFixture');
    return (
      <>
        {/* The scanner draws its own chrome over the camera, so the fixture has no header (and no raw route name in the shot). */}
        <Stack.Screen options={{ headerShown: false }} />
        <FoundShotFixture />
      </>
    );
  }
  return <Redirect href="/library" />;
}
