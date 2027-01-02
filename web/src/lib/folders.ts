import { reactive, watch } from "vue";
import { client } from "./client";
import { formatSize } from "./games";
import { installed, isInstalled } from "./installed";

/** Free bytes per folder. Undefined as long as it is unknown, null if the drive cannot be reached. */
export const space = reactive<Record<string, number | null | undefined>>({});

export async function loadSpace(path: string) {
  space[path] = await client.folderSpace(path).catch(() => null);
}

/** Loads the free space now, and again when the folders or the installed games change. */
export function watchSpace(needed: () => boolean = () => true) {
  watch(
    // As text, because the overview is replaced with every bit of progress.
    () =>
      needed()
        ? JSON.stringify([installed.folders.map((f) => f.path), installed.games.map((g) => [g.id, isInstalled(g), g.folder])])
        : "",
    // Each folder on its own, so that a slow drive holds nothing up.
    (now) => now && installed.folders.forEach(({ path }) => void loadSpace(path)),
    { immediate: true },
  );
}

export function spaceText(path: string) {
  const free = space[path];
  if (free === undefined) return "";
  return free === null ? "Nicht erreichbar" : `${formatSize(free)} frei`;
}
