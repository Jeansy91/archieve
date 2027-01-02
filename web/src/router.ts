import { createRouter, createWebHistory } from "vue-router";
import { inClient } from "./lib/client";
import { loadSession, manages, session } from "./lib/session";
import AiView from "./views/AiView.vue";
import SourcesView from "./views/SourcesView.vue";
import AccountView from "./views/AccountView.vue";
import ClientAccountView from "./views/ClientAccountView.vue";
import ClientView from "./views/ClientView.vue";
import ConnectView from "./views/ConnectView.vue";
import CredentialsView from "./views/CredentialsView.vue";
import GameView from "./views/GameView.vue";
import DevicesView from "./views/DevicesView.vue";
import InstallsView from "./views/InstallsView.vue";
import ExtrasView from "./views/ExtrasView.vue";
import LibraryView from "./views/LibraryView.vue";
import MatchView from "./views/MatchView.vue";
import AdminLayout from "./views/AdminLayout.vue";
import ManageGamesView from "./views/ManageGamesView.vue";
import ManageStorageView from "./views/ManageStorageView.vue";
import ManageGameView from "./views/ManageGameView.vue";
import ManageMetadataView from "./views/ManageMetadataView.vue";
import ManageVersionsView from "./views/ManageVersionsView.vue";
import OverviewView from "./views/OverviewView.vue";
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

// Where the library was left, to get back there from the administration.
let libraryTop = 0;

export const router = createRouter({
  history: createWebHistory(),
  scrollBehavior(to, from, saved) {
    if (saved) return saved;
    if (from.path.startsWith("/verwaltung")) {
      if (to.name === "library") return { top: libraryTop };
      // Another view of the same list, or the other tab of a game.
      const tabs = ["admin-game", "admin-versions"];
      const tabbed = tabs.includes(String(from.name)) && tabs.includes(String(to.name)) && from.params.id === to.params.id;
      if (to.path === from.path || tabbed) return false;
    }
    return { top: 0 };
  },
  routes: [
    { path: "/", name: "library", component: LibraryView },
    { path: "/spiel/:id", name: "game", component: GameView, props: true },
    { path: "/spiel/:id/extras", name: "extras", component: ExtrasView, props: true },
    { path: "/wuensche", name: "wishes", component: WishesView },
    // The client has a slim page of its own and leaves password and security to the browser.
    { path: "/konto", name: "account", component: inClient ? ClientAccountView : AccountView },
    // The client does not offer itself, and installs on its own PC only: there, these addresses lead to the library.
    ...(inClient
      ? []
      : [
          { path: "/windows-client", name: "client", component: ClientView },
          { path: "/installationen", name: "installs", component: InstallsView },
          { path: "/pcs", name: "devices", component: DevicesView },
        ]),
    ...(inClient ? [{ path: "/einstellungen", name: "settings", component: SettingsView }] : []),
    {
      path: "/verwaltung",
      component: AdminLayout,
      meta: { admin: true },
      children: [
        { path: "", name: "admin", component: OverviewView },
        { path: "spiele", name: "admin-games", component: ManageGamesView },
        {
          path: "spiele/:id",
          component: ManageGameView,
          props: true,
          children: [
            { path: "", name: "admin-game", component: ManageMetadataView },
            { path: "versionen", name: "admin-versions", component: ManageVersionsView },
          ],
        },
        { path: "spiele/:id/zuordnung", name: "match", component: MatchView, props: true },
        { path: "spieldateien", name: "admin-storage", component: ManageStorageView },
        { path: "wuensche", name: "admin-wishes", component: WishesView, props: { admin: true } },
        { path: "nutzer", name: "users", component: UsersView },
        { path: "quellen", name: "admin-sources", component: SourcesView },
        { path: "ki", name: "ai", component: AiView },
      ],
    },
    // Old addresses.
    { path: "/nutzer", redirect: "/verwaltung/nutzer" },
    { path: "/zuordnung", redirect: "/verwaltung/spiele?ansicht=zuordnung" },
    { path: "/ki", redirect: "/verwaltung/ki" },
    { path: "/spiel/:id/zuordnung", redirect: (to) => `/verwaltung/spiele/${encodeURIComponent(String(to.params.id))}/zuordnung` },
    { path: "/einrichten", name: "setup", component: CredentialsView, props: { mode: "setup" }, meta: { open: true } },
    { path: "/anmelden", name: "login", component: CredentialsView, props: { mode: "login" }, meta: { open: true } },
    { path: "/einladung", name: "register", component: CredentialsView, props: { mode: "register" }, meta: { open: true } },
    { path: "/verbinden", name: "connect", component: ConnectView, meta: { open: true } },
    { path: "/:rest(.*)*", redirect: "/" },
  ],
});

router.beforeEach(async (to, from) => {
  if (from.name === "library") libraryTop = window.scrollY;
  if (!session.loaded) await loadSession();
  if (inClient && !session.server) return to.name === "connect" || { name: "connect" };
  if (to.name === "connect") return { name: "library" };
  if (session.setupRequired) return to.name === "setup" || { name: "setup" };
  if (!session.user) {
    if (to.meta.open && to.name !== "setup") return true;
    // History state, not the query: it survives a reload, and a foreign link cannot set it.
    return { name: "login", state: to.fullPath === "/" ? {} : { wanted: to.fullPath } };
  }
  if (to.meta.open || (to.meta.admin && !manages.value)) return { name: "library" };
  return true;
});
