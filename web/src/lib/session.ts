import { computed, reactive } from "vue";
import { api, type User } from "./api";
import { client, inClient } from "./client";

export const session = reactive({
  loaded: false,
  /** Only the client has to be told where the server is. Its address, or null in a browser. */
  server: null as string | null,
  setupRequired: false,
  user: null as User | null,
});

/** Admins edit and manage in the browser only. The client is for playing. */
export const manages = computed(() => !inClient && !!session.user?.isAdmin);

/** Does nothing in the client as long as no server was chosen. */
export async function loadSession() {
  if (inClient) {
    session.server = await client.server();
    if (!session.server) return;
  }
  const status = await api.status();
  session.setupRequired = status.setupRequired;
  session.user = status.user;
  session.loaded = true;
}

/** The client asks again who is signed in, because the account can be changed in the browser meanwhile. */
export async function refreshUser() {
  const before = session.user;
  if (!before) return;
  // Without an answer, what is known stays.
  const status = await api.status().catch(() => null);
  if (status && session.user === before) session.user = status.user;
}

export async function leaveServer() {
  await client.disconnect();
  session.loaded = false;
  session.server = null;
  session.user = null;
}

export function signedIn(user: User) {
  session.setupRequired = false;
  session.user = user;
}

export async function signOut() {
  await api.logout();
  session.user = null;
}
