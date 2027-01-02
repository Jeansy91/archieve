<script setup lang="ts">
import { computed, ref, watch } from "vue";
import { RouterLink, useRoute } from "vue-router";
import GamePicture from "./GamePicture.vue";
import MediaIcon from "./MediaIcon.vue";
import StatusNote from "./StatusNote.vue";
import { useAction } from "./lib/action";
import { told } from "./lib/api";
import { client, fileAddress, type InstalledGame } from "./lib/client";
import { collator, hasWords } from "./lib/games";
import { blocked, installed, percentOf, progressOf, refresh, working } from "./lib/installed";
import { updateOf } from "./lib/updates";

const props = defineProps<{ /** The server cannot be reached, so there is no page to go to. */ offline: boolean }>();

const { busy, error, run } = useAction();
const route = useRoute();
watch(
  () => route.path,
  () => (error.value = ""),
);

const query = ref("");
const games = computed(() =>
  installed.games.filter((g) => hasWords(g.title, query.value)).sort((a, b) => collator.compare(a.title, b.title)),
);

const pictureOf = ({ id, title, picture }: InstalledGame) => ({
  title,
  cover: picture === null ? null : fileAddress(`/installed/${id}?v=${picture}`),
});

const notes: Partial<Record<InstalledGame["status"], string>> = {
  running: "Läuft gerade",
  failed: "Unterbrochen",
};

/** What a row shows. An update counts before the game itself. */
function rowOf(game: InstalledGame) {
  const job = game.update ?? game;
  // Without the server there is nothing to update from.
  const available = props.offline ? null : updateOf(game);
  const busyNote = working(job) || job.status === "applying" ? progressOf(job) : null;
  const updateNote = game.update?.status === "failed" ? "Update unterbrochen" : null;
  const waitNote = job.status === "waiting" ? (installed.paused ? "Pausiert" : "Wartet") : null;
  const hint = available && game.status === "ready" ? "Update verfügbar" : null;
  return {
    game,
    job,
    available,
    note: busyNote ?? updateNote ?? waitNote ?? hint ?? notes[game.status],
    mark: game.update?.status === "failed" ? "failed" : hint ? "update" : "",
  };
}
const rows = computed(() => games.value.map(rowOf));

const act = (work: () => Promise<unknown>) =>
  run(async () => {
    await told(work());
    await refresh();
  });
</script>

<template>
  <aside class="inst" :class="{ offline }" aria-label="Installierte Spiele">
    <h2><span>Installiert</span> <small>{{ installed.games.length }}</small></h2>
    <input v-model="query" type="search" aria-label="Installierte Spiele durchsuchen" placeholder="Suchen" />
    <ul>
      <li v-for="{ game, job, available, note, mark } in rows" :key="game.id" :class="[game.status, mark]">
        <component
          :is="offline ? 'div' : RouterLink"
          v-bind="offline ? {} : { to: { name: 'game', params: { id: game.id } } }"
          class="row"
          :title="game.title"
        >
          <span class="cover"><GamePicture :game="pictureOf(game)" /></span>
          <span class="text">
            <b>{{ game.title }}</b>
            <small v-if="note">{{ note }}</small>
            <span v-if="working(job)" class="done" role="progressbar" :aria-label="job.status === 'loading' ? 'Download' : 'Entpacken'" aria-valuemin="0" aria-valuemax="100" :aria-valuenow="percentOf(job)">
              <span :style="{ width: `${percentOf(job) ?? 0}%` }" />
            </span>
          </span>
        </component>
        <span class="buttons">
          <button v-if="available" class="icon" :disabled="busy" :aria-label="`${game.title} aktualisieren`" title="Aktualisieren" @click="act(() => client.update(game.id, available.version))">
            <MediaIcon name="update" />
          </button>
          <button v-if="game.status === 'ready' && game.program && !blocked(game.update)" class="icon" :disabled="busy" :aria-label="`${game.title} starten`" @click="act(() => client.start(game.id))">
            <MediaIcon name="play" />
          </button>
        </span>
      </li>
    </ul>
    <StatusNote v-if="!games.length" class="none" kind="empty" icon="search" role="status">Kein Treffer.</StatusNote>
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
  </aside>
</template>
