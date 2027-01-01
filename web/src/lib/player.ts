import { computed, reactive } from "vue";
import { extraAddress, extraPart } from "./api";
import { inClient } from "./client";
import type { Track } from "./extras";
import { playing } from "./renewal";

export interface Playlist {
  gameId: string;
  /** Shown if a track names no artist. */
  album: string;
  cover: string | null;
  tracks: Track[];
}

/** The music keeps playing while the user looks around. */
export const player = reactive({
  list: null as Playlist | null,
  index: 0,
  playing: false,
  time: 0,
  duration: 0,
  volume: 1,
  error: "",
});

export const currentTrack = computed(() => player.list?.tracks[player.index]);

const audio = new Audio();
audio.onplay = () => {
  player.playing = true;
  playing("music", true);
};
audio.onpause = () => {
  player.playing = false;
  playing("music", false);
};
audio.ontimeupdate = () => (player.time = audio.currentTime);
audio.ondurationchange = () => (player.duration = Number.isFinite(audio.duration) ? audio.duration : 0);
audio.onended = () => step(1);
audio.onerror = () => {
  if (audio.getAttribute("src")) fail();
};

const fail = () => {
  player.playing = false;
  player.error = "Dieser Titel lässt sich nicht abspielen. Lade ihn herunter, um ihn anzuhören.";
};

let blob = "";
function load(address: string) {
  audio.src = address;
  if (blob) URL.revokeObjectURL(blob);
  blob = address.startsWith("blob:") ? address : "";
  // Changing the track quickly cancels the one before, which is no error.
  audio.play().catch(() => {});
}

async function start() {
  const track = currentTrack.value!;
  const { gameId, album, cover } = player.list!;
  Object.assign(player, { time: 0, duration: track.seconds, error: "", playing: true });
  if ("mediaSession" in navigator) {
    // For the keys on the keyboard and the lock screen of a phone.
    navigator.mediaSession.metadata = new MediaMetadata({
      title: track.title,
      artist: track.artist ?? album,
      album,
      artwork: cover ? [{ src: new URL(cover, location.href).href }] : [],
    });
    navigator.mediaSession.setActionHandler("previoustrack", () => step(-1));
    navigator.mediaSession.setActionHandler("nexttrack", () => step(1));
  }
  if (!inClient) return load(extraAddress(gameId, track.file));
  // Not every system plays from the client's own addresses, but a song is small enough to hold.
  audio.pause();
  player.playing = true;
  try {
    const content = await extraPart(gameId, track.file, 0, track.file.size);
    if (currentTrack.value === track) load(URL.createObjectURL(new Blob([content])));
  } catch {
    if (currentTrack.value === track) fail();
  }
}

export function play(list: Playlist, index = 0) {
  player.list = list;
  player.index = index;
  start();
}

export function toggle() {
  if (player.error) start();
  else if (player.playing) audio.pause();
  else audio.play().catch(() => {});
}

export function step(by: number) {
  // Like every player: back first leads to the beginning of the track.
  if (by < 0 && (audio.currentTime > 3 || !player.index)) return seek(0);
  if (!player.list?.tracks[player.index + by]) return audio.pause();
  player.index += by;
  start();
}

export function seek(seconds: number) {
  audio.currentTime = player.time = seconds;
}

export const pause = () => audio.pause();

export function setVolume(volume: number) {
  audio.volume = player.volume = volume;
}

export function stop() {
  player.list = null;
  audio.pause();
  audio.removeAttribute("src");
  if (blob) URL.revokeObjectURL(blob);
  blob = "";
}
