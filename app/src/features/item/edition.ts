// The edit form's Edition group: format, platform and edition, and what goes to `:rematch` (#905).
import type { ReleaseDto, ReleaseFormat, RematchItemRequest } from '@/api/generated/models';
import { formatLabels } from '@/features/library/labels';

export type EditionForm = { format: ReleaseFormat; platform: string | null; edition: string };

/** The longest edition the server keeps. */
export const EDITION_MAX = 200;

export const editionFromRelease = (release: ReleaseDto): EditionForm => ({
  format: release.format,
  platform: release.platform?.name ?? null,
  edition: release.edition ?? '',
});

/**
 * What changed in the group, as the rematch body: a field left out stays as it is, and an empty edition clears it.
 * An untouched group gives `{}`, and then no rematch is sent.
 */
export function buildRematch(form: EditionForm, was: EditionForm): RematchItemRequest {
  const body: RematchItemRequest = {};
  if (form.format !== was.format) body.format = form.format;
  if (form.platform !== null && form.platform !== was.platform) body.platform = form.platform;
  if (form.edition.trim() !== was.edition.trim()) body.edition = form.edition.trim();
  return body;
}

/** The plain sentence for a refused rematch, or null for a problem this form has no words for (the caller then uses its general message). */
export function editionProblem(code: string | null | undefined): string | null {
  switch (code) {
    case 'item.format_does_not_fit':
      return "That format doesn't fit this item. Pick another.";
    case 'item.platform_not_for_kind':
      return 'Only games have a platform.';
    case 'item.platform_unknown':
      return "We don't know that platform. Pick one from the list.";
    case 'item.edition_too_long':
      return `Keep the edition to ${EDITION_MAX} characters or fewer.`;
    case 'item.edition_or_release':
      return "Couldn't change the edition. Try again.";
    default:
      return null;
  }
}

/**
 * "Saved. You already have 1 on Blu-ray, Steelbook." for the other copies the library holds on the edition the item moved to
 * (the edition is named when there is one, so an edition-only change is not vague); null when there are none.
 */
export function otherCopiesNote(count: number | null | undefined, format: ReleaseFormat, edition: string): string | null {
  if (!count || count < 1) return null;
  const name = edition.trim();
  return `Saved. You already have ${count} on ${formatLabels[format]}${name ? `, ${name}` : ''}.`;
}

/** The sentence for a PATCH that failed after the rematch had already been saved. */
export const PARTIAL_SAVE = "Your format and edition changes were saved, but the rest was not. Try saving again.";
