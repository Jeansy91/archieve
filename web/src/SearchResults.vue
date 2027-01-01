<script setup lang="ts">
import { computed } from "vue";
import GamePicture from "./GamePicture.vue";
import StatusNote from "./StatusNote.vue";
import type { Game } from "./lib/api";
import { formatSize, markParts } from "./lib/games";

const props = defineProps<{
  /** Best match first. */
  games: Game[];
  query: string;
}>();

const best = computed(() => props.games[0]);
const others = computed(() => props.games.slice(1));
const infoOf = (game: Game) => [game.edition, game.year, game.genre, formatSize(game.size)].filter(Boolean).join(", ");
</script>

<template>
  <StatusNote v-if="!best" kind="empty" icon="search" title="Kein Spiel gefunden">
    Prüfe die Schreibweise.
    <template #actions>
      <RouterLink class="button" :to="{ name: 'wishes', query: { titel: query.trim() } }">Spiel wünschen</RouterLink>
    </template>
  </StatusNote>
  <div v-else class="results">
    <RouterLink class="best" :to="{ name: 'game', params: { id: best.id } }">
      <img v-if="best.picture" :src="best.picture" alt="" />
      <template v-else>
        <GamePicture :game="best" wide />
        <img v-if="best.cover" :src="best.cover" alt="" class="whole-cover" />
      </template>
      <div>
        <div>
          <h2>{{ best.title }}</h2>
          <p>{{ infoOf(best) }}</p>
        </div>
      </div>
    </RouterLink>
    <ul class="hits">
      <li v-for="game in others" :key="game.id">
        <RouterLink :to="{ name: 'game', params: { id: game.id } }">
          <div><GamePicture :game="game" /></div>
          <div>
            <strong>
              <template v-for="(part, i) in markParts(game.title, query)" :key="i">
                <mark v-if="part.hit">{{ part.text }}</mark>
                <template v-else>{{ part.text }}</template>
              </template>
            </strong>
            <small>{{ infoOf(game) }}</small>
          </div>
        </RouterLink>
      </li>
    </ul>
  </div>
</template>
