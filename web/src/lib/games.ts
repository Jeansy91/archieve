import type { Game } from "./api";

export const collator = new Intl.Collator("de", { numeric: true, sensitivity: "base" });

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

const byName = (a: Game, b: Game) => collator.compare(nameOf(a), nameOf(b)) || (a.year ?? 0) - (b.year ?? 0);

/** The titles that more than one game has. Only the year tells them apart. */
export function sharedTitles(games: Game[]): Set<string> {
  const seen = new Set<string>();
  const shared = new Set<string>();
  for (const { title } of games) (seen.has(title) ? shared : seen).add(title);
  return shared;
}

/** The games by first letter. "#" holds the rest and comes first. */
export function groupGames(games: Game[]): LetterGroup[] {
  const groups = new Map<string, Game[]>();
  for (const game of games) {
    const letter = letterOf(game.title);
    const group = groups.get(letter);
    if (group) group.push(game);
    else groups.set(letter, [game]);
  }
  return [...groups]
    .map(([letter, found]) => ({ letter, games: found.sort(byName) }))
    .sort((a, b) => (a.letter < b.letter ? -1 : 1));
}

export const NO_GENRE = "Ohne Genre";
export const genreOf = (game: Game) => game.genre ?? NO_GENRE;

/** The genres of the library, the most frequent first and the games without one last. */
export function genresOf(games: Game[]): string[] {
  const counts = countGenres(games);
  return [...counts.keys()].sort(
    (a, b) =>
      Number(a === NO_GENRE) - Number(b === NO_GENRE) || counts.get(b)! - counts.get(a)! || collator.compare(a, b),
  );
}

export function countGenres(games: Game[]): Map<string, number> {
  const counts = new Map<string, number>();
  for (const game of games) counts.set(genreOf(game), (counts.get(genreOf(game)) ?? 0) + 1);
  return counts;
}

const wordsOf = (query: string) => plain(query).split(/\s+/).filter(Boolean);

/** Whether the text contains every word of the query, without regard to case and accents. */
export function hasWords(text: string, query: string) {
  const simple = plain(text);
  return wordsOf(query).every((word) => simple.includes(word));
}

/**
 * The games whose title and edition contain every word of the query. The best match comes first: the
 * title itself, then titles that start with the query, then those with a word that starts with it.
 */
export function searchGames(games: Game[], query: string): Game[] {
  const words = wordsOf(query);
  const wanted = words.join(" ");
  const rank = (game: Game) => {
    const title = plain(game.title);
    if (title === wanted) return 0;
    if (title.startsWith(wanted)) return 1;
    return ` ${title}`.includes(` ${wanted}`) ? 2 : 3;
  };
  return games
    .filter((game) => words.every((word) => plain(nameOf(game)).includes(word)))
    .map((game) => ({ game, rank: rank(game) }))
    .sort((a, b) => a.rank - b.rank || byName(a.game, b.game))
    .map(({ game }) => game);
}

/** Cuts a text into parts, so that the searched words can be marked. */
export function markParts(text: string, query: string): { text: string; hit: boolean }[] {
  const letters = [...text.normalize("NFC")];
  // Letter by letter, so that positions stay the same although accents are removed.
  const simple = letters.map((letter) => [...plain(letter)][0] ?? letter);
  const hits = letters.map(() => false);
  for (const word of wordsOf(query).map((w) => [...w])) {
    for (let i = 0; i + word.length <= simple.length; i++)
      if (word.every((letter, n) => simple[i + n] === letter)) hits.fill(true, i, i + word.length);
  }
  const parts: { text: string; hit: boolean }[] = [];
  letters.forEach((letter, i) => {
    const last = parts.at(-1);
    if (last && last.hit === hits[i]) last.text += letter;
    else parts.push({ text: letter, hit: hits[i]! });
  });
  return parts;
}

export interface Tile {
  game: Game;
  /** Set on the first game of a letter. */
  letter?: string;
}

/** Rows of equal length. */
export function tileRows(groups: LetterGroup[], columns: number): Tile[][] {
  const tiles = groups.flatMap(({ letter, games }) =>
    games.map((game, i): Tile => (i === 0 ? { game, letter } : { game })),
  );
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

/** What a way to start a game is called: its name, or the file without folder and ending. */
export const startLabel = ({ name, path }: { name: string | null; path: string }) =>
  name || path.slice(path.lastIndexOf("/") + 1).replace(/(?<=.)\.[^.]*$/, "");
