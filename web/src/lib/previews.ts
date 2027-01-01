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
        states.set(source, { busy: false, error: e.message });
      }
    }
    running = false;
  }

  /** `first`: someone waits for it, so it goes before the others. */
  function load(source: string, first = false) {
    const state = states.get(source);
    if (state?.data) return;
    const waiting = queue.indexOf(source);
    if (state?.busy && (!first || waiting < 0)) return;
    if (waiting >= 0) queue.splice(waiting, 1);
    if (first) queue.unshift(source);
    else queue.push(source);
    states.set(source, { busy: true });
    work();
  }

  return { states, load };
}
