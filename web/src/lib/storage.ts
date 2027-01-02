import { reactive } from "vue";
import { client, type DriveSpace, type InstalledGame } from "./client";
import { isInstalled, system } from "./installed";

/** The drive of each games folder. Undefined while unknown, null if it cannot be reached. */
export const drives = reactive<Record<string, DriveSpace | null | undefined>>({});
/** Bytes per game. Undefined while unknown, null if they cannot be read. */
export const sizes = reactive<Record<string, number | null | undefined>>({});

const asked: Record<string, Promise<void>> = {};
const latest: Record<string, object> = {};

export function loadDrive(folder: string) {
  const question = (latest[folder] = {});
  asked[folder] = client
    .driveOf(folder)
    .catch(() => null)
    .then((found) => {
      // A slow answer must not replace a newer one.
      if (latest[folder] === question) drives[folder] = found;
    });
}

/** The drive of a folder as the system writes it, or the folder while that is unknown. */
export function rootOf(folder: string) {
  const root = drives[folder]?.root;
  if (!root) return folder;
  return system === "windows" ? root.replace(/\\$/, "") : root;
}

export function nameOf(folder: string) {
  const name = drives[folder]?.name;
  return name ? `${rootOf(folder)} ${name}` : rootOf(folder);
}

/** What can change the size of a game. Progress does not count. */
export const sizeState = (game: InstalledGame) =>
  `${game.version} ${isInstalled(game) ? "ready" : game.status} ${game.update?.status}`;

const measured = new Map<string, string>();
const queues: Record<string, Promise<void>> = {};

/** The known sizes stay, but are asked for again. */
export const outdateSizes = () => measured.clear();

/** One game at a time per drive, because a hard disk gets slow with more. */
export async function measure(folder: string, games: InstalledGame[]) {
  const due = games.filter((game) => measured.get(game.id) !== sizeState(game));
  if (!due.length) return;
  due.forEach((game) => measured.set(game.id, sizeState(game)));
  await asked[folder];
  const drive = drives[folder]?.root ?? folder;
  for (const { id } of due) {
    queues[drive] = (queues[drive] ?? Promise.resolve()).then(async () => {
      sizes[id] = await client.gameSize(id).catch(() => null);
    });
  }
}
