import type { GameVersion, GameVersions, System } from "./api";

const systems: System[] = ["windows", "linux", "mac"];

/**
 * The names of the versions in one order that keeps the order of every system. A name that only a later system has
 * goes before the next one of its system that is already there.
 */
export function mergeNames(versions: GameVersion[]): string[] {
  const merged: string[] = [];
  for (const system of systems) {
    const names = versions.flatMap((v) => (v.system === system && v.version !== null ? [v.version] : []));
    names.forEach((name, i) => {
      if (merged.includes(name)) return;
      const next = names.slice(i + 1).find((n) => merged.includes(n));
      merged.splice(next === undefined ? merged.length : merged.indexOf(next), 0, name);
    });
  }
  return merged;
}

/** The newest version of a system is its first offered one. */
function withNewest(content: GameVersions, versions: GameVersion[]): GameVersions {
  const first = new Map<System, GameVersion>();
  for (const v of versions) if (v.isOffered && !first.has(v.system)) first.set(v.system, v);
  return { ...content, versions: versions.map((v) => ({ ...v, isNewest: first.get(v.system) === v })) };
}

/** What the server will answer after sorting, to show it at once. */
export function withOrder(content: GameVersions, order: string[]): GameVersions {
  const place = (v: GameVersion) => (v.version === null ? order.length : order.indexOf(v.version));
  const versions = [...content.versions].sort(
    (a, b) => systems.indexOf(a.system) - systems.indexOf(b.system) || place(a) - place(b),
  );
  return withNewest(content, versions);
}

/** The same for hiding a version or offering it again. */
export function withOffer(content: GameVersions, version: GameVersion, isOffered: boolean): GameVersions {
  return withNewest(
    content,
    content.versions.map((v) => (v === version ? { ...v, isOffered } : v)),
  );
}
