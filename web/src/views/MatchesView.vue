<script setup lang="ts">
import { nextTick, onMounted, onUnmounted, reactive, ref } from "vue";
import GamePicture from "../GamePicture.vue";
import MatchPicker from "../MatchPicker.vue";
import { api, ApiError, type GamePage, type Matches } from "../lib/api";
import { session } from "../lib/session";

const matches = ref<Matches | null>(null);
const error = ref("");
const done = ref("");
/** Games whose picker is open. Several may be, so that a slow one does not hold up the next. */
const opened = reactive(new Set<string>());

// Counts the choices, so that an older answer does not bring a game back.
let choices = 0;
async function refresh() {
  const before = choices;
  try {
    const fresh = await api.matches();
    if (before !== choices) return;
    // A game with an open picker stays where it is, whatever happened meanwhile.
    // Behind the same neighbour as before: a moved row would lose the focus.
    const old = matches.value?.open ?? [];
    old.forEach((game, index) => {
      if (!opened.has(game.id) || fresh.open.some((g) => g.id === game.id)) return;
      const before = old.slice(0, index).reverse();
      const neighbour = before.find((b) => fresh.open.some((g) => g.id === b.id));
      fresh.open.splice(fresh.open.findIndex((g) => g.id === neighbour?.id) + 1, 0, game);
    });
    matches.value = fresh;
    error.value = "";
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401) session.user = null;
    else if (!matches.value) error.value = e.message;
  }
}

let timer: ReturnType<typeof setInterval>;
onMounted(() => {
  refresh();
  timer = setInterval(refresh, 15_000);
});
onUnmounted(() => clearInterval(timer));

const focus = async (id: string | undefined) => {
  await nextTick();
  if (id) document.getElementById(`choose-${id}`)?.focus();
};

function open(id: string) {
  done.value = "";
  opened.add(id);
}

function close(id: string) {
  opened.delete(id);
  focus(id);
}

function saved(game: GamePage) {
  const list = matches.value!.open;
  const index = list.findIndex((g) => g.id === game.id);
  // Only whoever is still at this game is taken to the next one.
  const here = document.activeElement === document.body || !!document.getElementById(`match-${game.id}`)?.contains(document.activeElement);
  choices++;
  opened.delete(game.id);
  list.splice(index, 1);
  done.value = `„${game.title}“ ist gespeichert.`;
  if (here) focus((list[index] ?? list[index - 1])?.id);
  refresh();
}
</script>

<template>
  <main class="page">
    <h1>Zuordnung</h1>
    <p>
      Archieve ordnet jeden Spieleordner über Titel und Jahr einem Eintrag bei Steam, GOG oder Wikipedia zu. Hier stehen die
      Spiele, bei denen es nicht sicher ist.
    </p>
    <p v-if="error" class="error" role="alert">{{ error }}</p>
    <p v-else-if="!matches" role="status">Wird geladen …</p>
    <template v-else>
      <p v-if="matches.problem" class="error problem" role="alert">{{ matches.problem }}</p>
      <p v-if="matches.pending">
        {{ matches.pending === 1 ? "1 Spiel wird" : `${matches.pending} Spiele werden` }} noch gesucht
      </p>
      <p v-if="done" class="success" role="status">{{ done }}</p>
      <ul v-if="matches.open.length" class="matches">
        <li v-for="game in matches.open" :id="`match-${game.id}`" :key="game.id">
          <div class="cover"><GamePicture :game="game" /></div>
          <div class="name">
            <strong>{{ game.title }}</strong>
            <small v-if="game.edition || game.year">{{ [game.edition, game.year].filter(Boolean).join(", ") }}</small>
            <small>Ordner: {{ game.folder }}</small>
            <small>{{ game.suggestion ? `Vermutung: ${game.suggestion}` : "Nichts gefunden" }}</small>
          </div>
          <button
            v-if="!opened.has(game.id)"
            :id="`choose-${game.id}`"
            class="quiet"
            :aria-label="`Auswählen für ${game.title}`"
            @click="open(game.id)"
          >
            Auswählen
          </button>
          <MatchPicker v-else :id="game.id" :title="game.title" @saved="saved" @cancel="close(game.id)" />
        </li>
      </ul>
      <p v-else-if="!matches.pending">Alle Spiele sind zugeordnet.</p>
    </template>
  </main>
</template>
