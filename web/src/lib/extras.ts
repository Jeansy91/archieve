import type { ExtraFile, GameExtra, Song } from "./api";
import { collator } from "./games";

export const kindNames: Record<string, string> = {
  soundtrack: "Soundtrack",
  manual: "Handbuch",
  guide: "Lösungsbuch",
  artbook: "Artbook",
  artwork: "Artwork",
  wallpaper: "Wallpaper",
  avatar: "Avatare",
  poster: "Poster",
  map: "Karten",
  comic: "Comic",
  book: "Buch",
  video: "Videos",
  other: "Sonstiges",
};

export const nameOf = (file: ExtraFile) => file.name.replace(/\.[^.]+$/, "");

/** In the order of their names, so that "2" comes before "10". */
export const sortExtras = (extras: GameExtra[]) =>
  extras.map(({ kind, files }) => ({
    kind,
    files: files.sort((a, b) => collator.compare(a.group, b.group) || collator.compare(a.name, b.name)),
  }));

/** The picture to put first: one that was made to be looked at. */
export function bestPicture(extras: GameExtra[]): ExtraFile | undefined {
  for (const kind of ["wallpaper", "artwork", "artbook", "poster"]) {
    const found = extras.find((e) => e.kind === kind)?.files.filter((f) => f.view === "image");
    // Not the first one, which the page shows large anyway.
    if (found?.length) return found.at(-1);
  }
}

export interface Track {
  file: ExtraFile;
  title: string;
  artist: string | null;
  seconds: number;
}

export interface Album {
  group: string;
  title: string;
  artist: string | null;
  seconds: number;
  tracks: Track[];
  /** A file that is or contains the cover. */
  cover: ExtraFile | undefined;
}

const common = (values: (string | null | undefined)[]) =>
  values[0] && values.every((v) => v === values[0]) ? values[0] : null;

/** One album for each folder with music. `songs` is empty as long as the tags are not known. */
export function albumsOf(files: ExtraFile[], songs: Map<string, Song>, game: string): Album[] {
  const pictures = files.filter((f) => f.view === "image");
  const groups = new Map<string, ExtraFile[]>();
  for (const file of files) if (file.view === "audio") groups.set(file.group, [...(groups.get(file.group) ?? []), file]);
  return [...groups].map(([group, music]) => {
    const tags = music.map((f) => songs.get(f.path));
    // Only if every song has a number. Otherwise the names say more.
    if (tags.every((t) => t?.number)) {
      const place = (f: ExtraFile) => (songs.get(f.path)!.disc ?? 1) * 1000 + songs.get(f.path)!.number!;
      music = [...music].sort((a, b) => place(a) - place(b));
    }
    const tracks = music.map((file) => {
      const tag = songs.get(file.path);
      return {
        file,
        // The list numbers the tracks itself.
        title: tag?.title ?? (nameOf(file).replace(/^\d{1,3}[\s._-]+(?=\S)/, "") || nameOf(file)),
        artist: tag?.artist ?? null,
        seconds: tag?.seconds ?? 0,
      };
    });
    const near = pictures.filter((p) => p.group === group);
    const isCover = (p: ExtraFile) => /cover|folder|front/i.test(p.name);
    return {
      group,
      title: group.replaceAll("/", ", ") || common(tags.map((t) => t?.album)) || game,
      artist: common(tracks.map((t) => t.artist)),
      seconds: tracks.every((t) => t.seconds) ? tracks.reduce((sum, t) => sum + t.seconds, 0) : 0,
      tracks,
      cover: near.find(isCover) ?? near[0] ?? music.find((f) => songs.get(f.path)?.hasPicture) ?? pictures.find(isCover),
    };
  });
}

/** "3:07", or "1:02:07" from an hour on. */
export function formatTime(seconds: number): string {
  const [h, m, s] = [Math.floor(seconds / 3600), Math.floor(seconds / 60) % 60, Math.floor(seconds) % 60];
  const two = (n: number) => String(n).padStart(2, "0");
  return h ? `${h}:${two(m)}:${two(s)}` : `${m}:${two(s)}`;
}
