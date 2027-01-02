import { reactive, watch } from "vue";
import { api, type GameVersion, type GameVersions } from "./api";
import { inClient, type InstalledGame } from "./client";
import { dueMove, installed, isInstalled, system } from "./installed";
import { session } from "./session";

/** The newest version of each game for this computer, as far as the server has told. */
const newest = reactive(new Map<string, GameVersion>());

/** The server sorts the versions, so they are never compared here. */
export function noteVersions(id: string, { versions }: GameVersions) {
  const found = versions.find((v) => v.system === system && v.isNewest);
  if (found) newest.set(id, found);
  else newest.delete(id);
}

/** What an installed game can be updated to. Null if nothing, or if an update is already under way. */
export function updateOf(game: InstalledGame) {
  if (!isInstalled(game) || game.update || dueMove(game) || !newest.has(game.id)) return null;
  const { version, formerly } = newest.get(game.id)!;
  const own = game.version?.toLowerCase();
  // A former name means that the installed version has only been renamed.
  const isSame = version?.toLowerCase() === own || formerly?.some((name) => name.toLowerCase() === own);
  return isSame ? null : { version };
}

// A game whose update ends counts as new, so that it is asked about again.
const askable = () => (session.user ? installed.games.filter((g) => isInstalled(g) && !g.update).map((g) => g.id) : []);

const queue = new Set<string>();
let asking = false;

/** One request after the other. */
async function ask(ids: string[]) {
  for (const id of ids) queue.add(id);
  if (asking) return;
  asking = true;
  for (const id of queue) {
    queue.delete(id);
    if (!session.user) continue;
    try {
      noteVersions(id, await api.versions(id));
    } catch {
      // What was known before stays.
    }
  }
  asking = false;
}

if (inClient) {
  // The ids as one text: the overview changes several times a second while something loads.
  watch(
    () => JSON.stringify(askable()),
    (now, before) => {
      const known = new Set<string>(JSON.parse(before ?? "[]"));
      void ask((JSON.parse(now) as string[]).filter((id) => !known.has(id)));
    },
    { immediate: true },
  );
  setInterval(() => void ask(askable()), 60 * 60 * 1000);
}
