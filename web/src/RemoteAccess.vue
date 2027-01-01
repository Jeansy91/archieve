<script setup lang="ts">
import { listen } from "@tauri-apps/api/event";
import { onMounted, onUnmounted, ref } from "vue";
import StatusNote from "./StatusNote.vue";
import { useAction } from "./lib/action";
import { told } from "./lib/api";
import { client, type Remote } from "./lib/client";
import { system } from "./lib/installed";

const { busy, error, run } = useAction();
/** Null as long as the client has not answered. */
const state = ref<Remote | null>(null);

const load = async () => {
  state.value = await told(client.remote());
};

const toggle = () =>
  run(async () => {
    try {
      await told(client.setRemote(!state.value!.enabled));
    } finally {
      await load();
    }
  });

let unlisten: Promise<() => void> | undefined;
onMounted(() => {
  // Listening first, so that no change gets lost.
  unlisten = listen("remote", () => load().catch(() => {}));
  void unlisten.then(() => run(load));
});
onUnmounted(() => void unlisten?.then((stop) => stop()));
</script>

<template>
  <section class="card">
    <div class="switch">
      <button
        type="button"
        role="switch"
        aria-labelledby="remote-title"
        aria-describedby="remote-text"
        :aria-checked="!!state?.enabled"
        :disabled="busy || !state"
        @click="toggle"
      />
      <div>
        <h2 id="remote-title">Installationen aus dem Web erlauben</h2>
        <p id="remote-text">
          Du kannst dann im Browser oder am Handy Spiele auf diesem PC installieren. Archieve
          {{ system === "windows" ? "startet dafür mit Windows und wartet neben der Uhr" : "startet dafür mit dem System und läuft weiter" }},
          auch wenn du das Fenster schließt.
          Dein Server erfährt dafür den Namen dieses PCs, deine Spieleordner und die installierten Spiele. Im Web siehst nur du sie.
        </p>
      </div>
    </div>
    <StatusNote v-if="state?.problem" role="status" kind="problem">{{ state.problem }}</StatusNote>
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
  </section>
</template>
