// The list is changed on screen before the server answers. Only a successful list has items to change: a cached refusal is left
// as it is, and the change is still sent.
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, renderHook } from '@testing-library/react-native';
import { HttpResponse, http } from 'msw';
import { createElement, type ReactNode } from 'react';
import { getListLocationsQueryKey } from '@/api/generated/locations/locations';
import { MOCK_LIBRARY_ID } from '@/mocks/data';
import { server } from '@/mocks/server';
import { useLocationMutations } from './useLocations';

it('leaves a cached answer that is not a 200 alone and still sends the change', async () => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
  const key = getListLocationsQueryKey(MOCK_LIBRARY_ID);
  const refused = { status: 403 as const, data: { title: 'Forbidden' }, headers: new Headers() };
  client.setQueryData(key, refused);
  const sent: unknown[] = [];
  server.use(
    http.post('*/api/v1/libraries/:libraryId/locations', async ({ request }) => {
      sent.push(await request.json());
      return HttpResponse.json({ id: 'loc-1', parentId: null, name: 'Attic', sortOrder: 0 }, { status: 201 });
    }),
  );
  const wrapper = ({ children }: { children: ReactNode }) => createElement(QueryClientProvider, { client }, children);
  const { result } = await renderHook(() => useLocationMutations(MOCK_LIBRARY_ID), { wrapper });

  await act(async () => void (await result.current.create.mutateAsync({ libraryId: MOCK_LIBRARY_ID, data: { name: 'Attic' } })));

  expect(sent).toHaveLength(1);
  expect(client.getQueryData(key)).toEqual(refused);
});
