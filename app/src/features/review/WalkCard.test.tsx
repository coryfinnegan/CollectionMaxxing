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
