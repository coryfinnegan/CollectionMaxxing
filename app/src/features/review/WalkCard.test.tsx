// The walk card on its own: choosing another match from "Other matches" really stages that match (the review's draft holds it).
import { act, fireEvent, screen } from '@testing-library/react-native';
import { renderWithProviders } from '@/test/render';
import { alternativesOf } from './grouping';
import type { Review } from './RowSheets';
import { candidate, release } from './testData';
import { WalkCard, type CardModel } from './WalkCard';

const alien = [release(11, 'Alien', { year: 1979 }), release(12, 'Aliens', { year: 1986 })];
const row = candidate({ resolution: 'ambiguous', release: alien[0], alternatives: alien as never });

const model = (): CardModel => ({
  c: row,
  kind: 'needs',
  place: null,
  options: alternativesOf(row).map((r) => ({ release: r, coverUri: null, owned: null, reason: null })),
  initialIndex: 0,
  serverSkipped: false,
  position: null,
  from: null,
  photo: null,
  cropUri: null,
});

it('stages the match you tap under Other matches, so the review holds that pick', async () => {
  const select = jest.fn();
  const review = { rowBusy: {}, rowErrors: {}, queued: {}, canAdd: true, sessionId: null, select } as unknown as Review;
  await renderWithProviders(
    <WalkCard
      model={model()}
      direction="forward"
      progress="1 of 1"
      canUndo={false}
      onUndo={jest.fn()}
      reading={null}
      review={review}
      locations={[]}
      onAdd={jest.fn()}
      onNotThis={jest.fn()}
      onLeave={jest.fn()}
      onFixed={jest.fn()}
      onOpenPhoto={jest.fn()}
      width={390}
      fontScale={1}
    />,
  );
  await act(async () => {
    fireEvent.press(screen.getByLabelText('Show Aliens'));
  });
  expect(select).toHaveBeenCalledTimes(1);
  expect(select).toHaveBeenCalledWith(row, expect.objectContaining({ title: 'Aliens' }));
});

describe('the picture cut from your photo (#924)', () => {
  const still = { uri: 'file:///still.jpg', width: 2000, height: 1500 };
  const spine = { x: 0.4, y: 0.1, width: 0.05, height: 0.8 };
  const flat = { x: 0.3, y: 0.3, width: 0.3, height: 0.2 };
  const withPlace = (box: typeof spine, soft: boolean): CardModel => ({ ...model(), place: { snapId: 's', takenAt: 1, still, box, how: soft ? 'server' : 'phone', ...(soft ? { soft: true as const } : {}) } });
  const draw = async (m: CardModel) => {
    const review = { rowBusy: {}, rowErrors: {}, queued: {}, canAdd: true, sessionId: null, select: jest.fn() } as unknown as Review;
    await renderWithProviders(
      <WalkCard model={m} direction="forward" progress="1 of 1" canUndo={false} onUndo={jest.fn()} reading={null} review={review} locations={[]} onAdd={jest.fn()} onNotThis={jest.fn()} onLeave={jest.fn()} onFixed={jest.fn()} onOpenPhoto={jest.fn()} width={390} fontScale={1} />,
    );
  };

  it('cuts the spine strip from an exact box, but not from a soft one', async () => {
    await draw(withPlace(spine, false));
    expect(screen.getByTestId('spine-strip')).toBeTruthy();
  });

  it('shows no spine strip under a soft box, which can be one spine off, yet still lights the band and says "About here."', async () => {
    await draw(withPlace(spine, true));
    expect(screen.queryByTestId('spine-strip')).toBeNull();
    expect(screen.getByTestId('walk-box-soft')).toBeTruthy();
    expect(screen.getByText('About here.')).toBeTruthy();
  });

  it('fills a missing cover with "Your photo" for an exact flat box, never for a soft one', async () => {
    const noCover = (m: CardModel): CardModel => ({ ...m, options: m.options.map((o) => ({ ...o, coverUri: null })) });
    await draw(noCover(withPlace(flat, false)));
    expect(screen.getByLabelText('Your photo')).toBeTruthy();
  });

  it('does not use a soft flat box as the cover slot picture', async () => {
    const noCover = (m: CardModel): CardModel => ({ ...m, options: m.options.map((o) => ({ ...o, coverUri: null })) });
    await draw(noCover(withPlace(flat, true)));
    expect(screen.queryByTestId('match-own-picture')).toBeNull();
    expect(screen.queryByTestId('spine-strip')).toBeNull();
  });
});
