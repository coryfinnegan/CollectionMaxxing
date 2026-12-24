import { sendAgain, type TrayState } from './tray';

const line = (copies: number, sentCopies: number) => ({ code: '999', symbology: 'ean-13', copies, sentCopies, addedAt: 0, lastSeenAt: 0 });
const tray = (copies: number): TrayState => ({ lines: [line(copies, copies)], outbox: [], sessionId: null });

describe('sending a code again', () => {
  it.each([
    ['the closed scan had more', 3, 1, 3],
    ['the line has more now', 1, 2, 2],
  ])('keeps the larger number of copies when %s', (_when, then, now, expected) => {
    expect(sendAgain(tray(now), [line(then, then)], () => 'key').lines).toEqual([line(expected, 0)]);
  });
});
