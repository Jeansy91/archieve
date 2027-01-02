import { convertFileSrc, invoke, isTauri } from "@tauri-apps/api/core";

/** True in the desktop client, false in a browser. Both show the same pages. */
export const inClient = isTauri();

interface Answer {
  status: number;
  isJson: boolean;
  text: string;
}

/** The update of an installed game, while it loads or after it failed. */
export interface GameUpdate {
  version: string | null;
  status: "waiting" | "loading" | "unpacking" | "applying" | "failed";
  /** Bytes, while loading or unpacking. */
  done: number;
  total: number;
  error: string | null;
  /** Files are exchanged halfway: it can neither be started nor discarded, only resumed. */
  begun: boolean;
}

/** The move of an installed game to another games folder, while it is due or after it failed. */
export interface GameMove {
  /** The games folder it goes to. */
  to: string;
  status: "waiting" | "moving" | "failed";
  /** Bytes, while moving. */
  done: number;
  total: number;
  error: string | null;
}

/** A named way to start an installed game. */
export interface InstalledEntry {
  name: string | null;
  path: string;
  arguments: string | null;
}

/** A game on this computer, or one on its way there. */
export interface InstalledGame {
  id: string;
  title: string;
  version: string | null;
  status: "ready" | "running" | "waiting" | "loading" | "unpacking" | "failed";
  /** Bytes, while loading or unpacking. */
  done: number;
  total: number;
  error: string | null;
  /** What starts it. Null if the user has to choose. */
  program: string | null;
  /** The ways to start it that the server knows, the default first. */
  entries: InstalledEntry[];
  /** Changes with the picture. Null if there is none. */
  picture: number | null;
  update: GameUpdate | null;
  moving: GameMove | null;
  /** The folder with files of the user which the last update set aside. */
  aside: string | null;
  /** The games folder it lies in. */
  folder: string;
  /** In milliseconds. Null if unknown. */
  lastPlayed: number | null;
}

/** A folder for games, at most one per drive. */
export interface GamesFolder {
  path: string;
  /** How many games are in it. */
  games: number;
}

export interface Overview {
  /** Where new games go, unless another folder is chosen. */
  folder: string | null;
  /** All folders, including that one. */
  folders: GamesFolder[];
  games: InstalledGame[];
  /** Downloads wait because a game runs. */
  paused: boolean;
}

export interface Downloads {
  /** Bytes per second, null for unlimited. */
  limit: number | null;
  pauseWhilePlaying: boolean;
}

/** A drive without a games folder. */
export interface Drive {
  root: string;
  name: string | null;
  /** The folder suggested on it. */
  folder: string;
  /** In bytes, like `total`. */
  free: number;
  total: number;
}

/** The drive, or share, that a folder is on. */
export interface DriveSpace {
  root: string;
  name: string | null;
  /** In bytes, like `total`. */
  free: number;
  total: number;
}

/** Whether this PC accepts installations from the web. */
export interface Remote {
  enabled: boolean;
  /** German, shown as it is. */
  problem: string | null;
}

/** The version of the client, and how updating it is going. */
export interface Renewal {
  version: string;
  /** Null for a client that was built by oneself. */
  build: number | null;
  /** "unknown" as long as no server has said whether there is something newer. */
  state: "off" | "unknown" | "current" | "loading" | "ready" | "failed";
  /** The version that is ready to be installed. */
  next: string | null;
  nextBuild: number | null;
  /** German, shown as it is. */
  problem: string | null;
}

/** Where a game has shortcuts. "menu" is the start menu, or the application menu. */
export interface Places {
  desktop: boolean;
  menu: boolean;
}

/** A shortcut was clicked and the game could not be started. */
export interface StartProblem {
  id: string;
  /** Null if the game is not installed. */
  title: string | null;
  /** German, shown as it is. */
  text: string;
}

/** What only the desktop client can do. */
export const client = {
  server: () => invoke<string | null>("server"),
  /** Fails with a text for the user. */
  connect: (address: string) => invoke<void>("connect", { address }),
  /** The bytes from `begin` up to, but not including, `end`. */
  part: (path: string, begin: number, end: number) => invoke<ArrayBuffer>("part", { path, begin, end }),
  /** Saves a file of the server in the folder for downloads. Returns where, or fails with a text for the user. */
  download: (path: string, name: string) => invoke<string>("download", { path, name }),
  disconnect: () => invoke<void>("disconnect"),
  /** Null if the server cannot be reached. */
  request: (method: string, path: string, body?: unknown) =>
    invoke<Answer | null>("request", { method, path, body: body ?? null }),
  games: () => invoke<Overview>("games"),
  downloads: () => invoke<Downloads>("downloads"),
  /** Fails with a text for the user. */
  setDownloads: (settings: Downloads) => invoke<void>("set_downloads", { settings }),
  /** The event "renewal" tells when this changes. */
  renewal: () => invoke<Renewal>("renewal"),
  /** Installs the new version and restarts. Fails with a text for the user. */
  renew: () => invoke<void>("renew"),
  /** So that no restart cuts off music or a video. */
  setPlaying: (playing: boolean) => invoke<void>("set_playing", { playing }),
  /** The event "remote" tells when this changes. */
  remote: () => invoke<Remote>("remote"),
  /** Fails with a text for the user. */
  setRemote: (enabled: boolean) => invoke<void>("set_remote", { enabled }),
  /** Whether Archieve starts with the computer. The event "autostart" tells when this changes. */
  autostart: () => invoke<boolean>("autostart"),
  /** Fails with a text for the user. */
  setAutostart: (enabled: boolean) => invoke<void>("set_autostart", { enabled }),
  /** Can take some seconds. */
  freeDrives: () => invoke<Drive[]>("free_drives"),
  /** Fails with a text for the user. */
  addGamesFolder: (folder: string) => invoke<void>("add_games_folder", { folder }),
  /**
   * Opens a dialog at `start`. Saves nothing. Null if the user cancelled, or fails with a text for the user, as for a
   * folder on another drive.
   */
  pickFolder: (start: string) => invoke<string | null>("pick_folder", { start }),
  /** Opens a dialog and puts the chosen folder, on the same drive, in place of this one. Otherwise like `pickFolder`. */
  changeGamesFolder: (folder: string) => invoke<string | null>("change_games_folder", { folder }),
  /** Fails with a text for the user. */
  setDefaultFolder: (folder: string) => invoke<void>("set_default_folder", { folder }),
  /** Never touches files. Fails with a text for the user. */
  removeGamesFolder: (folder: string) => invoke<void>("remove_games_folder", { folder }),
  /** Free bytes, null if the drive cannot be reached. Can take a while for network drives. */
  folderSpace: (folder: string) => invoke<number | null>("folder_space", { folder }),
  /** Null if the folder cannot be reached. Can take a while for network drives. */
  driveOf: (folder: string) => invoke<DriveSpace | null>("drive_of", { folder }),
  /** Bytes on the drive, null if they cannot be read. Can take seconds for a big game. */
  gameSize: (id: string) => invoke<number | null>("game_size", { id }),
  /**
   * Returns at once. A version of null means the newest, a folder of null the default. Shortcuts of null keep what an
   * earlier attempt wanted.
   */
  install: (id: string, title: string, version: string | null, folder: string | null, shortcuts: Places | null) =>
    invoke<void>("install", { id, title, version, folder, shortcuts }),
  /** Returns at once. The client asks the server again what to load. Also resumes a failed update. */
  update: (id: string, version: string | null) => invoke<void>("update", { id, version }),
  /** Also cancels a running update and discards a failed one. */
  cancelInstall: (id: string) => invoke<void>("cancel_install", { id }),
  uninstall: (id: string) => invoke<void>("uninstall", { id }),
  /** Returns at once, games are moved one after the other. Fails with a text for the user. */
  moveGame: (id: string, folder: string) => invoke<void>("move_game", { id, folder }),
  /** Also dismisses a failed move. */
  cancelMove: (id: string) => invoke<void>("cancel_move", { id }),
  /** The files that could start the game, best guess first. */
  programsOf: (id: string) => invoke<string[]>("programs_of", { id }),
  chooseProgram: (id: string, program: string) => invoke<void>("choose_program", { id, program }),
  /** Without an entry the default starts. */
  start: (id: string, entry?: Pick<InstalledEntry, "path" | "arguments">) =>
    invoke<void>("start", { id, entry: entry ? { path: entry.path, arguments: entry.arguments } : null }),
  /** Asks the server for the ways to start an installed game. */
  refreshStarts: (id: string) => invoke<void>("refresh_starts", { id }),
  shortcutsOf: (id: string) => invoke<Places>("shortcuts_of", { id }),
  /** Fails with a text for the user. */
  setShortcuts: (id: string, places: Places) => invoke<void>("set_shortcuts", { id, places }),
  /** Returns each problem once. The event "start-problem" tells that there is a new one. */
  startProblem: () => invoke<StartProblem | null>("start_problem"),
};

// Windows spells the address of the client's own protocol differently.
const files = inClient ? convertFileSrc("", "archieve").replace(/\/$/, "") : "";

/** The address under which the window can load a picture or another file of the server. */
export const fileAddress = (path: string) => files + path;
