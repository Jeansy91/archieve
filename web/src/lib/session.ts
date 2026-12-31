import { reactive } from "vue";
import { api, type User } from "./api";

export const session = reactive({
  loaded: false,
  setupRequired: false,
  user: null as User | null,
});

export async function loadSession() {
  const status = await api.status();
  session.setupRequired = status.setupRequired;
  session.user = status.user;
  session.loaded = true;
}

export function signedIn(user: User) {
  session.setupRequired = false;
  session.user = user;
}

export async function signOut() {
  await api.logout();
  session.user = null;
}
