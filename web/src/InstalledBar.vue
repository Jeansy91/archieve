<script setup lang="ts">
import { computed, ref, watch } from "vue";
import { RouterLink, useRoute } from "vue-router";
import GamePicture from "./GamePicture.vue";
import MediaIcon from "./MediaIcon.vue";
import { useAction } from "./lib/action";
import { told } from "./lib/api";
import { client, fileAddress, type InstalledGame } from "./lib/client";
import { collator, hasWords } from "./lib/games";
import { installed, percentOf, progressOf, refresh } from "./lib/installed";

defineProps<{ /** The server cannot be reached, so there is no page to go to. */ offline: boolean }>();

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

const working = (game: InstalledGame) => game.status === "loading" || game.status === "unpacking";
const notes: Partial<Record<InstalledGame["status"], string>> = {
  running: "Läuft gerade",
  waiting: "Wartet",
  failed: "Unterbrochen",
};
const noteOf = (game: InstalledGame) => (working(game) ? progressOf(game) : notes[game.status]);

const start = (id: string) =>
  run(async () => {
    await told(client.start(id));
    await refresh();
  });
</script>

<template>
  <aside class="inst" :class="{ offline }" aria-label="Installierte Spiele">
    <h2><span>Installiert</span> <small>{{ installed.games.length }}</small></h2>
    <input v-model="query" type="search" aria-label="Installierte Spiele durchsuchen" placeholder="Suchen" />
    <ul>
      <li v-for="game in games" :key="game.id" :class="game.status">
        <component
          :is="offline ? 'div' : RouterLink"
          v-bind="offline ? {} : { to: { name: 'game', params: { id: game.id } } }"
          class="row"
          :title="game.title"
        >
          <span class="cover"><GamePicture :game="pictureOf(game)" /></span>
          <span class="text">
            <b>{{ game.title }}</b>
            <small v-if="noteOf(game)">{{ noteOf(game) }}</small>
            <span v-if="working(game)" class="done" role="progressbar" :aria-label="game.status === 'loading' ? 'Download' : 'Entpacken'" aria-valuemin="0" aria-valuemax="100" :aria-valuenow="percentOf(game)">
              <span :style="{ width: `${percentOf(game) ?? 0}%` }" />
            </span>
          </span>
        </component>
        <button v-if="game.status === 'ready' && game.program" class="icon" :disabled="busy" :aria-label="`${game.title} starten`" @click="start(game.id)">
          <MediaIcon name="play" />
        </button>
      </li>
    </ul>
    <p v-if="!games.length" class="none" role="status">Kein Treffer.</p>
    <p v-if="error" class="error" role="alert">{{ error }}</p>
  </aside>
</template>
