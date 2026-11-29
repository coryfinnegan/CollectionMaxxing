// The app coming to the front, signed in, wakes the shelf reader (#873). The hook only listens; the warmer decides (floor, config).
import { renderHook } from '@testing-library/react-native';
import { AppState, type AppStateStatus } from 'react-native';
import { useWarmReaderOnForeground } from './useWarmReader';
import type { ReaderWarmer } from './warmReader';

async function setup(signedIn: boolean) {
  const listeners: ((state: AppStateStatus) => void)[] = [];
  const remove = jest.fn();
  jest.spyOn(AppState, 'addEventListener').mockImplementation((_type, handler) => {
    listeners.push(handler as (state: AppStateStatus) => void);
    return { remove } as ReturnType<typeof AppState.addEventListener>;
  });
  const warmer: ReaderWarmer = { opened: jest.fn(), closed: jest.fn(), foregrounded: jest.fn() };
  const view = await renderHook(() => useWarmReaderOnForeground(signedIn, warmer));
  return { warmer, remove, view, send: (state: AppStateStatus) => listeners.forEach((listener) => listener(state)) };
}

afterEach(() => jest.restoreAllMocks());

describe('waking the shelf reader when the app comes to the foreground', () => {
  it('asks the warmer when the app becomes active while signed in', async () => {
    const { warmer, send } = await setup(true);
    send('background');
    send('inactive');
    expect(warmer.foregrounded).not.toHaveBeenCalled();
    send('active');
    expect(warmer.foregrounded).toHaveBeenCalledTimes(1);
  });

  it('listens to nothing when signed out', async () => {
    const { warmer, send } = await setup(false);
    send('active');
    expect(warmer.foregrounded).not.toHaveBeenCalled();
  });

  it('stops listening when it unmounts', async () => {
    const { view, remove } = await setup(true);
    await view.unmount();
    expect(remove).toHaveBeenCalled();
  });
});
