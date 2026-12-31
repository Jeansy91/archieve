import type { Game } from "./api";

const collator = new Intl.Collator("de", { numeric: true, sensitivity: "base" });
const sizeFormat = new Intl.NumberFormat("de-DE", { maximumSignificantDigits: 3 });

/** Lower case without accents, so that "ä" is found by "a" and listed under A. */
const plain = (text: string) =>
  text
    .normalize("NFD")
    .replace(/\p{M}/gu, "")
    .toLowerCase();

function letterOf(title: string) {
  const first = plain(title).match(/[\p{L}\p{N}]/u)?.[0] ?? "";
  return /[a-z]/.test(first) ? first.toUpperCase() : "#";
}

export interface LetterGroup {
  letter: string;
  games: Game[];
}

/** The games whose title contains every word of the query, by first letter. "#" holds the rest and comes first. */
export function groupGames(games: Game[], query: string): LetterGroup[] {
  const words = plain(query).split(/\s+/);
  const groups = new Map<string, Game[]>();
  for (const game of games) {
    const title = plain(game.title);
    if (!words.every((word) => title.includes(word))) continue;
    const letter = letterOf(game.title);
    const group = groups.get(letter);
    if (group) group.push(game);
    else groups.set(letter, [game]);
  }
  return [...groups]
    .map(([letter, found]) => ({ letter, games: found.sort((a, b) => collator.compare(a.title, b.title)) }))
    .sort((a, b) => (a.letter < b.letter ? -1 : 1));
}

export function formatSize(bytes: number) {
  const units = ["B", "KB", "MB", "GB", "TB"];
  let unit = 0;
  while (bytes >= 1000 && unit < units.length - 1) {
    bytes /= 1000;
    unit++;
  }
  return `${sizeFormat.format(bytes)} ${units[unit]}`;
}

export const countGames = (n: number) => (n === 1 ? "1 Spiel" : `${n} Spiele`);
