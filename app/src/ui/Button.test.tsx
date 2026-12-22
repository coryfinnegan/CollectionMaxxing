// Buttons keep their 44pt target (#269, #356): every labelled close and back
// control in the app is a Button, so the target is asserted once, here.
import { fireEvent, screen } from '@testing-library/react-native';
import { Platform, StyleSheet, View, type PressableProps } from 'react-native';
import { renderWithProviders } from '@/test/render';
import { fixed } from '@/theme/tokens';
import { Button } from './Button';

describe('Button', () => {
  it('is spoken with its label', async () => {
    await renderWithProviders(<Button label="Close Format" variant="secondary" onPress={() => undefined} />);

    expect(screen.getByRole('button', { name: 'Close Format' })).toBeTruthy();
  });

  it('keeps a 44pt target', async () => {
    await renderWithProviders(<Button label="Close Format" variant="secondary" onPress={() => undefined} />);

    const style = screen.getByRole('button', { name: 'Close Format' }).props.style;
    const flat = StyleSheet.flatten(typeof style === 'function' ? style({ pressed: false }) : style);
    expect(flat.minHeight).toBeGreaterThanOrEqual(44);
  });

  it('presses when tapped', async () => {
    const onPress = jest.fn();
    await renderWithProviders(<Button label="Close Format" variant="secondary" onPress={onPress} />);

    await fireEvent.press(screen.getByRole('button', { name: 'Close Format' }));

    expect(onPress).toHaveBeenCalled();
  });

  it('paints onDark in fixed white so it stays legible on dark surfaces in both schemes (#470)', async () => {
    await renderWithProviders(<Button label="Cancel" variant="onDark" onPress={() => undefined} />);

    const button = screen.getByRole('button', { name: 'Cancel' });
    const buttonStyle = StyleSheet.flatten(typeof button.props.style === 'function' ? button.props.style({ pressed: false }) : button.props.style);
    expect(buttonStyle.borderColor).toBe(fixed.white);
    const labelStyle = StyleSheet.flatten(screen.getByText('Cancel').props.style);
    expect(labelStyle.color).toBe(fixed.white);
  });

  it("puts a caller's flex on the outer wrapper, so two buttons in a row take equal shares", async () => {
    await renderWithProviders(
      <View style={{ flexDirection: 'row' }}>
        <Button label="Skip" variant="secondary" style={{ flex: 1 }} onPress={() => undefined} />
        <Button label="Fix it" variant="secondary" style={{ flex: 1 }} onPress={() => undefined} />
      </View>,
    );

    for (const name of ['Skip', 'Fix it']) {
      const button = screen.getByRole('button', { name });
      const wrapper = button.parent!;
      expect(StyleSheet.flatten(wrapper.props.style).flex).toBe(1);
      const style = button.props.style;
      expect(StyleSheet.flatten(typeof style === 'function' ? style({ pressed: false }) : style).flex).toBeUndefined();
    }
  });

  it('has the pressable fill the wrapper, so a minimum height on the wrapper is the button height', async () => {
    await renderWithProviders(<Button label="Add" style={{ minHeight: 52 }} onPress={() => undefined} />);

    const button = screen.getByRole('button', { name: 'Add' });
    expect(StyleSheet.flatten(button.parent!.props.style).minHeight).toBe(52);
    const style = button.props.style;
    expect(StyleSheet.flatten(typeof style === 'function' ? style({ pressed: false }) : style).flexGrow).toBe(1);
  });

  it('keeps a function style on the pressable and off the wrapper', async () => {
    await renderWithProviders(<Button label="Add" style={() => ({ paddingHorizontal: 7 })} onPress={() => undefined} />);

    const button = screen.getByRole('button', { name: 'Add' });
    const style = button.props.style;
    expect(StyleSheet.flatten(typeof style === 'function' ? style({ pressed: false }) : style).paddingHorizontal).toBe(7);
    expect(StyleSheet.flatten(button.parent!.props.style).paddingHorizontal).toBeUndefined();
  });

  // React Native's Yoga (not the web) gives a growing child all the height its parents have to give, so a pressable that
  // always grows stretches down the screen (#932). It grows only into a size the caller gave the wrapper. Jest computes no
  // layout: these pin the style.
  describe('height', () => {
    const originalOs = Platform.OS;
    afterEach(() => {
      Platform.OS = originalOs;
    });

    async function grow(style?: PressableProps['style']): Promise<number> {
      await renderWithProviders(<Button label="Try again" style={style} onPress={() => undefined} />);
      const own = screen.getByRole('button', { name: 'Try again' }).props.style;
      return StyleSheet.flatten(typeof own === 'function' ? own({ pressed: false }) : own).flexGrow ?? 0;
    }

    it('is its own with no style', async () => {
      expect(await grow()).toBe(0);
    });

    it('is its own with a function style, which only paints', async () => {
      expect(await grow(() => ({ paddingHorizontal: 7 }))).toBe(0);
    });

    it.each([
      ['flex', { flex: 1 }],
      ['flexGrow', { flexGrow: 1 }],
      ['a height', { height: 60 }],
      ['a minimum height', { minHeight: 52 }],
      ['a size inside an array', [{ marginTop: 4 }, { flex: 1 }]],
    ])('fills a wrapper the caller sized with %s', async (_name, style) => {
      expect(await grow(style)).toBe(1);
    });

    it.each([
      ['a margin', { marginTop: 8 }],
      ['an alignment', { alignSelf: 'flex-start' as const }],
      ['a width', { width: 200 }],
      ['flexGrow 0', { flexGrow: 0 }],
      ['nothing in an array', [false as const, undefined]],
    ])('is its own when the wrapper style only has %s', async (_name, style) => {
      expect(await grow(style)).toBe(0);
    });

    // The web never over-stretches, and Unistyles hides a style's values there, so the sizes cannot be read.
    it('always fills the wrapper on the web', async () => {
      Platform.OS = 'web';
      expect(await grow()).toBe(1);
    });
  });
});
