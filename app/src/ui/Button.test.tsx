// Buttons keep their 44pt target (#269, #356): every labelled close and back
// control in the app is a Button, so the target is asserted once, here.
import { fireEvent, screen } from '@testing-library/react-native';
import { StyleSheet, View } from 'react-native';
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
});
