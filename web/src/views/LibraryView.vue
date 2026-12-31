<script setup lang="ts">
import { computed, onMounted, ref } from "vue";
import { useAction } from "../lib/action";
import { api, type Game } from "../lib/api";
import { countGames, formatSize, groupGames } from "../lib/games";
import { session } from "../lib/session";

const { busy, error, run } = useAction();
const games = ref<Game[] | null>(null);
const query = ref("");
const message = ref("");

const groups = computed(() => groupGames(games.value ?? [], query.value));
const found = computed(() => groups.value.reduce((sum, group) => sum + group.games.length, 0));

onMounted(() =>
  run(async () => {
    games.value = await api.games();
  }),
);

const scan = () => {
  message.value = "";
  return run(async () => {
    const { added, missing, total } = await api.scanLibrary();
    games.value = await api.games();
    const changes = [added && `${countGames(added)} dazugekommen`, missing && `${countGames(missing)} nicht mehr da`];
    if (total || missing) message.value = `${changes.filter(Boolean).join(", ") || "Alles aktuell"}.`;
    else message.value = "Im Spieleordner liegt noch kein Unterordner.";
  });
};

const jumpTo = (letter: string) => document.getElementById(`buchstabe-${letter}`)?.scrollIntoView();
</script>

<template>
  <main class="library">
    <template v-if="games?.length">
      <div class="toolbar">
        <h1>Alle Spiele</h1>
        <small role="status">{{ query.trim() ? `${found} von ${games.length}` : countGames(games.length) }}</small>
        <input v-model="query" type="search" aria-label="Spiel suchen" placeholder="Spiel suchen" />
        <button v-if="session.user?.isAdmin" class="quiet" :disabled="busy" @click="scan">
          {{ busy ? "Wird eingelesen …" : "Ordner einlesen" }}
        </button>
      </div>
      <p v-if="error" class="error" role="alert">{{ error }}</p>
      <p v-if="message" class="success" role="status">{{ message }}</p>

      <nav v-if="groups.length > 1" class="letters" aria-label="Buchstaben">
        <button v-for="{ letter } in groups" :key="letter" @click="jumpTo(letter)">{{ letter }}</button>
      </nav>
      <section v-for="group in groups" :id="`buchstabe-${group.letter}`" :key="group.letter" class="letter">
        <h2>{{ group.letter }}</h2>
        <ul>
          <li v-for="game in group.games" :key="game.id">
            <span>{{ game.title }}</span>
            <small>{{ formatSize(game.size) }}</small>
          </li>
        </ul>
      </section>
      <p v-if="!found" class="no-match">Kein Spiel gefunden. Prüfe die Schreibweise.</p>
    </template>

    <template v-else>
      <h1>Bibliothek</h1>
      <p v-if="!games && error" class="error" role="alert">{{ error }}</p>
      <div v-if="games" class="strips">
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
