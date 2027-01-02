import { ref } from "vue";
import type { Candidate, MatchPreview, PictureKind } from "./api";

/** How many entries can belong to a game. */
export const maxEntries = 5;

export const pictureKindList: { kind: PictureKind; title: string; limit: number }[] = [
  { kind: "cover", title: "Cover", limit: 1 },
  { kind: "banner", title: "Banner", limit: 1 },
  { kind: "logo", title: "Logo", limit: 1 },
  { kind: "screenshots", title: "Gameplay-Bilder", limit: 12 },
];

export type PictureOffer = MatchPreview["pictures"][number];

const shops: Record<string, string> = { steam: "Steam", gog: "GOG", igdb: "IGDB", wikidata: "Wikipedia" };
/** The website of an entry, from a source such as "steam:400". Undefined for an unknown one. */
export const shopName = (source: string): string | undefined => shops[source.split(":")[0]!];

/** Wikipedia has no pictures. */
const hasPictures = (source: string) => !source.startsWith("wiki");

/** The entry a picture comes from, null for SteamGridDB, which belongs to none. */
export function entryOf(pictureId: string) {
  const found = /^(steam|gog|igdb)-(\d+)-/.exec(pictureId);
  return found && `${found[1]}:${found[2]}`;
}

export const sameList = (a: string[], b: string[]) => String(a) === String(b);

export interface Assignment {
  texts: string[];
  /** Empty: they follow the texts. */
  pictures: string[];
}

/** The entries the pictures really come from. */
export const picturesOf = ({ texts, pictures }: Assignment) => (pictures.length ? pictures : texts.filter(hasPictures));

/**
 * The lists to send. Newly marked entries are added at the end of both, unmarked ones leave both,
 * and the entry chosen for the text leads the texts. So choosing another text leaves the pictures alone.
 */
export function assignmentFor(current: Assignment, marked: string[], text: string | null): Assignment {
  const isMarked = (source: string) => marked.includes(source);
  const known = new Set([...current.texts, ...current.pictures]);
  const added = marked.filter((source) => !known.has(source));

  let texts = [...current.texts.filter(isMarked), ...added];
  const pictures = [...picturesOf(current).filter(isMarked), ...added.filter(hasPictures)];
  if (text && isMarked(text)) texts = [text, ...texts.filter((source) => source !== text)];
  if (!texts.length) texts = [...marked];

  return { texts, pictures: sameList(pictures, texts.filter(hasPictures)) ? [] : pictures };
}

/** The entries that are marked when the page opens. */
export function initialEntries(match: {
  state: string | null;
  current: Candidate | null;
  texts: Candidate[];
  pictures: Candidate[];
  candidates: Candidate[];
}) {
  const unique = (entries: Candidate[]) => [...new Map(entries.map((c) => [c.source, c])).values()];
  const assigned = unique([...match.texts, ...match.pictures]);
  if (match.state !== "unsure") return assigned;
  // The guess is only the best of one shop, so those that fit at the others are marked as well.
  const guesses = [...assigned, ...(match.current ? [match.current] : []), ...match.candidates.filter((c) => c.fits)];
  return unique(guesses).slice(0, maxEntries);
}

/** Where the matching page was opened from, so that the page before can take up again. */
export const matchVisit = ref<{
  id: string;
  /** Set once something was saved. */
  savedTitle?: string;
  /** For the list of games without entry: the games to go on with, the nearest first. */
  next?: string[];
} | null>(null);
