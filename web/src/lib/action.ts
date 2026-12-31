import { ref } from "vue";
import { ApiError } from "./api";
import { session } from "./session";

/** Runs a request while tracking whether it is busy and what went wrong. */
export function useAction() {
  const busy = ref(false);
  const error = ref("");

  async function run(work: () => Promise<void>) {
    if (busy.value) return;
    busy.value = true;
    error.value = "";
    try {
      await work();
    } catch (e) {
      if (!(e instanceof ApiError)) throw e;
      error.value = e.message;
      // The session ended elsewhere. App.vue then sends the user to the login page.
      if (e.status === 401) session.user = null;
    } finally {
      busy.value = false;
    }
  }

  return { busy, error, run };
}

const dateFormat = new Intl.DateTimeFormat("de-DE", { dateStyle: "medium" });
export const formatDate = (iso: string) => dateFormat.format(new Date(iso));
