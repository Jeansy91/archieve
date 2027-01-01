import { computed, onMounted, onUnmounted, reactive, watch } from "vue";
import { api, ApiError, type Device, type Install } from "./api";
import { inClient } from "./client";
import { session } from "./session";

/** The PCs of the user and what they are to install. Only the browser asks for it, the client never. */
export const remote = reactive({
  loaded: false,
  devices: [] as Device[],
  installs: [] as Install[],
  /** Why there is nothing to show yet. Later failures stay silent. */
  error: "",
});

export const isActive = ({ state }: Install) => state !== "failed" && state !== "done";

export const activeCount = computed(() => remote.installs.filter(isActive).length);

// Answers to questions from before a change are dropped.
let version = 0;
let running: Promise<void> | null = null;

/** Never twice at once: a change during a read leads to one more read after it. */
export function loadInstalls(): Promise<void> {
  if (inClient) return Promise.resolve();
  if (!session.user) {
    version++;
    Object.assign(remote, { loaded: false, devices: [], installs: [], error: "" });
    return Promise.resolve();
  }
  return (running ??= read().finally(() => (running = null)));
}

async function read() {
  let asked: number;
  do {
    asked = version;
    try {
      const [devices, installs] = await Promise.all([api.devices(), api.installs()]);
      if (asked === version) Object.assign(remote, { devices, installs, loaded: true, error: "" });
    } catch (e) {
      if (!(e instanceof ApiError)) throw e;
      if (asked !== version) continue;
      if (e.status === 401) session.user = null;
      else if (!remote.loaded) remote.error = e.message;
    }
  } while (asked !== version && session.user);
}

/** Sends a change and reads again, also if it failed: then the page was probably outdated. */
export async function changeInstalls(work: () => Promise<unknown>) {
  try {
    await work();
  } finally {
    version++;
    await loadInstalls();
  }
}

/** Keeps the store fresh while the component is there and the tab is visible. */
export function watchInstalls() {
  let timer: number | undefined;
  let isGone = false;
  function wait() {
    clearTimeout(timer);
    if (!isGone && !document.hidden) timer = window.setTimeout(ask, activeCount.value ? 2_000 : 15_000);
  }
  async function ask() {
    clearTimeout(timer);
    if (!document.hidden) await loadInstalls();
    wait();
  }
  // Something may have started or ended in the meantime.
  watch(() => activeCount.value > 0, wait);
  onMounted(() => {
    document.addEventListener("visibilitychange", ask);
    void ask();
  });
  onUnmounted(() => {
    isGone = true;
    clearTimeout(timer);
    document.removeEventListener("visibilitychange", ask);
  });
}
