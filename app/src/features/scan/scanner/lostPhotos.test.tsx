// A photo the phone read nothing on, and the server could not say either (#935), is said on the scanner until the person has seen it,
// even when it happened with the scanner closed.
import { act, fireEvent, screen } from '@testing-library/react-native';
import { MOCK_LIBRARY_ID } from '@/mocks/data';
import { scanMock } from '@/mocks/scan';
import { renderWithProviders } from '@/test/render';
import { makeKit, resetKit } from '../pipeline/testKit';
import { ScannerScreen } from './ScannerScreen';
import { FakeScannerSource } from './ScannerSource';

jest.mock('expo-router', () => ({ useRouter: () => ({ push: jest.fn(), back: jest.fn(), replace: jest.fn() }) }));

afterEach(() => {
  resetKit();
  scanMock.reset();
});

it('shows what was lost until it is dismissed', async () => {
  const kit = makeKit();
  kit.store.getState().noteLost(MOCK_LIBRARY_ID, 'unread');
  kit.store.getState().noteLost(MOCK_LIBRARY_ID, 'unread');
  await renderWithProviders(<ScannerScreen libraryId={MOCK_LIBRARY_ID} source={new FakeScannerSource()} pipeline={kit.deps} />);

  const chip = await screen.findByRole('button', { name: "2 photos couldn't be read. Move closer and snap them again." });
  await act(async () => void fireEvent.press(chip));

  expect(screen.queryByRole('button', { name: /couldn't be read/ })).toBeNull();
  expect(kit.store.getState().lost).toEqual([]);
});

it('says nothing about another library’s', async () => {
  const kit = makeKit();
  kit.store.getState().noteLost('d0000000-0000-4000-8000-0000000000ff', 'unread');
  await renderWithProviders(<ScannerScreen libraryId={MOCK_LIBRARY_ID} source={new FakeScannerSource()} pipeline={kit.deps} />);

  expect(await screen.findByLabelText('Take picture')).toBeTruthy();
  expect(screen.queryByRole('button', { name: /couldn't be read/ })).toBeNull();
});
