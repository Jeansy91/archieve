<script setup lang="ts">
import { listen } from "@tauri-apps/api/event";
import { nextTick, onMounted, onUnmounted, ref, watch } from "vue";
import { useRouter } from "vue-router";
import ModalDialog from "./ModalDialog.vue";
import StatusNote from "./StatusNote.vue";
import { client, type StartProblem } from "./lib/client";
import { session } from "./lib/session";

/** Says why a click on a shortcut could not start the game. Only in the client. */
defineProps<{ /** The server cannot be reached, so there is no page to go to. */ offline: boolean }>();

const router = useRouter();
const problem = ref<StartProblem | null>(null);
const closing = ref<HTMLButtonElement | null>(null);
const going = ref<HTMLButtonElement | null>(null);

// It can appear later, as the sign-in is still being read when a shortcut starts the client.
watch(going, (button) => document.activeElement === closing.value && button?.focus(), { flush: "post" });

/** A new problem takes the place of the one shown. */
async function take() {
  const found = await client.startProblem();
  if (!found) return;
  problem.value = found;
  await nextTick();
  // The focused button may be gone with the old problem.
  if (document.activeElement === document.body) closing.value?.focus();
}

function show(id: string) {
  problem.value = null;
  void router.push({ name: "game", params: { id } });
}

// Listening first, so that no problem gets lost.
let stop: Promise<() => void> | null = null;
onMounted(() => {
  stop = listen("start-problem", take);
  void stop.then(take);
});
onUnmounted(() => void stop?.then((unlisten) => unlisten()));
</script>

<template>
  <ModalDialog
    v-if="problem"
    :title="problem.title === null ? 'Spiel nicht gefunden' : `${problem.title} lässt sich nicht starten`"
    @close="problem = null"
  >
    <StatusNote kind="error">
      {{ problem.title === null ? "Die Verknüpfung gehört zu einem Spiel, das nicht mehr installiert ist. Du kannst sie löschen." : problem.text }}
    </StatusNote>

    <template #actions>
      <button ref="closing" class="quiet" @click="problem = null">Schließen</button>
      <button v-if="problem.title !== null && session.user && !offline" ref="going" @click="show(problem.id)">Zum Spiel</button>
    </template>
  </ModalDialog>
</template>
