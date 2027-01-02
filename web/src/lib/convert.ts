import type { StorageJob } from "./api";

export const isActive = (job: StorageJob) => job.state === "waiting" || job.state === "running";

const steps: Record<NonNullable<StorageJob["step"]>, string> = {
  compare: "Vergleicht die Dateien",
  extract: "Entpackt, was sich geändert hat",
  pack: "Packt das Update",
  verify: "Prüft das Ergebnis",
  downloads: "Fertig. Wartet, bis niemand die Version mehr herunterlädt",
};

/** What a waiting or running job is doing. */
export function activityOf(job: StorageJob) {
  if (job.state === "waiting") return "Wartet";
  return job.step ? steps[job.step] : "Läuft …";
}
