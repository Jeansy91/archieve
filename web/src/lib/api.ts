import { client, inClient, fileAddress } from "./client";

/** Of a description. */
export type Language = "de" | "en";

export const languageNames: Record<Language, string> = { de: "Deutsch", en: "Englisch" };

export interface User {
  id: string;
  name: string;
  isAdmin: boolean;
  createdAt: string;
  /** The language this account reads descriptions in. */
  descriptionLanguage: Language;
  /** Signing in also asks for a code. */
  twoFactor: boolean;
}

export interface TwoFactorStatus {
  enabled: boolean;
  recoveryCodesLeft: number;
}

/** For an authenticator app. Nothing is stored until it is confirmed with a code. */
export interface TwoFactorSecret {
  secret: string;
  uri: string;
}

/** Shown once, each works once. */
export interface RecoveryCodes {
  recoveryCodes: string[];
}

export interface Passkey {
  id: string;
  name: string;
  /** The page it works on, like location.origin: scheme, host name and port. */
  origin: string;
  createdAt: string;
  lastUsedAt: string | null;
}

/** What the browser is asked with. The token goes back with its answer. */
export interface Ceremony<T> {
  token: string;
  options: T;
}

export interface Status {
  setupRequired: boolean;
  user: User | null;
}

export interface Invite {
  id: string;
  createdAt: string;
  expiresAt: string;
}

export interface NewInvite {
  id: string;
  token: string;
  expiresAt: string;
}

export interface Game {
  id: string;
  title: string;
  /** For example "Gold Edition". */
  edition: string | null;
  genre: string | null;
  year: number | null;
  /** In bytes. */
  size: number;
  addedAt: string;
  /** Address of the cover, if there is one. */
  cover: string | null;
  /** Address of the large picture, if there is one. */
  picture: string | null;
}

export interface Library {
  games: Game[];
  /** More covers are on their way. */
  coversLoading: boolean;
  coverProblem: string | null;
}

export type System = "windows" | "linux" | "mac";

/** A named way to start a game. The first one of its system is the default. */
export interface StartEntry {
  system: System;
  /** Null: the file name stands for it. */
  name: string | null;
  /** Relative to the installed game, with "/". */
  path: string;
  arguments: string | null;
}

/** The programs in the newest version of a game. */
export interface StartCandidates {
  /** Likely ones first, helpers like setup and uninstaller last. */
  files: { path: string; isHelper: boolean }[];
  /** False if an archive could not be looked into. */
  isComplete: boolean;
}

/** Everything a game's own page shows. */
export interface GamePage extends Omit<Game, "picture"> {
  /** Markdown, in the user's language, or in the other one if that is missing. */
  description: string | null;
  /** An admin wrote it. */
  hasOwnDescription: boolean;
  /** Of `description`. */
  descriptionLanguage: Language | null;
  /** The model that wrote the found texts, or null. */
  descriptionBy: string | null;
  /** Separated by spaces, for example "steam:400 gog:9". */
  descriptionSources: string | null;
  descriptions: Record<Language, { text: string | null; isOwn: boolean }>;
  developer: string | null;
  /** Addresses. The first one is the large picture. */
  pictures: string[];
  /** All systems, each in its order. */
  startEntries: StartEntry[];
  /** The lettering of the game, or null. */
  logo: string | null;
  /** Its files come from GOG. */
  isGog: boolean;
  /** In the library: assigned, and it has a start file. */
  isReady: boolean;
  /** Only for admins. */
  folder: string | null;
  /** Nobody has looked up the details yet. */
  detailsPending: boolean;
  /** The entry online that the game belongs to. */
  match: {
    /** All entries for the texts, the leading one first. */
    texts: MatchLink[];
    /** The entries chosen for the pictures, empty if they follow the texts. */
    pictures: MatchLink[];
    /** For example "steam:400". */
    source: string | null;
    state: MatchState;
    /** Of the entry's page. */
    address: string | null;
    name: string | null;
  };
}

export interface MatchLink {
  source: string;
  /** Of the entry's page. */
  address: string | null;
  name: string | null;
}

/** Null: not looked up yet. "unsure": a guess, or nothing found. "none": an admin said that there is no entry. */
export type MatchState = "sure" | "unsure" | "manual" | "none" | null;

/** What is still missing until a game is in the library, or "ready". */
export type ManageState =
  | "pending"
  | "match"
  | "checking"
  | "clear"
  | "choose"
  | "gog"
  | "unsupported"
  | "hidden"
  | "ready";

export interface ManagedGame {
  id: string;
  title: string;
  edition: string | null;
  year: number | null;
  cover: string | null;
  folder: string;
  state: ManageState;
  /** State "match": name of the guessed entry. */
  suggestion: string | null;
  suggestionSource: string | null;
  suggestionAddress: string | null;
  /** The newest offered package of `system`. */
  package: string | null;
  /** The system that the start file is about. */
  system: System | null;
  /** "ready": the default one. "clear": the guess. Otherwise null. */
  startFile: string | null;
  /** State "choose": why there is no guess. */
  startProblem: "several" | "none" | "unreadable" | null;
}

export interface ManageGames {
  games: ManagedGame[];
  /** The games folders as the server sees them. */
  folders: string[];
  /** Null if the folders were not read since the server started. */
  lastScan: string | null;
  problem: string | null;
  coverProblem: string | null;
}

/** A start file to save for a game that has none for this system. */
export interface Release {
  id: string;
  system: System;
  path: string;
}

export interface Candidate {
  source: string;
  shop: "Steam" | "GOG" | "IGDB";
  title: string;
  year: number | null;
  picture: string | null;
  address: string;
  /** Title and year prove that it is this game. */
  fits: boolean;
}

export interface Candidates {
  candidates: Candidate[];
  /** A website did not answer, so the list may be incomplete. */
  problem: string | null;
}

export interface GameMatch extends Candidates {
  /** See MatchItem. */
  folder: string;
  source: string | null;
  state: MatchState;
  current: Candidate | null;
  /** All assigned entries for the texts, the leading one first. */
  texts: Candidate[];
  /** The entries chosen for the pictures, empty if they follow the texts. */
  pictures: Candidate[];
  searchTerm: string;
  /** The game has a description of its own, which stays whatever is matched. */
  ownText: boolean;
  /** Always all four: cover, banner, logo, screenshots. */
  pictureKinds: PictureState[];
}

export type PictureKind = "cover" | "banner" | "logo" | "screenshots";

export interface PictureState {
  kind: PictureKind;
  /** "own": the user's picture stays. "unknown": nobody knows whose the files are. */
  state: "free" | "unknown" | "own";
  /** Ids chosen by hand, in their order. Empty: Archieve chooses. */
  picked: string[];
  /** Addresses of what the game has now. */
  current: string[];
}

export interface MatchChange {
  source: string | null;
  /** "entries": other entries or another text. "pictures": only pictures were chosen. */
  mode: "entries" | "pictures" | "none" | "auto";
  replacePictures: boolean;
  /** Texts and pictures apart, each in its order. No pictures: they follow the texts. */
  texts?: string[];
  pictures?: string[];
  /** Missing kind: unchanged. Empty: Archieve chooses again. */
  picks?: Partial<Record<PictureKind, string[]>>;
  /** Kinds in state "unknown" whose files may be replaced. */
  replace?: PictureKind[];
}

/** What an entry would bring. Texts are Markdown. */
export interface MatchPreview {
  de: string | null;
  en: string | null;
  pictures: { id: string; kind: PictureKind; shop: "Steam" | "GOG" | "IGDB" | "SteamGridDB"; title: string; preview: string }[];
  /** A website did not answer. */
  problem: string | null;
}

export type AiProvider = "claude" | "openai" | "gemini" | "other";

/** How far a requested new text is. */
export interface WritingStatus {
  state: "idle" | "writing" | "paused" | "failed";
  /** German, shown as it is. */
  problem: string | null;
  pausedUntil: string | null;
}

export interface AiSettings {
  /** Null if no AI writes. */
  provider: AiProvider | null;
  model: string | null;
  /** Only for "other". */
  address: string | null;
  hasKey: boolean;
  /** Games with a written description, and those that still wait for one. */
  written: number;
  waiting: number;
  pausedUntil: string | null;
  /** German, shown as it is. */
  problem: string | null;
  /** Games the AI leaves alone, because their entry is not sure. */
  unsureCount: number;
}

export interface AiChange {
  provider: AiProvider | null;
  address: string | null;
  model: string;
  /** Null keeps the stored one, as long as provider and address stay the same. */
  key: string | null;
}

export interface IgdbSettings {
  /** Null if IGDB is not used. */
  clientId: string | null;
  hasSecret: boolean;
  /** German, shown as it is. */
  problem: string | null;
}

export interface GameVersion {
  /** Null if the name of the file does not tell. */
  version: string | null;
  system: System;
  /** The newest offered one of its system. */
  isNewest: boolean;
  /** No admin has hidden it. */
  isOffered: boolean;
  /** In bytes. */
  size: number;
  /** Names of the files, the complete one first, then updates. "" for files directly in the game's folder. */
  packages: string[];
  /** Names this version had before it was renamed. Older servers do not send it. */
  formerly?: string[];
}

export interface GameVersions {
  /** Newest first. Empty if the game cannot be installed yet. */
  versions: GameVersion[];
  isSortedByHand: boolean;
}

export interface ExtraFile {
  /** Relative to the game's folder. */
  path: string;
  name: string;
  /** The folders below the kind, for example an album. */
  group: string;
  /** Null if it can only be downloaded. */
  view: "image" | "pdf" | "audio" | "video" | null;
  size: number;
  version: string;
}

/** What a music file says about itself. */
export interface Song {
  path: string;
  title: string | null;
  artist: string | null;
  album: string | null;
  disc: number | null;
  number: number | null;
  /** 0 if unknown. */
  seconds: number;
  hasPicture: boolean;
}

/** Soundtracks, manuals and the like. */
export interface GameExtra {
  kind: string;
  files: ExtraFile[];
}

export interface ScanResult {
  added: number;
  missing: number;
  total: number;
}

export type WishState = "open" | "accepted" | "declined" | "done";

export type WishShop = "Steam" | "GOG";

export interface WishGame {
  id: string;
  title: string;
  /** False for a game that is not in the library yet. */
  isReady?: boolean;
}

/** A game at a shop that can be wished for. */
export interface WishHit {
  source: string;
  shop: WishShop;
  title: string;
  year: number | null;
  picture: string | null;
  address: string;
  inLibrary: "yes" | "maybe" | null;
  game: WishGame | null;
  wish: Pick<Wish, "id" | "state" | "count" | "isMine" | "reason"> | null;
}

export interface WishSearch {
  hits: WishHit[];
  /** A shop did not answer, so the list may be incomplete. */
  problem: string | null;
}

export interface WishPrice {
  /** Null: the shop names no price. 0: free. */
  cents: number | null;
  currency: string | null;
  checkedAt: string;
}

export interface Wish {
  id: string;
  /** For example "steam:400". */
  source: string;
  title: string;
  year: number | null;
  shop: WishShop;
  /** Of the shop's page. */
  address: string;
  cover: string;
  state: WishState;
  /** Why it was declined. */
  reason: string | null;
  createdAt: string;
  /** Users who wish for it. */
  count: number;
  isMine: boolean;
  /** A decision I have not seen yet. */
  isNew: boolean;
  /** Set if it is done and the game is still there. */
  game: WishGame | null;
  /** The rest is only for admins. */
  users: string[] | null;
  /** Null: the shop never answered. */
  price: WishPrice | null;
  /** A game that may be the wished one. */
  suggestion: (WishGame & { year: number | null; isWaiting: boolean }) | null;
}

export interface WishNews {
  /** Own wishes with an unseen decision. */
  news: number;
  /** For admins: wishes that need a decision. */
  waiting: number;
}

/** Of the Windows client, as the server offers it. */
export interface ClientInstaller {
  name: string;
  /** In bytes. */
  size: number;
}

export interface DeviceFolder {
  path: string;
  /** In bytes, null if the PC could not tell. */
  free: number | null;
  isDefault: boolean;
}

/** A PC of the user that accepts installations from the web. */
export interface Device {
  id: string;
  name: string;
  system: System;
  isOnline: boolean;
  lastSeenAt: string;
  folders: DeviceFolder[];
  /** Ids of the games installed there. */
  games: string[];
}

export type InstallState = "waiting" | "loading" | "unpacking" | "failed" | "done";

/** An order to install a game on one of the user's PCs. */
export interface Install {
  id: string;
  device: Pick<Device, "id" | "name" | "isOnline">;
  game: Pick<Game, "id" | "title" | "cover" | "picture">;
  folder: string | null;
  state: InstallState;
  /** Bytes, while loading or unpacking. */
  done: number;
  total: number;
  error: string | null;
  createdAt: string;
}

export type VersionFormat = "any" | "7z" | "zip" | "folder";

/** How versions should be stored. */
export interface StorageRules {
  format: VersionFormat;
  incremental: boolean;
  /** Percent an update has to save at least. */
  minSaving: 10 | 30 | 50;
  /** Null: folder names are not checked. */
  folderPattern: string | null;
}

/** Something that does not follow the rules, or a note. */
export interface StorageFinding {
  gameId: string;
  title: string;
  kind: "folder" | "name" | "update" | "format" | "note";
  reason:
    | "pattern"
    | "taken"
    | "schema"
    | "unclear"
    | "convertible"
    | "format"
    | "baseMissing"
    | "smallSaving"
    | "redundant"
    | "notPossible"
    | "unreadable";
  system: System | null;
  /** Name of the folder or archive now, "" for files directly in the game's folder. */
  current: string;
  /** What it should be called. "baseMissing": the missing version. */
  target: string | null;
  /** In bytes, targetSize is an estimate. */
  size: number | null;
  targetSize: number | null;
  /** Files, only for "update". */
  changed: number | null;
  deleted: number | null;
  /** In percent. */
  saving: number | null;
  /** The server can convert it now. Left out when false. */
  canConvert?: boolean;
}

export interface StorageReport {
  rules: StorageRules;
  isChecking: boolean;
  checkedAt: string | null;
  /** By kind, then title. */
  findings: StorageFinding[];
  packing: PackSettings;
  /** Bytes this server may use at most, null if unknown. */
  memory: number | null;
  /** False if 7-Zip is missing on the server. */
  canPack: boolean;
  originals: { count: number; size: number };
  /** Newest last. */
  jobs: StorageJob[];
}

/** How 7z archives are packed. */
export interface PackSettings {
  level: 1 | 3 | 5 | 7 | 9;
  dictionaryMb: number;
  wordSize: number;
  solid: boolean;
  threads: number;
}

export interface ConvertItem {
  gameId: string;
  current: string;
  target: string;
}

/** A version that is turned into an update or into another format in the background. */
export interface StorageJob extends ConvertItem {
  id: string;
  title: string;
  kind: "convert" | "format";
  state: "waiting" | "running" | "done" | "failed" | "cancelled";
  step: "compare" | "extract" | "pack" | "verify" | "downloads" | null;
  /** From 0 to 1. */
  progress: number | null;
  size: number;
  newSize: number | null;
  /** Why it failed. */
  message: string | null;
}

/** A version that was replaced by converting it and is still there. */
export interface StorageOriginal {
  gameId: string;
  title: string;
  name: string;
  size: number;
  movedAt: string;
  replacedBy: string | null;
  canRestore: boolean;
}

export interface OriginalItem {
  gameId: string;
  name: string;
}

/** Names that are changed together: a game's folder, or versions of it. */
export interface RenameItem {
  gameId: string;
  kind: "folder" | "name";
  names: { current: string; target: string }[];
}

export interface RenameResult {
  /** Null if nothing was renamed. */
  undoId: string | null;
  renamed: (RenameItem & { title: string })[];
  failed: { gameId: string; title: string; kind: RenameItem["kind"]; message: string }[];
  report: StorageReport;
}

/** An error whose message can be shown to the user. */
export class ApiError extends Error {
  constructor(
    message: string,
    readonly status: number,
    /** The password was right, but the code for the second step is missing, wrong or blocked. */
    readonly secondFactor = false,
  ) {
    super(message);
  }
}

/** The client's commands fail with a text for the user. */
export const told = <T>(call: Promise<T>) =>
  call.catch((e) => {
    throw new ApiError(String(e), 0);
  });

/** Null if the server cannot be reached. */
async function send(method: string, path: string, body?: unknown) {
  if (inClient) return client.request(method, path, body);
  try {
    const response = await fetch(path, {
      method,
      // The server only accepts writes that carry it: no other page can add it.
      headers: { "X-Archieve": "1", ...(body !== undefined && { "Content-Type": "application/json" }) },
      body: body === undefined ? null : JSON.stringify(body),
    });
    return {
      status: response.status,
      isJson: !!response.headers.get("Content-Type")?.includes("json"),
      text: await response.text(),
    };
  } catch {
    return null;
  }
}

async function request<T>(method: string, path: string, body?: unknown): Promise<T> {
  const response = await send(method, `/api${path}`, body);
  if (!response) throw new ApiError("Der Server ist nicht erreichbar.", 0);

  const data = response.isJson && response.text ? JSON.parse(response.text) : undefined;
  if (response.status < 200 || response.status > 299) {
    // Only 4xx texts come from us. Server errors carry technical English text.
    const known = response.status < 500 ? data?.detail : undefined;
    throw new ApiError(known ?? "Das hat nicht geklappt. Bitte versuche es noch einmal.", response.status, data?.secondFactor === true);
  }
  return data as T;
}

const pictureOrNull = (path: string | null) => path && fileAddress(path);

async function library(): Promise<Library> {
  const found = await request<Library>("GET", "/library");
  const games = found.games.map((g) => ({ ...g, cover: pictureOrNull(g.cover), picture: pictureOrNull(g.picture) }));
  return { ...found, games };
}

async function page(method: string, path: string, body?: unknown): Promise<GamePage> {
  const game = await request<GamePage>(method, path, body);
  return { ...game, cover: pictureOrNull(game.cover), logo: pictureOrNull(game.logo), pictures: game.pictures.map(fileAddress) };
}

const withPicture = (c: Candidate): Candidate => ({ ...c, picture: pictureOrNull(c.picture) });

const withPictures = <T extends Candidates>(found: T): T => ({ ...found, candidates: found.candidates.map(withPicture) });

async function gameMatch(id: string): Promise<GameMatch> {
  const found = withPictures(await request<GameMatch>("GET", `/games/${id}/match`));
  const pictureKinds = found.pictureKinds.map((k) => ({ ...k, current: k.current.map(fileAddress) }));
  return { ...found, texts: found.texts.map(withPicture), pictures: found.pictures.map(withPicture), pictureKinds };
}

async function matchPreview(id: string, source: string): Promise<MatchPreview> {
  const found = await request<MatchPreview>("GET", `/games/${id}/match/preview/${encodeURIComponent(source)}`);
  return { ...found, pictures: found.pictures.map((p) => ({ ...p, preview: fileAddress(p.preview) })) };
}

async function manageGames(): Promise<ManageGames> {
  const found = await request<ManageGames>("GET", "/manage/games");
  return { ...found, games: found.games.map((g) => ({ ...g, cover: pictureOrNull(g.cover) })) };
}

const withCover = (wish: Wish): Wish => ({ ...wish, cover: fileAddress(wish.cover) });

const wish = async (method: string, path: string, body: unknown) => withCover(await request<Wish>(method, path, body));

async function searchWishes(query: string): Promise<WishSearch> {
  const found = await request<WishSearch>("GET", `/wishes/search?query=${encodeURIComponent(query)}`);
  return { ...found, hits: found.hits.map((h) => ({ ...h, picture: pictureOrNull(h.picture) })) };
}

const withGamePictures = (install: Install): Install => ({
  ...install,
  game: { ...install.game, cover: pictureOrNull(install.game.cover), picture: pictureOrNull(install.game.picture) },
});

export const api = {
  devices: () => request<Device[]>("GET", "/devices"),
  /** Signs that PC out. */
  removeDevice: (id: string) => request<void>("DELETE", `/devices/${id}`),
  installs: async () => (await request<Install[]>("GET", "/installs")).map(withGamePictures),
  /** A folder of null means the default of that PC. */
  addInstall: (gameId: string, deviceId: string, folder: string | null) =>
    request<Install>("POST", "/installs", { gameId, deviceId, folder }),
  /** Only a failed one. */
  retryInstall: (id: string) => request<Install>("POST", `/installs/${id}/retry`),
  /** Cancels an active one or clears a finished one. */
  removeInstall: (id: string) => request<void>("DELETE", `/installs/${id}`),
  searchWishes,
  wishes: async () => (await request<Wish[]>("GET", "/wishes")).map(withCover),
  /** A new wish, or the user joins the one for the same game. */
  addWish: (source: string) => wish("POST", "/wishes", { source }),
  /** Takes the user's own wish back. */
  removeOwnWish: (id: string) => request<void>("DELETE", `/wishes/${id}/mine`),
  wishNews: () => request<WishNews>("GET", "/wishes/news"),
  seeWishes: () => request<void>("POST", "/wishes/seen"),
  /** A reason only goes with "declined", a game only with "done". */
  setWish: (id: string, change: { state: WishState; reason?: string; gameId?: string }) =>
    wish("PUT", `/wishes/${id}`, change),
  /** The game is not the wished one. */
  notWishedGame: (id: string, gameId: string) => wish("PUT", `/wishes/${id}/not-game`, { gameId }),
  /** For everybody. */
  deleteWish: (id: string) => request<void>("DELETE", `/wishes/${id}`),
  loadWishPrices: () => request<void>("POST", "/wishes/prices"),
  status: () => request<Status>("GET", "/status"),
  clientInstaller: () => request<{ installer: ClientInstaller | null }>("GET", "/client"),
  setup: (token: string, name: string, password: string) =>
    request<User>("POST", "/setup", { token, name, password }),
  login: (name: string, password: string, code?: string) => request<User>("POST", "/login", { name, password, code }),
  register: (token: string, name: string, password: string) =>
    request<User>("POST", "/register", { token, name, password }),
  logout: () => request<void>("POST", "/logout"),
  changePassword: (current: string, next: string) =>
    request<void>("PUT", "/account/password", { current, new: next }),
  twoFactor: () => request<TwoFactorStatus>("GET", "/account/two-factor"),
  twoFactorSecret: () => request<TwoFactorSecret>("POST", "/account/two-factor/secret"),
  enableTwoFactor: (password: string, secret: string, code: string) =>
    request<RecoveryCodes>("PUT", "/account/two-factor", { password, secret, code }),
  newRecoveryCodes: (password: string, code: string) =>
    request<RecoveryCodes>("POST", "/account/two-factor/recovery-codes", { password, code }),
  disableTwoFactor: (password: string, code: string) =>
    request<void>("POST", "/account/two-factor/disable", { password, code }),
  passkeys: () => request<Passkey[]>("GET", "/account/passkeys"),
  passkeyOptions: (password: string, code?: string) =>
    request<Ceremony<PublicKeyCredentialCreationOptionsJSON>>("POST", "/account/passkeys/options", { password, code }),
  addPasskey: (token: string, name: string, credential: object) =>
    request<Passkey>("POST", "/account/passkeys", { token, name, credential }),
  deletePasskey: (id: string) => request<void>("DELETE", `/account/passkeys/${id}`),
  passkeyLoginOptions: () => request<Ceremony<PublicKeyCredentialRequestOptionsJSON>>("POST", "/login/passkey/options"),
  passkeyLogin: (token: string, credential: object) => request<User>("POST", "/login/passkey", { token, credential }),
  library,
  game: (id: string) => page("GET", `/games/${id}`),
  /** With `all`, admins also get the hidden ones. */
  versions: (id: string, all = false) => request<GameVersions>("GET", `/games/${id}/versions${all ? "?all=true" : ""}`),
  /** Null lets the server sort again. */
  sortVersions: (id: string, versions: string[] | null) =>
    request<GameVersions>("PUT", `/games/${id}/versions/order`, { versions }),
  /** Replaces the list of versions that nobody is offered. */
  hideVersions: (id: string, hidden: { system: System; version: string | null }[]) =>
    request<GameVersions>("PUT", `/games/${id}/versions/hidden`, { hidden }),
  manageGames,
  storage: () => request<StorageReport>("GET", "/manage/storage"),
  setStorageRules: (rules: StorageRules) => request<StorageReport>("PUT", "/manage/storage/rules", rules),
  /** Starts a check in the background, unless one runs already. */
  checkStorage: () => request<StorageReport>("POST", "/manage/storage/check"),
  /** Takes up to 200 items. */
  renameStorage: (items: RenameItem[]) => request<RenameResult>("POST", "/manage/storage/rename", { items }),
  undoRename: (undoId: string) => request<RenameResult>("POST", `/manage/storage/rename/${encodeURIComponent(undoId)}/undo`),
  setPacking: (packing: PackSettings) => request<StorageReport>("PUT", "/manage/storage/packing", packing),
  /** Takes up to 1000 items. */
  convertStorage: (items: ConvertItem[]) => request<StorageReport>("POST", "/manage/storage/convert", { items }),
  cancelStorageJob: (id: string) => request<StorageReport>("POST", `/manage/storage/jobs/${encodeURIComponent(id)}/cancel`),
  clearStorageJobs: () => request<StorageReport>("POST", "/manage/storage/jobs/clear"),
  originals: () => request<StorageOriginal[]>("GET", "/manage/storage/originals"),
  restoreOriginal: ({ gameId, name }: OriginalItem) =>
    request<StorageOriginal[]>("POST", "/manage/storage/originals/restore", { gameId, name }),
  /** Takes up to 1000 items. */
  deleteOriginals: (items: OriginalItem[]) =>
    request<{ failed: (OriginalItem & { message: string })[]; originals: StorageOriginal[] }>(
      "POST",
      "/manage/storage/originals/delete",
      { items },
    ),
  release: (games: Release[]) => request<{ changed: string[] }>("POST", "/manage/releases", { games }),
  undoRelease: (games: Release[]) => request<{ changed: string[] }>("POST", "/manage/releases/undo", { games }),
  startCandidates: (id: string, system: System) =>
    request<StartCandidates>("GET", `/games/${id}/start-files/${system}/candidates`),
  /** Replaces the list of one system. Empty removes it. */
  setStartEntries: (id: string, system: System, entries: Omit<StartEntry, "system">[]) =>
    page("PUT", `/games/${id}/start-files/${system}`, { entries }),
  extras: (id: string) => request<GameExtra[]>("GET", `/games/${id}/extras`),
  songs: (id: string) => request<Song[]>("GET", `/games/${id}/extras/songs`),
  loadDetails: (id: string) => page("POST", `/games/${id}/details`),
  match: gameMatch,
  matchPreview,
  searchMatch: async (id: string, query: string) =>
    withPictures(await request<Candidates>("GET", `/games/${id}/match/search?query=${encodeURIComponent(query)}`)),
  /** Takes a while: details, pictures and texts are loaded again. */
  setMatch: (id: string, change: MatchChange) => page("PUT", `/games/${id}/match`, change),
  setEdition: (id: string, edition: string) => page("PUT", `/games/${id}/edition`, { edition }),
  /** Empty brings back the description that was found online. */
  setDescription: (id: string, description: string, language: Language) =>
    page("PUT", `/games/${id}/description`, { description, language }),
  /** The new text is written in the background. */
  rewriteDescription: (id: string) => request<void>("POST", `/games/${id}/description/rewrite`),
  rewriteStatus: (id: string) => request<WritingStatus>("GET", `/games/${id}/description/rewrite`),
  setDescriptionLanguage: (language: Language) =>
    request<void>("PUT", "/account/description-language", { language }),
  ai: () => request<AiSettings>("GET", "/ai"),
  /** May answer without content. */
  setAi: (change: AiChange) => request<AiSettings | undefined>("PUT", "/ai", change),
  aiModels: (provider: AiProvider, address: string | null, key: string | null) =>
    request<string[]>("POST", "/ai/models", { provider, address, key }),
  igdb: () => request<IgdbSettings>("GET", "/igdb"),
  /** Tries the access first. A client ID of null turns IGDB off, a secret of null keeps the stored one. */
  setIgdb: (clientId: string | null, clientSecret: string | null) =>
    request<IgdbSettings>("PUT", "/igdb", { clientId, clientSecret }),
  scanLibrary: () => request<ScanResult>("POST", "/library/scan"),
  users: () => request<User[]>("GET", "/users"),
  setAdmin: (id: string, isAdmin: boolean) => request<void>("PUT", `/users/${id}/role`, { isAdmin }),
  deleteUser: (id: string) => request<void>("DELETE", `/users/${id}`),
  resetTwoFactor: (id: string) => request<void>("DELETE", `/users/${id}/two-factor`),
  invites: () => request<Invite[]>("GET", "/invites"),
  createInvite: () => request<NewInvite>("POST", "/invites"),
  deleteInvite: (id: string) => request<void>("DELETE", `/invites/${id}`),
};

const extraPath = (id: string, file: ExtraFile, part = "") =>
  `/api/games/${id}/extra${part}?path=${encodeURIComponent(file.path)}&v=${file.version}`;

/** Addresses of an extra. */
export const extraAddress = (id: string, file: ExtraFile) => fileAddress(extraPath(id, file));
export const previewAddress = (id: string, file: ExtraFile, large = false) =>
  fileAddress(extraPath(id, file, "/preview") + (large ? "&large=true" : ""));

/** The bytes from `begin` up to, but not including, `end`. */
export async function extraPart(id: string, file: ExtraFile, begin: number, end: number): Promise<ArrayBuffer> {
  const path = extraPath(id, file);
  if (inClient) return client.part(path, begin, end);
  const response = await fetch(path, { headers: { Range: `bytes=${begin}-${end - 1}` } });
  if (response.status !== 206) throw new Error(`HTTP ${response.status}`);
  return response.arrayBuffer();
}

/** Saves something the server offers. Returns where the client put it. A browser shows that itself. */
async function download(path: string, name: string): Promise<string | null> {
  if (inClient) return told(client.download(path, name));
  const link = document.createElement("a");
  link.href = path;
  link.download = name;
  link.click();
  return null;
}

export const downloadExtra = (id: string, file: ExtraFile) => download(`${extraPath(id, file)}&download=true`, file.name);

/** All files of a group as a ZIP file. */
export const downloadGroup = (id: string, kind: string, group: string, name: string) =>
  download(`/api/games/${id}/extras/archive?kind=${kind}&group=${encodeURIComponent(group)}`, `${name}.zip`);
