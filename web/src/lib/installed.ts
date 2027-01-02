import { listen } from "@tauri-apps/api/event";
import { reactive } from "vue";
import { client, fileAddress, inClient, type GameUpdate, type InstalledGame, type Overview } from "./client";

/** The games on this computer, the same for the whole app. Stays empty in a browser. */
export const installed = reactive({ loaded: false, folder: null, folders: [], games: [], paused: false } as Overview & { loaded: boolean });

/** The system of this computer, as the versions of a game name it. */
export const system = /Windows/.test(navigator.userAgent) ? "windows" : /Mac/.test(navigator.userAgent) ? "mac" : "linux";

/** An installation, or the update of a game. */
export type Job = InstalledGame | GameUpdate;

/** Installed games can be played, even while their update loads. */
export const isInstalled = ({ status }: InstalledGame) => status === "ready" || status === "running";

export const working = ({ status }: Job) => status === "loading" || status === "unpacking";

/** While its files are exchanged, a game cannot be started. */
export const blocked = (update: GameUpdate | null) => !!update && (update.begun || update.status === "applying");

/** Undefined as long as the size is unknown. */
export const percentOf = ({ done, total }: Pick<Job, "done" | "total">) =>
  total ? Math.min(100, Math.floor((done / total) * 100)) : undefined;

/** How far a job that is loading, unpacking or applying has come, in words. */
export function progressOf(job: Job) {
  if (job.status === "applying") return "Wird eingerichtet …";
  const percent = percentOf(job);
  if (job.status === "loading" && installed.paused) return percent === undefined ? "Pausiert" : `Pausiert, ${percent} %`;
  const name = job.status === "loading" ? "Lädt" : "Wird entpackt";
  return percent === undefined ? `${name} …` : `${name}, ${percent} %`;
}

export const pictureOf = ({ id, title, picture }: InstalledGame) => ({
  title,
  cover: picture === null ? null : fileAddress(`/installed/${id}?v=${picture}`),
});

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
