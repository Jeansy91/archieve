<script setup lang="ts">
import { listen } from "@tauri-apps/api/event";
import { onMounted, onUnmounted, ref } from "vue";
import StatusNote from "./StatusNote.vue";
import { useAction } from "./lib/action";
import { told } from "./lib/api";
import { client } from "./lib/client";
import { system } from "./lib/installed";

const { busy, error, run } = useAction();
/** Null as long as the client has not answered. */
const enabled = ref<boolean | null>(null);

const load = async () => {
  enabled.value = await told(client.autostart());
};
const reload = () => load().catch(() => {});

const toggle = () =>
  run(async () => {
    try {
      await told(client.setAutostart(!enabled.value));
    } finally {
      await load();
    }
  });

let unlisten: Promise<() => void> | undefined;
onMounted(() => {
  // Listening first, so that no change gets lost.
  unlisten = listen("autostart", reload);
  void unlisten.then(() => run(load));
  // The Task Manager of Windows changes it too, without telling.
  window.addEventListener("focus", reload);
});
onUnmounted(() => {
  void unlisten?.then((stop) => stop());
  window.removeEventListener("focus", reload);
});
</script>

<template>
  <section class="card">
    <div class="switch">
      <button
        type="button"
        role="switch"
        aria-labelledby="startup-title"
        aria-describedby="startup-text"
        :aria-checked="!!enabled"
        :disabled="busy || enabled === null"
        @click="toggle"
      />
      <div>
        <h2 id="startup-title">{{ system === "windows" ? "Mit Windows starten" : "Mit dem System starten" }}</h2>
        <p id="startup-text">
          Archieve startet dann ohne Fenster und wartet neben der Uhr. Ein Klick auf das Symbol öffnet es.
          Wenn du das Fenster schließt, läuft Archieve dort weiter. Beenden kannst du es mit einem Rechtsklick auf das Symbol.
        </p>
      </div>
    </div>
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
  </section>
</template>
