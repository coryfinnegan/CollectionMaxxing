// First: this module needs Unistyles configured before it runs (#305).
import '@/theme/unistyles';
import { ActivityIndicator, Platform, Pressable, StyleSheet as NativeStyleSheet, type PressableProps, type ViewStyle } from 'react-native';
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
  /**
   * An object style lands on the outer wrapper, so it is for layout only (flex, width, margin, a minimum height): `flex: 1` then sizes
   * the whole button. Padding, background or anything painted must be passed as a function (`() => ({ ... })`): a function style
   * stays on the pressable itself.
   */
  style?: PressableProps['style'];
};

/**
 * Whether the pressable should grow to fill the wrapper: only when the caller's style gives the wrapper a height to fill (a minimum
 * height, or a flex share that a row stretches). Otherwise it keeps its own height: React Native's Yoga (not the web) gives a growing
 * child all the height its parents have to give, so a button on a screen that doesn't scroll ran down the whole of it (#932).
 * The web never does that, and Unistyles hides a style's values there, so it always fills.
 */
function fillsWrapper(style: PressableProps['style']): boolean {
  if (Platform.OS === 'web') return true;
  if (!style || typeof style === 'function') return false;
  const { flex = 0, flexGrow = 0, height, minHeight } = (NativeStyleSheet.flatten(style) ?? {}) as ViewStyle;
  return flex > 0 || flexGrow > 0 || height !== undefined || minHeight !== undefined;
}

export function Button({ label, variant = 'primary', busy = false, disabled, style, haptic = 'tap', onPress, onPressIn, onPressOut, ...rest }: ButtonProps) {
  const { theme } = useUnistyles();
  const press = usePressFeedback(haptic);
  const isDisabled = disabled || busy;
  // An object style goes on the outer wrapper (layout: flex, width, margin); a function style stays on the pressable (paint: padding,
  // background). The pressable fills a wrapper the caller sized.
  const outerStyle = typeof style === 'function' ? null : style;
  const textColor =
    variant === 'primary'
      ? theme.colors.onAccent
      : variant === 'danger'
        ? theme.colors.danger
        : variant === 'onDark'
          ? theme.fixed.white
          : theme.colors.ink;
  return (
    <Animated.View style={[press.style, outerStyle]}>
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
          fillsWrapper(style) ? styles.fill : null,
          typeof style === 'function' ? style(state) : null,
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
  fill: { flexGrow: 1 },
}));
