import { onMounted, onUnmounted, reactive, ref } from "vue";
import { api, ApiError, type ManagedGame, type ManageGames, type Release } from "./api";
import { countGames } from "./games";
import { session } from "./session";
import { loadWishNews } from "./wishes";

/** The games of the administration, shared by its pages and the numbers in its sidebar. */
export const manage = reactive({ data: null as ManageGames | null, error: "" });

// Only the answer of the newest request counts.
let loads = 0;
let latest = Promise.resolve();
let shown = "";

/** Resolves once the answer of the newest request is there. */
export function loadManage(): Promise<void> {
  const number = ++loads;
  latest = (async () => {
    try {
      const found = await api.manageGames();
      if (number !== loads) return latest;
      // Without a change nothing has to be drawn again.
      const text = JSON.stringify(found);
      if (text !== shown || !manage.data) {
        shown = text;
        manage.data = found;
      }
      manage.error = "";
    } catch (e) {
      if (!(e instanceof ApiError)) throw e;
      if (number !== loads) return latest;
      if (e.status === 401) session.user = null;
      else if (!manage.data) manage.error = e.message;
    }
  })();
  return latest;
}

export const isUnmatched = (game: ManagedGame) => game.state === "match" || game.state === "pending";
export const needsStartFile = (game: ManagedGame) => game.state === "clear" || game.state === "choose";

/** What the page of a game says about it. */
export const stateTexts: Record<ManagedGame["state"], string> = {
  pending: "Fehlt noch: die Zuordnung, Archieve sucht sie noch",
  match: "Fehlt noch: die Zuordnung",
  checking: "Archieve sieht in die Archive …",
  clear: "Bereit zur Freigabe",
  choose: "Fehlt noch: die Startdatei",
  gog: "Wartet auf die GOG-Installation",
  unsupported: "Nicht unterstützt",
  hidden: "Keine Version wird angeboten",
  ready: "In der Bibliothek",
};

/** What the bar at the lower edge tells. */
export interface ReleaseNote {
  text: string;
  /** What "Rückgängig" takes back, null if there is nothing to take back. */
  undo: Release[] | null;
  failed?: boolean;
}

/** Releasing games and taking it back. */
export function useRelease() {
  const note = ref<ReleaseNote | null>(null);
  /** Ids of the games that are on their way. */
  const busy = reactive(new Set<string>());

  async function act(games: Release[], work: () => Promise<ReleaseNote>) {
    if (games.some((g) => busy.has(g.id))) return false;
    games.forEach((g) => busy.add(g.id));
    try {
      note.value = await work();
      await Promise.all([loadManage(), loadWishNews()]);
      return true;
    } catch (e) {
      if (!(e instanceof ApiError)) throw e;
      if (e.status === 401) session.user = null;
      note.value = { text: e.message, undo: note.value?.undo ?? null, failed: true };
      return false;
    } finally {
      games.forEach((g) => busy.delete(g.id));
    }
  }

  const titleOf = (id: string) => manage.data?.games.find((g) => g.id === id)?.title ?? "Das Spiel";
  const countText = (ids: string[], title: string) => (ids.length === 1 ? `„${title}“ ist` : `${countGames(ids.length)} sind`);

  const release = (games: Release[]) => {
    const title = titleOf(games[0]!.id);
    return act(games, async () => {
      const changed: string[] = [];
      // The server takes up to 1000 at once.
      for (let i = 0; i < games.length; i += 1000) changed.push(...(await api.release(games.slice(i, i + 1000))).changed);
      if (!changed.length) return { text: "Nichts geändert: Eine Startdatei ist schon festgelegt.", undo: null };
      const first = changed.length === 1 ? titleOf(changed[0]!) : title;
      return {
        text: `${countText(changed, first)} jetzt in der Bibliothek.`,
        undo: games.filter((g) => changed.includes(g.id)),
      };
    });
  };

  const undo = () => {
    const games = note.value?.undo;
    if (!games) return Promise.resolve(false);
    const title = titleOf(games[0]!.id);
    return act(games, async () => {
      const changed: string[] = [];
      for (let i = 0; i < games.length; i += 1000) changed.push(...(await api.undoRelease(games.slice(i, i + 1000))).changed);
      if (!changed.length) return { text: "Nichts zurückgenommen: Die Startdateien wurden inzwischen geändert.", undo: null };
      return { text: `Zurückgenommen: ${countText(changed, title)} nicht mehr in der Bibliothek.`, undo: null };
    });
  };

  return { note, busy, release, undo };
}

/** How high the music player is, so that a bar at the lower edge stays above it. */
export function usePlayerHeight() {
  const height = ref(0);
  const observer = new ResizeObserver(([entry]) => (height.value = (entry!.target as HTMLElement).offsetHeight));
  onMounted(() => {
    const player = document.querySelector(".player");
    if (player) observer.observe(player);
  });
  onUnmounted(() => observer.disconnect());
  return height;
}
