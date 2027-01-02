<script setup lang="ts">
import { computed, useTemplateRef } from "vue";
import GamePicture from "./GamePicture.vue";
import StatusNote from "./StatusNote.vue";
import { useAction } from "./lib/action";
import { api, type Install } from "./lib/api";
import { percentOf } from "./lib/installed";
import { changeInstalls, isActive } from "./lib/installs";

const props = defineProps<{
  install: Install;
  /** Called after a change while the focus was in this row, which may be gone by then. */
  changed: (id: string) => void;
}>();

const { busy, error, run } = useAction();
const root = useTemplateRef("root");

const percent = computed(() => percentOf(props.install));
/** Loading or unpacking, or stopped halfway. */
const begun = computed(() => {
  const { state, done } = props.install;
  return state === "loading" || state === "unpacking" || (state === "waiting" && done > 0);
});

const state = computed(() => {
  const { state, device } = props.install;
  const at = percent.value === undefined ? "" : `${percent.value} %`;
  if (state === "done") return "Installiert";
  if (state === "failed") return "";
  if (!device.isOnline) return begun.value ? `Pausiert${at && ` bei ${at}`}, der PC ist aus` : "Wartet, bis der PC an ist";
  // A PC that is online and has loaded a part already waits because a game runs.
  if (state === "waiting") return begun.value ? `Pausiert${at && ` bei ${at}`}` : "Wartet auf den PC";
  const name = state === "loading" ? "Lädt" : "Wird entpackt";
  return at ? `${name}, ${at}` : `${name} …`;
});

async function act(work: () => Promise<unknown>) {
  const { id } = props.install;
  const held = root.value?.contains(document.activeElement);
  await run(() => changeInstalls(work));
  if (held) props.changed(id);
}

const label = (action: string) => `${action}: ${props.install.game.title} auf ${props.install.device.name}`;
</script>

<template>
  <li ref="root" class="job" :data-install="install.id">
    <RouterLink class="cover" :to="{ name: 'game', params: { id: install.game.id } }" :aria-label="install.game.title">
      <GamePicture :game="{ title: install.game.title, cover: install.game.picture ?? install.game.cover }" />
    </RouterLink>
    <div class="name">
      <strong>{{ install.game.title }}</strong>
      <small>{{ install.device.name }}</small>
      <small v-if="state">{{ state }}</small>
      <small v-else class="error">{{ install.error }}</small>
    </div>
    <div class="actions">
      <button v-if="isActive(install)" class="quiet" :aria-label="label('Abbrechen')" :disabled="busy" @click="act(() => api.removeInstall(install.id))">
        Abbrechen
      </button>
      <template v-else>
        <button v-if="install.state === 'failed'" class="quiet" :aria-label="label('Noch einmal versuchen')" :disabled="busy" @click="act(() => api.retryInstall(install.id))">
          Noch einmal versuchen
        </button>
        <button class="quiet" :aria-label="label('Entfernen')" :disabled="busy" @click="act(() => api.removeInstall(install.id))">
          Entfernen
        </button>
      </template>
    </div>
    <div
      v-if="begun"
      class="done"
      role="progressbar"
      :aria-label="`Fortschritt: ${install.game.title}`"
      aria-valuemin="0"
      aria-valuemax="100"
      :aria-valuenow="percent"
    >
      <div :style="{ width: `${percent ?? 0}%` }" />
    </div>
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
  </li>
</template>
