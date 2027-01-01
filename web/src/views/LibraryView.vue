<script setup lang="ts">
import { computed, onActivated, onDeactivated, ref } from "vue";
import { useRouter } from "vue-router";
import GamePicture from "../GamePicture.vue";
import GenreRow from "../GenreRow.vue";
import SearchResults from "../SearchResults.vue";
import StatusNote from "../StatusNote.vue";
import { useAction } from "../lib/action";
import { api, type Game, type Library } from "../lib/api";
import { countGames, countGenres, genreOf, genresOf, groupGames, searchGames, sharedTitles, tilesOf } from "../lib/games";
import { manages } from "../lib/session";

const { error, run } = useAction();
const library = ref<Library | null>(null);
const query = ref("");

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

const tiles = computed(() => tilesOf(groups.value));

let timer = 0;
async function refresh() {
  clearTimeout(timer);
  library.value = await api.library();
  if (library.value.coversLoading) timer = window.setTimeout(() => refresh().catch(() => {}), 3000);
}
onActivated(() => run(refresh));
onDeactivated(() => clearTimeout(timer));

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
      </form>
      <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>

      <GenreRow v-if="genres.length > 1" :genres="genres" :counts="genreCounts" :all="matches.length" :chosen="genre" @choose="chosenGenre = $event" />
      <StatusNote v-if="genre && matches.length && !found.length" kind="empty" icon="search" :title="`Kein Treffer unter „${genre}“`">
        Wähle „Alle“, um alle Treffer zu sehen.
      </StatusNote>
      <SearchResults v-else-if="searching" :games="found" :query="query" />
      <nav v-if="!searching && groups.length > 1" class="letters" aria-label="Buchstaben">
        <button v-for="{ letter } in groups" :key="letter" @click="jumpTo(letter)">{{ letter }}</button>
      </nav>
      <div v-if="!searching" class="wall">
        <ul>
          <li v-for="{ game, letter } in tiles" :id="letter && `buchstabe-${letter}`" :key="game.id">
            <h2 v-if="letter">{{ letter }}</h2>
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
      <StatusNote v-if="!library && error" kind="error" large>{{ error }}</StatusNote>
      <div v-if="library" class="strips">
        <section>
          <div class="fold">
            <div>
              <h2>Hier ist noch nichts</h2>
              <template v-if="manages">
                <p>
                  Spiele erscheinen hier, sobald sie zugeordnet sind und eine Startdatei haben. Beides erledigst du in der
                  Verwaltung.
                </p>
                <RouterLink class="button" to="/verwaltung">Zur Verwaltung</RouterLink>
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
