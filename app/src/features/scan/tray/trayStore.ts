// The tray as a store that survives the app being killed: every change is written to a key-value store
// (MMKV on the phone) and read back when the store is created. `flushTray` sends what is waiting.
import { createStore, type StoreApi } from 'zustand/vanilla';
import {
  addCopy,
  closeSession,
  DEFAULT_COOLDOWN_MS,
  emptyTray,
  markBatchSent,
  planBatches,
  removeLine,
  scanCode,
  sendAgain,
  takeNext,
  type Batch,
  type ScanResult,
  type TrayLine,
  type TrayState,
} from './tray';
import { useCardsStore } from '../cards/cardsStore';
import { noteReopened } from '../session/reopened';

/** The slice of MMKV the tray needs. */
export interface KeyValueStore {
  getString(key: string): string | undefined;
  set(key: string, value: string): void;
  remove(key: string): unknown;
}

export class MemoryKeyValueStore implements KeyValueStore {
  private readonly values = new Map<string, string>();
  getString(key: string) {
    return this.values.get(key);
  }
  set(key: string, value: string) {
    this.values.set(key, value);
  }
  remove(key: string) {
    return this.values.delete(key);
  }
}

const STORAGE_KEY = 'scan-tray-v1';

export type TrayStore = TrayState & {
  /** False after a send failed because the server could not be reached; lines then show QUEUED. */
  online: boolean;
  /** The last send problem that is not just being offline, as a friendly sentence. */
  problem: string | null;
  scan(code: { value: string; symbology: string }): ScanResult;
  plusOne(code: string): void;
  remove(code: string): void;
  clear(): void;
  /** The session was committed: forgets what the server has in full and the session, keeps what is still waiting to be sent. */
  closeSession(): void;
  /** Codes of an added scan that the server took too late: they go to the next one. */
  sendAgain(lines: readonly TrayLine[]): void;
  /** This scan is on the tray again now, and so no longer waiting to come back. */
  takeBack(id: string): void;
  /** This scan takes the tray again once the one on it is added or discarded. */
  comeBackLater(id: string): void;
  /** The server no longer has this scan: it is forgotten, and the next one waiting takes a tray it held. */
  dropSession(id: string): void;
  /** Sign-out, unpair and account deletion: nothing is left, waiting scans included. */
  wipe(): void;
  /** Used by `flushTray`. */
  setSessionId(id: string | null): void;
  plan(): void;
  confirm(batchKey: string): void;
  setOnline(online: boolean, problem?: string | null): void;
};

export type TrayDeps = {
  storage: KeyValueStore;
  /** Which saved tray this store reads and writes (one per library). */
  storageKey?: string;
  now?: () => number;
  newKey?: () => string;
  cooldownMs?: number;
};

const randomKey = () =>
  'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, (c) => {
    const r = Math.floor(Math.random() * 16);
    return (c === 'x' ? r : (r & 0x3) | 0x8).toString(16);
  });

function load(storage: KeyValueStore, storageKey: string): TrayState {
  try {
    const raw = storage.getString(storageKey);
    if (!raw) return emptyTray();
    const parsed = JSON.parse(raw) as Partial<TrayState>;
    return takeNext({
      lines: Array.isArray(parsed.lines) ? parsed.lines : [],
      outbox: Array.isArray(parsed.outbox) ? parsed.outbox : [],
      sessionId: typeof parsed.sessionId === 'string' ? parsed.sessionId : null,
      comingBack: Array.isArray(parsed.comingBack) ? parsed.comingBack.filter((id) => typeof id === 'string') : undefined,
      returned: typeof parsed.returned === 'string' ? parsed.returned : undefined,
    });
  } catch {
    return emptyTray(); // A damaged file must not stop the scanner opening.
  }
}

export function createTrayStore({ storage, storageKey = STORAGE_KEY, now = Date.now, newKey = randomKey, cooldownMs = DEFAULT_COOLDOWN_MS }: TrayDeps): StoreApi<TrayStore> {
  const store = createStore<TrayStore>()((set, get) => {
    const update = ({ lines, outbox, sessionId, comingBack, returned }: TrayState) => set({ lines, outbox, sessionId, comingBack, returned });
    const snapshot = (): TrayState => {
      const { lines, outbox, sessionId, comingBack, returned } = get();
      return { lines, outbox, sessionId, comingBack, returned };
    };
    return {
      ...load(storage, storageKey),
      online: true,
      problem: null,
      scan(code) {
        const { state, result } = scanCode(snapshot(), code, now(), cooldownMs);
        update(state);
        return result;
      },
      plusOne: (code) => update(addCopy(snapshot(), code)),
      remove: (code) => update(removeLine(snapshot(), code)),
      clear: () => update(takeNext({ ...emptyTray(), comingBack: get().comingBack })),
      closeSession: () => update(closeSession(snapshot())),
      sendAgain: (lines) => update(sendAgain(snapshot(), lines, newKey)),
      takeBack(id) {
        noteReopened(id);
        update({ ...snapshot(), sessionId: id, comingBack: get().comingBack?.filter((other) => other !== id) });
      },
      comeBackLater(id) {
        noteReopened(id);
        update({ ...snapshot(), comingBack: [...(get().comingBack ?? []).filter((other) => other !== id), id] });
      },
      dropSession(id) {
        const state = snapshot();
        const comingBack = state.comingBack?.filter((other) => other !== id);
        update(takeNext({ ...state, comingBack, sessionId: state.sessionId === id ? null : state.sessionId }));
      },
      wipe: () => update({ ...emptyTray(), comingBack: undefined, returned: undefined }),
      setSessionId: (id) => update({ ...snapshot(), sessionId: id }),
      plan: () => update(planBatches(snapshot(), newKey)),
      confirm: (key) => update(markBatchSent(snapshot(), key)),
      setOnline: (online, problem = null) => set({ online, problem }),
    };
  });
  store.subscribe((state, before) => {
    // A scan on the tray is open, whatever this phone closed before: its answers are taken again.
    if (state.sessionId && state.sessionId !== before.sessionId) useCardsStore.getState().reopen(state.sessionId);
    const { lines, outbox, sessionId, comingBack, returned } = state;
    try {
      storage.set(storageKey, JSON.stringify({ lines, outbox, sessionId, comingBack, returned }));
    } catch {
      // Storage full or unavailable: the tray still works for this run.
    }
  });
  return store;
}

export type FlushDeps = {
  createSession(): Promise<string>;
  /** Sends one batch with its idempotency key. Resolves when the server has taken it. */
  sendBatch(sessionId: string, batch: Batch): Promise<void>;
  /** Maps a failure to `offline` (retry later, show QUEUED) or a message to show. */
  classify(error: unknown): { offline: true } | { offline: false; message: string; resetSession?: boolean };
  /** Lets go of the scan when the send failed because the server has finished it. True when it did (#964). */
  letGo?(store: StoreApi<TrayStore>, sessionId: string, error: unknown): Promise<boolean>;
};

const inFlight = new WeakMap<object, Promise<void>>();

/**
 * Sends everything waiting: makes a session if needed, plans batches, and sends them in order.
 * Safe to call often (only one run at a time per store); a failed batch stays put with the same key.
 */
export function flushTray(store: StoreApi<TrayStore>, deps: FlushDeps): Promise<void> {
  const running = inFlight.get(store);
  if (running) return running;
  const run = (async () => {
    // A second round only after a finished scan was let go of: what was waiting goes to a new one at once.
    for (let round = 0; round < 2; round++) {
      store.getState().plan();
      if (store.getState().outbox.length === 0) return;
      let sessionId = store.getState().sessionId;
      try {
        if (!sessionId) {
          const made = await deps.createSession();
          // A scan can have taken the tray meanwhile (Undo, or one coming back): it is not replaced, the codes go into it.
          sessionId = store.getState().sessionId ?? made;
          store.getState().setSessionId(sessionId);
        }
        while (store.getState().outbox.length > 0) {
          const batch = store.getState().outbox[0]!;
          await deps.sendBatch(sessionId, batch);
          store.getState().confirm(batch.key);
        }
        store.getState().setOnline(true);
        return;
      } catch (error) {
        if (sessionId && (await deps.letGo?.(store, sessionId, error))) {
          store.getState().setOnline(true);
          continue;
        }
        const outcome = deps.classify(error);
        if (outcome.offline) store.getState().setOnline(false);
        else {
          // Only the session this send went to: the tray may have moved on to the next scan meanwhile (#962).
          if (outcome.resetSession && sessionId) store.getState().dropSession(sessionId);
          store.getState().setOnline(true, outcome.message);
        }
        return;
      }
    }
  })().finally(() => inFlight.delete(store));
  inFlight.set(store, run);
  return run;
}
