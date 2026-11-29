// The match on a walk card (#833, #868): the cover with its facts beside it (or, with no photo band, the cover centered with the facts
// under it). The facts column has a real width, so a long title wraps. Other matches are listed under it as small rows; tapping one
// makes it the match on screen. Choosing a match only stages it; it never adds or skips.
// First: this module needs Unistyles configured before it runs (#305).
import '@/theme/unistyles';
import { forwardRef, type ReactNode } from 'react';
import { Pressable, View } from 'react-native';
import { StyleSheet } from 'react-native-unistyles';
import type { ReleaseDto } from '@/api/generated/models';
import { formatLabels, platformNameOf } from '@/features/library/labels';
import { Cover, Text } from '@/ui';

/** Cover width on the card; at the largest text sizes it drops and the facts go below it. */
export const COVER_WIDTH = 120;
export const COVER_WIDTH_LARGE_TEXT = 96;
/** With no photo band the cover is centered: about this share of the width, at most the cap. */
export const COVER_SHARE = 0.55;
export const COVER_CAP = 220;
/** The other matches shown under the one on screen. */
export const OTHER_MATCHES_MAX = 2;
/** From here on (iOS's larger accessibility sizes) the facts stack under the cover. */
export const LARGE_TEXT_SCALE = 2.3;

export type MatchOption = {
  release: ReleaseDto;
  /** Catalog art; absent means no cover art at all. */
  coverUri: string | null;
  /** "You own 1 · Shelf 2". */
  owned: string | null;
  /** "Cover match": the engine's reason for preselecting this one. */
  reason: string | null;
};

/** "Frank Herbert", "1990 · Paperback": the facts as the card shows and VoiceOver reads them. */
export function factsOf(r: ReleaseDto): { creators: string; detail: string } {
  const creators = Array.isArray(r.creators) ? r.creators.join(', ') : '';
  // An unknown format is left out, and the dot with it.
  const what = platformNameOf(r) ?? (r.format === 'unknown' ? '' : (formatLabels[r.format] ?? ''));
  return { creators, detail: [r.year ? String(r.year) : '', what].filter(Boolean).join(' · ') };
}

export function matchLabel(option: MatchOption): string {
  const { creators, detail } = factsOf(option.release);
  return [option.release.title, creators, detail.replace(' · ', ', ')].filter(Boolean).join(', ');
}

type Bare = { readAs: string | null; note: string | null };

export const MatchReel = forwardRef<View, {
  options: readonly MatchOption[];
  index: number;
  onIndex(index: number): void;
  /** What fills the cover slot when the match has no art (the phone's own picture of a cover), or nothing. */
  ownPicture?: ReactNode;
  /** No cover and no picture at all: the card is the words, large, with what the phone read and why there is no picture. */
  bare?: Bare;
  /** The card's inner width, for the centered cover when there is no photo band. */
  width: number;
  /** True when the photo band is above: the cover sits left of its facts. Without it the cover is centered and the facts sit under it. */
  banded: boolean;
  fontScale: number;
}>(function MatchReel({ options, index, onIndex, ownPicture, bare, width, banded, fontScale }, ref) {
  const large = fontScale >= LARGE_TEXT_SCALE;
  const current = options[index] ?? options[0];
  if (!current) return null;
  const others = options.map((option, i) => ({ option, i })).filter(({ i }) => i !== (options[index] ? index : 0)).slice(0, OTHER_MATCHES_MAX);
  const side = banded && !large;
  const coverWidth = side ? COVER_WIDTH : large ? COVER_WIDTH_LARGE_TEXT : Math.round(Math.min(COVER_CAP, Math.max(0, width) * COVER_SHARE)) || COVER_WIDTH;
  const slot = current.coverUri ? <Cover title={current.release.title} uri={current.coverUri} width={coverWidth} /> : (ownPicture ?? (bare ? null : <Cover title={current.release.title} width={coverWidth} />));
  const { creators, detail } = factsOf(current.release);
  return (
    <View testID={bare ? 'walk-bare' : undefined} style={styles.root}>
      <View ref={ref} testID="match-reel" accessible accessibilityRole="text" accessibilityLabel={matchLabel(current)} style={[styles.block(side), bare ? styles.bare : null]}>
        {slot ? <View testID={current.coverUri ? 'match-cover' : ownPicture ? 'match-own-picture' : 'match-cover'}>{slot}</View> : null}
        <View testID="match-facts" style={styles.facts(side)}>
          <Text variant={bare ? 'title' : 'heading'} numberOfLines={3} style={side ? undefined : styles.centered}>
            {current.release.title}
          </Text>
          {creators ? (
            <Text numberOfLines={2} style={side ? undefined : styles.centered}>
              {creators}
            </Text>
          ) : null}
          {detail ? (
            <Text variant="mono" style={side ? undefined : styles.centered}>
              {detail}
            </Text>
          ) : null}
          {current.owned ? <Text tone="muted">{current.owned}</Text> : null}
          {current.reason ? (
            <Text variant="caption" tone="accent">
              {current.reason}
            </Text>
          ) : null}
          {bare?.readAs ? <Text variant="mono">{bare.readAs}</Text> : null}
          {bare?.note ? <Text tone="muted">{bare.note}</Text> : null}
        </View>
      </View>
      {others.length > 0 ? (
        <View style={styles.others}>
          <Text variant="caption" tone="muted">
            Other matches
          </Text>
          {others.map(({ option, i }) => (
            <OtherMatch key={option.release.id} option={option} onPress={() => onIndex(i)} />
          ))}
        </View>
      ) : null}
    </View>
  );
});

function OtherMatch({ option, onPress }: { option: MatchOption; onPress(): void }) {
  const { creators, detail } = factsOf(option.release);
  const line = [detail.split(' · ')[0], creators].filter(Boolean).join(' · ');
  return (
    <Pressable accessibilityRole="button" accessibilityLabel={`Show ${option.release.title}`} accessibilityHint={matchLabel(option)} onPress={onPress} style={styles.other}>
      <Cover title={option.release.title} uri={option.coverUri} width={32} />
      <View style={styles.otherText}>
        <Text numberOfLines={1}>{option.release.title}</Text>
        {line ? (
          <Text variant="caption" tone="muted" numberOfLines={1}>
            {line}
          </Text>
        ) : null}
      </View>
    </Pressable>
  );
}

const styles = StyleSheet.create((theme) => ({
  root: { gap: theme.spacing.lg },
  block: (side: boolean) => ({
    flexDirection: side ? ('row' as const) : ('column' as const),
    alignItems: side ? ('flex-start' as const) : ('center' as const),
    gap: theme.spacing.md,
  }),
  bare: {
    padding: theme.spacing.xl,
    borderRadius: theme.radius.lg,
    borderWidth: 1,
    borderColor: theme.colors.line,
    backgroundColor: theme.colors.surface,
  },
  facts: (side: boolean) => (side ? { flex: 1, minWidth: 0, gap: theme.spacing.xs } : { alignSelf: 'stretch' as const, minWidth: 0, gap: theme.spacing.xs }),
  centered: { textAlign: 'center' },
  others: { gap: theme.spacing.xs },
  other: { flexDirection: 'row', alignItems: 'center', gap: theme.spacing.md, minHeight: 44 },
  otherText: { flex: 1, minWidth: 0 },
}));
