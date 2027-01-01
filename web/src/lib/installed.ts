import { listen } from "@tauri-apps/api/event";
import { reactive } from "vue";
import { client, inClient, type InstalledGame, type Overview } from "./client";

/** The games on this computer, the same for the whole app. Stays empty in a browser. */
export const installed = reactive({ loaded: false, folder: null, games: [] } as Overview & { loaded: boolean });

/** The system of this computer, as the versions of a game name it. */
export const system = /Windows/.test(navigator.userAgent) ? "windows" : /Mac/.test(navigator.userAgent) ? "mac" : "linux";

/** Undefined as long as the size is unknown. */
export const percentOf = ({ done, total }: InstalledGame) =>
  total ? Math.min(100, Math.floor((done / total) * 100)) : undefined;

/** How far a game that is loading or unpacking has come, in words. */
export function progressOf(game: InstalledGame) {
  const name = game.status === "loading" ? "Lädt" : "Wird entpackt";
  const percent = percentOf(game);
  return percent === undefined ? `${name} …` : `${name}, ${percent} %`;
}

let reading: Promise<void> | null = null;
let outdated = false;

/** Reads the overview again. Never twice at once: a change during a read leads to one more read after it. */
export function refresh(): Promise<void> {
  if (!inClient) return Promise.resolve();
  outdated = true;
  return (reading ??= read());
}

async function read() {
  try {
    while (outdated) {
      outdated = false;
      Object.assign(installed, await client.games(), { loaded: true });
    }
  } finally {
    reading = null;
  }
}

// Listening first, so that no change gets lost.
if (inClient) void listen("games", refresh).then(refresh);
