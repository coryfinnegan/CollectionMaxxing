// First: this module needs Unistyles configured before it runs (#305).
import '@/theme/unistyles';
import { ActivityIndicator, Pressable, StyleSheet as RNStyleSheet, type PressableProps, type StyleProp, type ViewStyle } from 'react-native';
import Animated from 'react-native-reanimated';
import { StyleSheet, useUnistyles } from 'react-native-unistyles';
import { Text } from './Text';
import { usePressFeedback, type PressHaptic } from './usePressFeedback';

/** onDark sits on fixed-dark surfaces over the camera (the scrim banner): fixed-white text and border, legible in both schemes (#470). */
type ButtonVariant = 'primary' | 'secondary' | 'danger' | 'onDark';

type ButtonProps = Omit<PressableProps, 'children'> & {
  label: string;
  variant?: ButtonVariant;
  busy?: boolean;
  /** Commits (save, add, delete) buzz with weight; the default is a light tap. */
  haptic?: PressHaptic;
};

/** The keys that place the button among its neighbours: they belong on the outer wrapper, so `flex: 1` sizes the whole button. */
const LAYOUT_KEYS = new Set([
  'flex', 'flexGrow', 'flexShrink', 'flexBasis', 'alignSelf', 'width', 'maxWidth', 'minWidth', 'position', 'top', 'left', 'right', 'bottom', 'zIndex',
  'margin', 'marginTop', 'marginBottom', 'marginLeft', 'marginRight', 'marginHorizontal', 'marginVertical', 'marginStart', 'marginEnd',
]);

/** Splits a caller's style: where the button sits goes outside, how it looks (padding, colors, height) stays on the pressable. */
function splitStyle(style: StyleProp<ViewStyle>): { outer: ViewStyle; inner: ViewStyle } {
  const flat = RNStyleSheet.flatten(style) ?? {};
  const outer: Record<string, unknown> = {};
  const inner: Record<string, unknown> = {};
  for (const [key, value] of Object.entries(flat)) (LAYOUT_KEYS.has(key) ? outer : inner)[key] = value;
  return { outer: outer as ViewStyle, inner: inner as ViewStyle };
}

export function Button({ label, variant = 'primary', busy = false, disabled, style, haptic = 'tap', onPress, onPressIn, onPressOut, ...rest }: ButtonProps) {
  const { theme } = useUnistyles();
  const press = usePressFeedback(haptic);
  const isDisabled = disabled || busy;
  // A style that depends on the press state is the pressable's own; a plain one is split between the wrapper and the pressable.
  const split = typeof style === 'function' ? null : splitStyle(style);
  const textColor =
    variant === 'primary'
      ? theme.colors.onAccent
      : variant === 'danger'
        ? theme.colors.danger
        : variant === 'onDark'
          ? theme.fixed.white
          : theme.colors.ink;
  return (
    <Animated.View style={[press.style, split?.outer]}>
      <Pressable
        accessibilityRole="button"
        accessibilityLabel={label}
        accessibilityState={{ disabled: isDisabled, busy }}
        disabled={isDisabled}
        {...rest}
        onPress={
          onPress
            ? (e) => {
                press.buzz();
                onPress(e);
              }
            : undefined
        }
        onPressIn={(e) => {
          press.onPressIn();
          onPressIn?.(e);
        }}
        onPressOut={(e) => {
          press.onPressOut();
          onPressOut?.(e);
        }}
        style={(state) => [
          styles.button({ variant, disabled: isDisabled, pressed: state.pressed }),
          typeof style === 'function' ? style(state) : split?.inner,
        ]}
      >
        {busy ? <ActivityIndicator color={textColor} /> : null}
        <Text variant="label" style={styles.label(textColor)}>
          {label}
        </Text>
      </Pressable>
    </Animated.View>
  );
}

const styles = StyleSheet.create((theme) => ({
  button: ({ variant, disabled, pressed }: { variant: ButtonVariant; disabled: boolean; pressed: boolean }) => ({
    minHeight: 44,
    flexGrow: 1,
    paddingHorizontal: theme.spacing.lg,
    borderRadius: theme.radius.md,
    borderWidth: 1,
    borderColor:
      variant === 'danger'
        ? theme.colors.danger
        : variant === 'secondary'
          ? theme.colors.control
          : variant === 'onDark'
            ? theme.fixed.white
            : theme.colors.accent,
    backgroundColor: variant === 'primary' ? theme.colors.accent : 'transparent',
    alignItems: 'center',
    justifyContent: 'center',
    flexDirection: 'row',
    gap: theme.spacing.sm,
    opacity: disabled ? 0.5 : pressed ? 0.8 : 1,
  }),
  label: (color: string) => ({ color }),
}));
