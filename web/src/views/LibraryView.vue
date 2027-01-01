<script setup lang="ts">
import { computed, onActivated, onDeactivated, onUnmounted, ref, watch } from "vue";
import { useRouter } from "vue-router";
import GamePicture from "../GamePicture.vue";
import SearchResults from "../SearchResults.vue";
import { useAction } from "../lib/action";
import { api, type Library } from "../lib/api";
import { countGames, groupGames, searchGames, tileRows } from "../lib/games";
import { session } from "../lib/session";

const { busy, error, run } = useAction();
const library = ref<Library | null>(null);
const query = ref("");
const message = ref("");

const games = computed(() => library.value?.games ?? []);
const groups = computed(() => groupGames(games.value));
const searching = computed(() => !!query.value.trim());
const found = computed(() => (searching.value ? searchGames(games.value, query.value) : []));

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
    else message.value = "Im Spieleordner liegt noch kein Unterordner.";
  });
};

const router = useRouter();
function openBest() {
  const best = found.value[0];
  if (best) router.push({ name: "game", params: { id: best.id } });
}

const jumpTo = (letter: string) => document.getElementById(`buchstabe-${letter}`)?.scrollIntoView();
</script>

<template>
  <main class="library">
    <template v-if="games.length">
      <form class="toolbar" :class="{ searching }" role="search" @submit.prevent="openBest">
        <h1>Alle Spiele</h1>
        <small role="status">{{ searching ? `${found.length} von ${games.length}` : countGames(games.length) }}</small>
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

      <SearchResults v-if="searching" :games="found" :query="query" />
      <nav v-if="!searching && groups.length > 1" class="letters" aria-label="Buchstaben">
        <button v-for="{ letter } in groups" :key="letter" @click="jumpTo(letter)">{{ letter }}</button>
      </nav>
      <div v-if="!searching" ref="wall" class="wall" :style="{ '--columns': columns }">
        <ul v-for="(row, i) in rows" :key="i">
          <li v-for="tile in row" :id="'letter' in tile ? `buchstabe-${tile.letter}` : undefined" :key="'letter' in tile ? tile.letter : tile.game.id">
            <h2 v-if="'letter' in tile">{{ tile.letter }}</h2>
            <RouterLink v-else :to="{ name: 'game', params: { id: tile.game.id } }">
              <GamePicture :game="tile.game" />
              <p :class="{ edition: tile.game.edition }" :title="[tile.game.title, tile.game.edition].filter(Boolean).join(', ')">
                <span>
                  <strong>{{ tile.game.title }}</strong>
                  <small v-if="tile.game.edition">{{ tile.game.edition }}</small>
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
                <p>Lege jedes Spiel in einen eigenen Unterordner deines Spieleordners und lies ihn dann ein.</p>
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
