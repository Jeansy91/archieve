import { reactive } from "vue";
import { api, ApiError } from "./api";
import { session } from "./session";

/** What the number next to "Wünsche" counts. */
export const wishNews = reactive({ news: 0, waiting: 0 });

// Only the answer of the newest request counts.
let loads = 0;

/** Without an answer the old numbers stay: nobody has to hear about that. */
export async function loadWishNews() {
  const number = ++loads;
  if (!session.user) {
    Object.assign(wishNews, { news: 0, waiting: 0 });
    return;
  }
  try {
    const fresh = await api.wishNews();
    if (number === loads) Object.assign(wishNews, fresh);
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401) session.user = null;
  }
}
