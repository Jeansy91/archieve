import { createRouter, createWebHistory } from "vue-router";
import { loadSession, session } from "./lib/session";
import AccountView from "./views/AccountView.vue";
import CredentialsView from "./views/CredentialsView.vue";
import LibraryView from "./views/LibraryView.vue";
import UsersView from "./views/UsersView.vue";

declare module "vue-router" {
  interface RouteMeta {
    /** Reachable without an account. */
    open?: boolean;
    admin?: boolean;
  }
}

export const router = createRouter({
  history: createWebHistory(),
  routes: [
    { path: "/", name: "library", component: LibraryView },
    { path: "/konto", name: "account", component: AccountView },
    { path: "/nutzer", name: "users", component: UsersView, meta: { admin: true } },
    { path: "/einrichten", name: "setup", component: CredentialsView, props: { mode: "setup" }, meta: { open: true } },
    { path: "/anmelden", name: "login", component: CredentialsView, props: { mode: "login" }, meta: { open: true } },
    { path: "/einladung", name: "register", component: CredentialsView, props: { mode: "register" }, meta: { open: true } },
    { path: "/:rest(.*)*", redirect: "/" },
  ],
});

router.beforeEach(async (to) => {
  if (!session.loaded) await loadSession();
  if (session.setupRequired) return to.name === "setup" || { name: "setup" };
  if (!session.user) return (to.meta.open && to.name !== "setup") || { name: "login" };
  if (to.meta.open || (to.meta.admin && !session.user.isAdmin)) return { name: "library" };
  return true;
});
