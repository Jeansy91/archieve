<script setup lang="ts">
import { computed, onActivated, onDeactivated, onUnmounted, ref, watch } from "vue";
import { useRouter } from "vue-router";
import GamePicture from "../GamePicture.vue";
import SearchResults from "../SearchResults.vue";
import { useAction } from "../lib/action";
import { api, type Game, type Library } from "../lib/api";
import { countGames, countGenres, genreOf, genresOf, groupGames, searchGames, sharedTitles, tileRows } from "../lib/games";
import { session } from "../lib/session";

const { busy, error, run } = useAction();
const library = ref<Library | null>(null);
const query = ref("");
const message = ref("");

const games = computed(() => library.value?.games ?? []);
const searching = computed(() => !!query.value.trim());
const matches = computed(() => (searching.value ? searchGames(games.value, query.value) : games.value));

const genres = computed(() => genresOf(games.value));
// How many games a click on the genre would show.
const genreCounts = computed(() => countGenres(matches.value));
const chosenGenre = ref("");
// The chosen genre can disappear with its last game.
const genre = computed(() => (genres.value.includes(chosenGenre.value) ? chosenGenre.value : ""));
const found = computed(() => (genre.value ? matches.value.filter((g) => genreOf(g) === genre.value) : matches.value));
const groups = computed(() => (searching.value ? [] : groupGames(found.value)));

// Rows lean alternately, so the page has to know how many tiles fit into one.
const wall = ref<HTMLElement | null>(null);
const columns = ref(1);
const rows = computed(() => tileRows(groups.value, columns.value));
const observer = new ResizeObserver(([entry]) => {
  const width = entry!.contentRect.width;
  // Nobody is looking: the page is kept in the background.
  if (!width) return;
  columns.value = Math.max(2, Math.floor(width / (width < 700 ? 110 : 150)));
});
watch(wall, (now, before) => {
  if (before) observer.unobserve(before);
  if (now) observer.observe(now);
});

let timer = 0;
async function refresh() {
  clearTimeout(timer);
  library.value = await api.library();
  if (library.value.coversLoading) timer = window.setTimeout(() => refresh().catch(() => {}), 3000);
}
onActivated(() => run(refresh));
onDeactivated(() => {
  clearTimeout(timer);
  message.value = "";
});
onUnmounted(() => observer.disconnect());

const scan = () => {
  message.value = "";
  return run(async () => {
    const { added, missing, total } = await api.scanLibrary();
    await refresh();
    const changes = [added && `${countGames(added)} dazugekommen`, missing && `${countGames(missing)} nicht mehr da`];
    if (total || missing) message.value = `${changes.filter(Boolean).join(", ") || "Alles aktuell"}.`;
    else message.value = "Im Spieleordner liegt noch kein Spiel.";
  });
};

const router = useRouter();
function openBest() {
  const best = found.value[0];
  if (best) router.push({ name: "game", params: { id: best.id } });
}

const shared = computed(() => sharedTitles(games.value));
const noteOf = (game: Game) => [game.edition, shared.value.has(game.title) && game.year].filter(Boolean).join(", ");

const jumpTo = (letter: string) => document.getElementById(`buchstabe-${letter}`)?.scrollIntoView();
</script>

<template>
  <main class="library">
    <template v-if="games.length">
      <form class="toolbar" :class="{ searching }" role="search" @submit.prevent="openBest">
        <h1>Alle Spiele</h1>
        <small role="status">{{ searching || genre ? `${found.length} von ${games.length}` : countGames(games.length) }}</small>
        <input v-model="query" type="search" aria-label="Spiel suchen" placeholder="Spiel suchen" />
        <button v-if="session.user?.isAdmin && !searching" type="button" class="quiet" :disabled="busy" @click="scan">
          {{ busy ? "Wird eingelesen …" : "Ordner einlesen" }}
        </button>
      </form>
      <p v-if="error" class="error" role="alert">{{ error }}</p>
      <p v-if="message" class="success" role="status">
        {{ message }} <template v-if="library?.coversLoading">Cover werden geladen …</template>
      </p>
      <p v-if="message && library?.coverProblem" class="error" role="alert">{{ library.coverProblem }}</p>

      <div v-if="genres.length > 1" class="filters" role="group" aria-label="Genre">
        <button class="quiet" :aria-pressed="!genre" @click="chosenGenre = ''">Alle {{ matches.length }}</button>
        <button v-for="name in genres" :key="name" class="quiet" :aria-pressed="genre === name" @click="chosenGenre = name">
          {{ name }} {{ genreCounts.get(name) ?? 0 }}
        </button>
      </div>
      <p v-if="genre && matches.length && !found.length" class="no-match">
        Kein Treffer unter „{{ genre }}“. Wähle „Alle“, um alle Treffer zu sehen.
      </p>
      <SearchResults v-else-if="searching" :games="found" :query="query" />
      <nav v-if="!searching && groups.length > 1" class="letters" aria-label="Buchstaben">
        <button v-for="{ letter } in groups" :key="letter" @click="jumpTo(letter)">{{ letter }}</button>
      </nav>
      <div v-if="!searching" ref="wall" class="wall" :style="{ '--columns': columns }">
        <ul v-for="(row, i) in rows" :key="i">
          <li v-for="{ game, letter } in row" :id="letter && `buchstabe-${letter}`" :key="game.id">
            <h2 v-if="letter"><span><b>{{ letter }}</b></span></h2>
            <RouterLink :to="{ name: 'game', params: { id: game.id } }">
              <GamePicture :game="game" />
              <p :class="{ edition: noteOf(game) }" :title="[game.title, noteOf(game)].filter(Boolean).join(', ')">
                <span>
                  <strong>{{ game.title }}</strong>
                  <small v-if="noteOf(game)">{{ noteOf(game) }}</small>
                </span>
              </p>
            </RouterLink>
          </li>
        </ul>
      </div>
    </template>

    <template v-else>
      <h1>Bibliothek</h1>
      <p v-if="!library && error" class="error" role="alert">{{ error }}</p>
      <div v-if="library" class="strips">
        <section>
          <div class="fold">
            <div>
              <h2>Hier ist noch nichts</h2>
              <template v-if="session.user?.isAdmin">
                <p>Lege jedes Spiel als eigenen Unterordner oder als ZIP- oder 7z-Datei in deinen Spieleordner und lies ihn dann ein.</p>
                <p v-if="error" class="error" role="alert">{{ error }}</p>
                <p v-if="message" role="status">{{ message }}</p>
                <button :disabled="busy" @click="scan">{{ busy ? "Wird eingelesen …" : "Ordner einlesen" }}</button>
              </template>
              <p v-else>Sobald ein Admin Spiele hinzufügt, siehst du sie hier.</p>
            </div>
          </div>
        </section>
        <div v-for="n in 10" :key="n" />
      </div>
    </template>
  </main>
</template>
