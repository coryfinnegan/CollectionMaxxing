// The held photo's outlines (#924): the PC reader's approximate boxes are dashed and pale, exact ones solid amber, and exact ones draw on top.
import { act, fireEvent, screen } from '@testing-library/react-native';
import { StyleSheet } from 'react-native';
import { fixed } from '@/theme/tokens';
import { renderWithProviders } from '@/test/render';
import { FoundPhoto } from './FoundShot';

const size = { width: 1000, height: 1000 };
const flat = (id: string) => StyleSheet.flatten(((screen.getByTestId(id, { includeHiddenElements: true }).children[0] as unknown) as { props: { style: never } }).props.style) as { borderStyle?: string; borderColor: string };

const draw = async (boxes: { key: string; box?: { x: number; y: number; width: number; height: number }; soft?: boolean }[]) => {
  await renderWithProviders(<FoundPhoto uri="file:///s.jpg" size={size} boxes={boxes} />);
  await act(async () => void fireEvent(screen.getByTestId('found-photo'), 'layout', { nativeEvent: { layout: { x: 0, y: 0, width: 300, height: 300 } } }));
};
const rect = (x: number) => ({ x, y: 0.1, width: 0.1, height: 0.7 });

it('draws a soft box dashed and not in the highlight color', async () => {
  await draw([{ key: 'a', box: rect(0.1), soft: true }]);
  const line = flat('found-box-soft');
  expect(line.borderStyle).toBe('dashed');
  expect(line.borderColor).not.toBe(fixed.highlight);
  expect(screen.queryByTestId('found-box', { includeHiddenElements: true })).toBeNull();
});

it('draws an exact box solid in the highlight color', async () => {
  await draw([{ key: 'a', box: rect(0.1) }]);
  const line = flat('found-box');
  expect(line.borderStyle).not.toBe('dashed');
  expect(line.borderColor).toBe(fixed.highlight);
});

it('draws soft boxes first, so an exact outline stays on top where they overlap', async () => {
  await draw([{ key: 'exact', box: rect(0.1) }, { key: 'soft', box: rect(0.12), soft: true }]);
  const order = screen.getByTestId('found-photo').children.map((c) => (typeof c === 'object' ? c.props.testID : undefined)).filter(Boolean);
  expect(order).toEqual(['found-box-soft', 'found-box']);
});
