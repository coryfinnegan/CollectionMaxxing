// The Review band's outline (#924): a soft box is dashed, pale and dims lightly; an exact one is the lit amber frame.
import { StyleSheet } from 'react-native';
import { fixed } from '@/theme/tokens';
import { renderWithProviders } from '@/test/render';
import { ShelfBand } from './ShelfWindow';

const still = { uri: 'file:///s.jpg', width: 2000, height: 1500 };
const box = { x: 0.4, y: 0.1, width: 0.05, height: 0.8 };
const style = (el: { props: { style: unknown } }) => StyleSheet.flatten(el.props.style as never) as { borderStyle?: string; borderColor: string };

const band = (soft: boolean) => renderWithProviders(<ShelfBand snapId="s" still={still} box={box} soft={soft} width={390} label="Your photo" />);

it('draws a soft box dashed, pale, never the highlight', async () => {
  const { getByTestId, queryByTestId } = await band(true);
  const line = style(getByTestId('walk-box-soft').children[0] as never);
  expect(line.borderStyle).toBe('dashed');
  expect(line.borderColor).toBe(fixed.white);
  expect(line.borderColor).not.toBe(fixed.highlight);
  expect(queryByTestId('walk-box')).toBeNull();
});

it('draws an exact box as the solid highlight frame', async () => {
  const { getByTestId, queryByTestId } = await band(false);
  const line = style(getByTestId('walk-box').children[0] as never);
  expect(line.borderStyle).not.toBe('dashed');
  expect(line.borderColor).toBe(fixed.highlight);
  expect(queryByTestId('walk-box-soft')).toBeNull();
});
