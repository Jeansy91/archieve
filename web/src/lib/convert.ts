import type { PackSettings, StorageJob } from "./api";

export const isActive = (job: StorageJob) => job.state === "waiting" || job.state === "running";

const steps: Record<NonNullable<StorageJob["step"]>, string> = {
  compare: "Vergleicht die Dateien",
  extract: "Entpackt, was sich geändert hat",
  pack: "Packt das Update",
  verify: "Prüft das Ergebnis",
  downloads: "Fertig. Wartet, bis niemand die Version mehr herunterlädt",
};

/** Where another format is packed, not an update. */
const formatSteps: typeof steps = { ...steps, extract: "Entpackt die Version", pack: "Packt neu" };

/** What a waiting or running job is doing. */
export function activityOf(job: StorageJob) {
  if (job.state === "waiting") return "Wartet";
  return job.step ? (job.kind === "format" ? formatSteps : steps)[job.step] : "Läuft …";
}

/** Why these settings cannot be saved, or "". */
export function packProblem({ wordSize, threads }: PackSettings) {
  const within = (n: number, from: number, to: number) => Number.isInteger(n) && n >= from && n <= to;
  if (!within(wordSize, 5, 273)) return "Die Wortgröße muss eine ganze Zahl von 5 bis 273 sein.";
  if (!within(threads, 1, 64)) return "Threads muss eine ganze Zahl von 1 bis 64 sein.";
  return "";
}
