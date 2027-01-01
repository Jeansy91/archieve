import { listen } from "@tauri-apps/api/event";
import { reactive } from "vue";
import { client, inClient, type Renewal } from "./client";

/** How updating the client is going. Stays empty in a browser. */
export const renewal = reactive({ status: null as Renewal | null });

export async function loadRenewal() {
  if (inClient) renewal.status = await client.renewal();
}

const sources = new Set<"music" | "video">();

/** The client does not restart by itself while something plays. */
export function playing(source: "music" | "video", on: boolean) {
  if (on) sources.add(source);
  else sources.delete(source);
  if (inClient) void client.setPlaying(sources.size > 0);
}

if (inClient) {
  // After a reload of the page, nothing plays anymore.
  void client.setPlaying(false);
  // Listening first, so that no change gets lost.
  void listen("renewal", loadRenewal).then(loadRenewal);
}
