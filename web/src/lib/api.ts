export interface User {
  id: string;
  name: string;
  isAdmin: boolean;
  createdAt: string;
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

/** Everything a game's own page shows. */
export interface GamePage extends Omit<Game, "picture"> {
  /** Markdown. */
  description: string | null;
  /** An admin wrote it. */
  hasOwnDescription: boolean;
  developer: string | null;
  /** Addresses. The first one is the large picture. */
  pictures: string[];
  /** It lies in the folder for games from GOG. */
  isGog: boolean;
  /** Nobody has looked up the details yet. */
  detailsPending: boolean;
}

export interface GameVersion {
  /** Null if the name of the file does not tell. */
  version: string | null;
  system: "windows" | "linux" | "mac";
  /** The newest one for its system. */
  isNewest: boolean;
}

export interface GameVersions {
  /** Newest first. Empty if the game cannot be installed yet. */
  versions: GameVersion[];
  isSortedByHand: boolean;
}

export interface ScanResult {
  added: number;
  missing: number;
  total: number;
}

/** An error whose message can be shown to the user. */
export class ApiError extends Error {
  constructor(
    message: string,
    readonly status: number,
  ) {
    super(message);
  }
}

async function request<T>(method: string, path: string, body?: unknown): Promise<T> {
  let response: Response;
  try {
    response = await fetch(`/api${path}`, {
      method,
      headers: body === undefined ? {} : { "Content-Type": "application/json" },
      body: body === undefined ? null : JSON.stringify(body),
    });
  } catch {
    throw new ApiError("Der Server ist nicht erreichbar.", 0);
  }

  const text = await response.text();
  const isJson = response.headers.get("Content-Type")?.includes("json");
  const data = isJson && text ? JSON.parse(text) : undefined;
  if (!response.ok) {
    // Only 4xx texts come from us. Server errors carry technical English text.
    const known = response.status < 500 ? data?.detail : undefined;
    throw new ApiError(known ?? "Das hat nicht geklappt. Bitte versuche es noch einmal.", response.status);
  }
  return data as T;
}

export const api = {
  status: () => request<Status>("GET", "/status"),
  setup: (name: string, password: string) => request<User>("POST", "/setup", { name, password }),
  login: (name: string, password: string) => request<User>("POST", "/login", { name, password }),
  register: (token: string, name: string, password: string) =>
    request<User>("POST", "/register", { token, name, password }),
  logout: () => request<void>("POST", "/logout"),
  changePassword: (current: string, next: string) =>
    request<void>("PUT", "/account/password", { current, new: next }),
  library: () => request<Library>("GET", "/library"),
  game: (id: string) => request<GamePage>("GET", `/games/${id}`),
  versions: (id: string) => request<GameVersions>("GET", `/games/${id}/versions`),
  /** Null lets the server sort again. */
  sortVersions: (id: string, versions: string[] | null) =>
    request<GameVersions>("PUT", `/games/${id}/versions/order`, { versions }),
  loadDetails: (id: string) => request<GamePage>("POST", `/games/${id}/details`),
  setEdition: (id: string, edition: string) => request<GamePage>("PUT", `/games/${id}/edition`, { edition }),
  /** Empty brings back the description that was found online. */
  setDescription: (id: string, description: string) =>
    request<GamePage>("PUT", `/games/${id}/description`, { description }),
  scanLibrary: () => request<ScanResult>("POST", "/library/scan"),
  users: () => request<User[]>("GET", "/users"),
  setAdmin: (id: string, isAdmin: boolean) => request<void>("PUT", `/users/${id}/role`, { isAdmin }),
  deleteUser: (id: string) => request<void>("DELETE", `/users/${id}`),
  invites: () => request<Invite[]>("GET", "/invites"),
  createInvite: () => request<NewInvite>("POST", "/invites"),
  deleteInvite: (id: string) => request<void>("DELETE", `/invites/${id}`),
};
