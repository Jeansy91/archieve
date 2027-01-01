import { convertFileSrc, invoke, isTauri } from "@tauri-apps/api/core";

/** True in the desktop client, false in a browser. Both show the same pages. */
export const inClient = isTauri();

interface Answer {
  status: number;
  isJson: boolean;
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
};

// Windows spells the address of the client's own protocol differently.
const files = inClient ? convertFileSrc("", "archieve").replace(/\/$/, "") : "";

/** The address under which the window can load a picture or another file of the server. */
export const fileAddress = (path: string) => files + path;
