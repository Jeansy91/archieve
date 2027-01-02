import { ref } from "vue";
import { api, ApiError, type RenameItem, type RenameResult, type StorageFinding, type StorageReport } from "./api";
import { loadManage } from "./manage";
import { session } from "./session";

export type RenameKind = RenameItem["kind"];

export const isFixable = (f: StorageFinding) =>
  f.target !== null && ((f.kind === "folder" && f.reason === "pattern") || (f.kind === "name" && f.reason === "schema"));

/** One item per game: updates refer to each other, so its versions are renamed together. */
export function itemsOf(findings: StorageFinding[], kind: RenameKind): RenameItem[] {
  const items = new Map<string, RenameItem>();
  for (const f of findings) {
    if (f.kind !== kind || !isFixable(f)) continue;
    let item = items.get(f.gameId);
    if (!item) items.set(f.gameId, (item = { gameId: f.gameId, kind, names: [] }));
    item.names.push({ current: f.current, target: f.target! });
  }
  return [...items.values()];
}

export const countNames = (items: RenameItem[]) => items.reduce((sum, item) => sum + item.names.length, 0);

const chunk = 25;

/** Renaming and taking it back. `apply` shows a report, `reload` asks for one after a request failed. */
export function useRename(apply: (report: StorageReport) => Promise<void>, reload: () => Promise<void>) {
  const busy = ref(false);
  /** What is going on, empty if that needs no words. */
  const progress = ref("");
  /** What was done, and what "Rückgängig" takes back, oldest first. */
  const note = ref<{ text: string; kind: RenameKind; undoIds: string[] } | null>(null);
  const failures = ref<RenameResult["failed"]>([]);
  /** Why a request failed as a whole. */
  const problem = ref("");

  async function act(work: () => Promise<void>) {
    busy.value = true;
    failures.value = [];
    problem.value = "";
    try {
      await work();
    } catch (e) {
      if (!(e instanceof ApiError)) throw e;
      if (e.status === 401) session.user = null;
      else {
        problem.value = e.message;
        // The server may have done a part of it.
        await Promise.all([reload(), loadManage()]);
      }
    } finally {
      progress.value = "";
      busy.value = false;
    }
  }

  async function take(result: RenameResult) {
    failures.value = [...failures.value, ...result.failed];
    await apply(result.report);
    // It holds the folder names.
    if (result.renamed.length) void loadManage();
    return countNames(result.renamed);
  }

  const named = (kind: RenameKind, count: number) =>
    kind === "folder" ? `${count} Ordner` : count === 1 ? "1 Version" : `${count} Versionen`;

  function rename(kind: RenameKind, items: RenameItem[], showsCount: boolean) {
    if (busy.value) return Promise.resolve();
    note.value = null;
    return act(async () => {
      const total = countNames(items);
      const undoIds: string[] = [];
      let renamed = 0;
      let sent = 0;
      for (let i = 0; i < items.length; i += chunk) {
        progress.value = showsCount ? `${sent} von ${total} …` : "Wird umbenannt …";
        const part = items.slice(i, i + chunk);
        const result = await api.renameStorage(part);
        if (result.undoId) undoIds.push(result.undoId);
        renamed += await take(result);
        sent += countNames(part);
        // Told at once: it stays if a later part fails.
        if (renamed) note.value = { text: `${named(kind, renamed)} umbenannt.`, kind, undoIds: [...undoIds] };
      }
    });
  }

  /** Resolves with the key of the first row that is back. */
  async function undo() {
    const done = note.value;
    if (busy.value || !done?.undoIds.length) return null;
    let first: string | null = null;
    await act(async () => {
      let restored = 0;
      const left = [...done.undoIds];
      while (left.length) {
        progress.value = "Wird zurückgenommen …";
        const result = await api.undoRename(left.at(-1)!);
        left.pop();
        restored += await take(result);
        if (result.renamed[0]) first = `${done.kind}-${result.renamed[0].gameId}`;
        const text = restored
          ? `Zurückgenommen: ${named(done.kind, restored)} ${restored === 1 ? "heißt" : "heißen"} wieder wie vorher.`
          : "Nichts zurückgenommen.";
        note.value = { text, kind: done.kind, undoIds: [...left] };
      }
    });
    return first;
  }

  return { busy, progress, note, failures, problem, rename, undo };
}
