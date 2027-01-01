import type { Game } from "./api";

const collator = new Intl.Collator("de", { numeric: true, sensitivity: "base" });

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

const nameOf = (game: Game) => (game.edition ? `${game.title} ${game.edition}` : game.title);

/** The games whose title and edition contain every word of the query, by first letter. "#" holds the rest and comes first. */
export function groupGames(games: Game[], query: string): LetterGroup[] {
  const words = plain(query).split(/\s+/);
  const groups = new Map<string, Game[]>();
  for (const game of games) {
    const name = plain(nameOf(game));
    if (!words.every((word) => name.includes(word))) continue;
    const letter = letterOf(game.title);
    const group = groups.get(letter);
    if (group) group.push(game);
    else groups.set(letter, [game]);
  }
  return [...groups]
    .map(([letter, found]) => ({ letter, games: found.sort((a, b) => collator.compare(nameOf(a), nameOf(b))) }))
    .sort((a, b) => (a.letter < b.letter ? -1 : 1));
}

export type Tile = { letter: string } | { game: Game };

/** Rows of equal length: each letter takes a tile of its own in front of its games. */
export function tileRows(groups: LetterGroup[], columns: number): Tile[][] {
  const tiles: Tile[] = groups.flatMap(({ letter, games }) => [{ letter }, ...games.map((game) => ({ game }))]);
  const rows: Tile[][] = [];
  for (let i = 0; i < tiles.length; i += columns) rows.push(tiles.slice(i, i + columns));
  return rows;
}

const sizeFormat = new Intl.NumberFormat("de-DE", { maximumSignificantDigits: 3 });

export function formatSize(bytes: number) {
  const units = ["B", "KB", "MB", "GB", "TB"];
  let unit = 0;
  while (bytes >= 999.5 && unit < units.length - 1) {
    bytes /= 1000;
    unit++;
  }
  return `${sizeFormat.format(bytes)} ${units[unit]}`;
}

export const countGames = (n: number) => (n === 1 ? "1 Spiel" : `${n} Spiele`);
