// Empty states get a small looping spot above the words; errors stay bare.
import { render, screen } from '@testing-library/react-native';
import { StyleSheet } from 'react-native';
import { useReduceMotion } from '@/lib/a11y/useReduceMotion';
import { EmptyState } from './EmptyState';

jest.mock('@/lib/a11y/useReduceMotion', () => ({ useReduceMotion: jest.fn() }));

const reduceMotion = (on: boolean) => jest.mocked(useReduceMotion).mockReturnValue(on);

describe('EmptyState', () => {
  it('shows the spot above the words when asked', async () => {
    reduceMotion(false);
    await render(<EmptyState title="Nothing here yet." animation="empty-library" />);
    expect(screen.getByTestId('empty-spot', { includeHiddenElements: true })).toBeTruthy();
    expect(screen.getByText('Nothing here yet.')).toBeTruthy();
  });

  it('stays bare without an animation, and under Reduce Motion', async () => {
    reduceMotion(false);
    const bare = await render(<EmptyState title="Couldn't load your library" />);
    expect(bare.queryByTestId('empty-spot')).toBeNull();

    reduceMotion(true);
    const still = await render(<EmptyState title="Nothing here yet." animation="empty-library" />);
    expect(still.queryByTestId('empty-spot')).toBeNull();
  });

  // React Native's Yoga lets a growing child take all the height its parents have to give (the web does not), so a
  // growing button here stretched down the whole screen on the iPhone (#932). Jest computes no layout: this pins the style.
  it('leaves its button at its own height, however tall the parent is', async () => {
    reduceMotion(false);
    await render(<EmptyState title="Couldn't load your library" actionLabel="Try again" onAction={() => undefined} />);

    const style = screen.getByRole('button', { name: 'Try again' }).props.style;
    const flat = StyleSheet.flatten(typeof style === 'function' ? style({ pressed: false }) : style);
    expect(flat.flexGrow ?? 0).toBe(0);
    expect(flat.minHeight).toBe(44);
  });
});
