import { onUnmounted, reactive } from "vue";
import { api, ApiError, type MatchPreview } from "./api";
import { session } from "./session";

export interface PreviewState {
  /** Waiting or being loaded. */
  busy: boolean;
  data?: MatchPreview;
  error?: string;
}

/** What the entries of a game would bring. Loaded one after the other and kept per source. */
export function usePreviews(id: string) {
  const states = reactive(new Map<string, PreviewState>());
  const queue: string[] = [];
  let running = false;
  let gone = false;
  onUnmounted(() => (gone = true));

  async function work() {
    if (running) return;
    running = true;
    while (queue.length && !gone) {
      const source = queue.shift()!;
      try {
        states.set(source, { busy: false, data: await api.matchPreview(id, source) });
      } catch (e) {
        if (!(e instanceof ApiError)) {
          running = false;
          throw e;
        }
        if (e.status === 401) session.user = null;
        // What an earlier try brought stays.
        states.set(source, { busy: false, data: states.get(source)?.data, error: e.message });
      }
    }
    running = false;
  }

  function enqueue(source: string) {
    states.set(source, { busy: true, data: states.get(source)?.data });
    queue.push(source);
    work();
  }

  /** Nothing happens if the entry is loaded, waiting or has failed. */
  const load = (source: string) => states.has(source) || enqueue(source);

  /** After an error or an incomplete answer. */
  const retry = (source: string) => states.get(source)?.busy || enqueue(source);

  /** Forgets that an entry waits, for example because it is not marked anymore. */
  function drop(source: string) {
    const waiting = queue.indexOf(source);
    if (waiting < 0) return;
    queue.splice(waiting, 1);
    const data = states.get(source)?.data;
    if (data) states.set(source, { busy: false, data });
    else states.delete(source);
  }

  return { states, load, retry, drop };
}
