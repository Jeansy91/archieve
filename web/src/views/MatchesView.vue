<script setup lang="ts">
import { nextTick, onMounted, onUnmounted, ref } from "vue";
import { useRouter } from "vue-router";
import GamePicture from "../GamePicture.vue";
import { api, ApiError, type Matches } from "../lib/api";
import { matchVisit } from "../lib/matching";
import { session } from "../lib/session";

const router = useRouter();
const matches = ref<Matches | null>(null);
const error = ref("");
const done = ref("");

async function refresh() {
  try {
    matches.value = await api.matches();
    error.value = "";
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401) session.user = null;
    else if (!matches.value) error.value = e.message;
  }
}

function open(id: string) {
  const ids = matches.value!.open.map((g) => g.id);
  const index = ids.indexOf(id);
  matchVisit.value = { id, next: [...ids.slice(index + 1), ...ids.slice(0, index).reverse()] };
  router.push({ name: "match", params: { id } });
}

/** Back from a game: tell that it was saved and go on with the next one, or stay at the same. */
async function returned() {
  const visit = matchVisit.value;
  matchVisit.value = null;
  if (!visit || !matches.value) return;
  if (visit.savedTitle !== undefined) done.value = `„${visit.savedTitle}“ ist gespeichert.`;
  await nextTick();
  const ids = visit.savedTitle === undefined ? [visit.id] : (visit.next ?? []);
  ids.map((id) => document.getElementById(`choose-${id}`)).find(Boolean)?.focus();
}

let timer: ReturnType<typeof setInterval>;
onMounted(async () => {
  timer = setInterval(refresh, 15_000);
  await refresh();
  await returned();
});
onUnmounted(() => clearInterval(timer));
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
        <li v-for="game in matches.open" :key="game.id">
          <div class="cover"><GamePicture :game="game" /></div>
          <div class="name">
            <strong>{{ game.title }}</strong>
            <small v-if="game.edition || game.year">{{ [game.edition, game.year].filter(Boolean).join(", ") }}</small>
            <small>Ordner: {{ game.folder }}</small>
            <small>{{ game.suggestion ? `Vermutung: ${game.suggestion}` : "Nichts gefunden" }}</small>
          </div>
          <button :id="`choose-${game.id}`" class="quiet" :aria-label="`Auswählen für ${game.title}`" @click="open(game.id)">
            Auswählen
          </button>
        </li>
      </ul>
      <p v-else-if="!matches.pending">Alle Spiele sind zugeordnet.</p>
    </template>
  </main>
</template>
