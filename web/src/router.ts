import { createRouter, createWebHistory } from "vue-router";
import { inClient } from "./lib/client";
import { loadSession, manages, session } from "./lib/session";
import AiView from "./views/AiView.vue";
import AccountView from "./views/AccountView.vue";
import ClientView from "./views/ClientView.vue";
import ConnectView from "./views/ConnectView.vue";
import CredentialsView from "./views/CredentialsView.vue";
import GameView from "./views/GameView.vue";
import DevicesView from "./views/DevicesView.vue";
import InstallsView from "./views/InstallsView.vue";
import ExtrasView from "./views/ExtrasView.vue";
import LibraryView from "./views/LibraryView.vue";
import MatchView from "./views/MatchView.vue";
import MatchesView from "./views/MatchesView.vue";
import SettingsView from "./views/SettingsView.vue";
import UsersView from "./views/UsersView.vue";
import WishesView from "./views/WishesView.vue";

declare module "vue-router" {
  interface RouteMeta {
    /** Reachable without an account. */
    open?: boolean;
    admin?: boolean;
  }
}

export const router = createRouter({
  history: createWebHistory(),
  scrollBehavior: (_to, _from, saved) => saved ?? { top: 0 },
  routes: [
    { path: "/", name: "library", component: LibraryView },
    { path: "/spiel/:id", name: "game", component: GameView, props: true },
    { path: "/spiel/:id/extras", name: "extras", component: ExtrasView, props: true },
    { path: "/spiel/:id/zuordnung", name: "match", component: MatchView, props: true, meta: { admin: true } },
    { path: "/wuensche", name: "wishes", component: WishesView },
    { path: "/konto", name: "account", component: AccountView },
    // The client does not offer itself, and installs on its own PC only: there, these addresses lead to the library.
    ...(inClient
      ? []
      : [
          { path: "/windows-client", name: "client", component: ClientView },
          { path: "/installationen", name: "installs", component: InstallsView },
          { path: "/pcs", name: "devices", component: DevicesView },
        ]),
    ...(inClient ? [{ path: "/einstellungen", name: "settings", component: SettingsView }] : []),
    { path: "/nutzer", name: "users", component: UsersView, meta: { admin: true } },
    { path: "/zuordnung", name: "matches", component: MatchesView, meta: { admin: true } },
    { path: "/ki", name: "ai", component: AiView, meta: { admin: true } },
    { path: "/einrichten", name: "setup", component: CredentialsView, props: { mode: "setup" }, meta: { open: true } },
    { path: "/anmelden", name: "login", component: CredentialsView, props: { mode: "login" }, meta: { open: true } },
    { path: "/einladung", name: "register", component: CredentialsView, props: { mode: "register" }, meta: { open: true } },
    { path: "/verbinden", name: "connect", component: ConnectView, meta: { open: true } },
    { path: "/:rest(.*)*", redirect: "/" },
  ],
});

router.beforeEach(async (to) => {
  if (!session.loaded) await loadSession();
  if (inClient && !session.server) return to.name === "connect" || { name: "connect" };
  if (to.name === "connect") return { name: "library" };
  if (session.setupRequired) return to.name === "setup" || { name: "setup" };
  if (!session.user) return (to.meta.open && to.name !== "setup") || { name: "login" };
  if (to.meta.open || (to.meta.admin && !manages.value)) return { name: "library" };
  return true;
});
