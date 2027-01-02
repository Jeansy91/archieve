<script setup lang="ts">
import { reactive, ref, watch } from "vue";
import StatusNote from "./StatusNote.vue";
import { api, ApiError, type Candidate, type Candidates } from "./lib/api";
import { maxEntries } from "./lib/matching";
import { session } from "./lib/session";

const props = defineProps<{
  id: string;
  entries: Candidate[];
  /** Sources. */
  marked: string[];
  term: string;
  problem: string | null;
  canSearchAutomatically: boolean;
}>();
const emit = defineEmits<{ toggle: [Candidate]; found: [Candidates]; automatic: [] }>();

const broken = reactive(new Set<string>());

const query = ref(props.term);
watch(
  () => props.term,
  (term) => (query.value = term),
);
const searching = ref(false);
const searchError = ref("");
// Only the answer of the newest search counts.
let searches = 0;
async function search() {
  if (!query.value.trim()) return;
  const number = ++searches;
  searching.value = true;
  searchError.value = "";
  try {
    const answer = await api.searchMatch(props.id, query.value.trim());
    if (number === searches) emit("found", answer);
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401) session.user = null;
    else if (number === searches) searchError.value = e.message;
  } finally {
    if (number === searches) searching.value = false;
  }
}
</script>

<template>
  <section class="match-step" aria-labelledby="entries-title">
    <div>
      <h2 id="entries-title">Welche Einträge sind dieses Spiel?</h2>
      <p>Markiere alle richtigen, auch von mehreren Plattformen. Höchstens {{ maxEntries }}.</p>
    </div>
    <StatusNote v-if="problem" role="alert" kind="problem">{{ problem }}</StatusNote>
    <StatusNote v-if="!entries.length" kind="empty" icon="search">Nichts gefunden.</StatusNote>
    <ul v-else class="entry-rows">
      <li v-for="c in entries" :key="c.source" :class="{ on: marked.includes(c.source) }">
        <button
          type="button"
          :aria-pressed="marked.includes(c.source)"
          :disabled="!marked.includes(c.source) && marked.length >= maxEntries"
          @click="emit('toggle', c)"
        >
          <span class="box" aria-hidden="true"></span>
          <img v-if="c.picture && !broken.has(c.picture)" :src="c.picture" alt="" loading="lazy" @error="broken.add(c.picture)" />
          <svg v-else viewBox="0 0 460 215" aria-hidden="true">
            <path v-if="c.shop === 'Wikipedia'" d="M130 60h200M130 92h200M130 124h200M130 156h120" stroke="var(--line)" stroke-width="14" />
            <template v-else>
              <circle cx="300" cy="80" r="34" fill="var(--line)" />
              <path d="M60 215 170 95 240 170 300 125 400 215Z" fill="var(--line)" />
            </template>
          </svg>
          <span class="about-entry">
            <strong>{{ c.title }}</strong>
            <small>{{ [c.shop, c.year, c.fits && "Titel und Jahr passen"].filter(Boolean).join(", ") }}</small>
          </span>
        </button>
        <a :href="c.address" target="_blank" rel="noopener noreferrer" :aria-label="`${c.title} bei ${c.shop} ansehen`">Ansehen</a>
      </li>
    </ul>

    <div class="entry-search">
      <form class="link" role="search" @submit.prevent="search">
        <label>
          Nicht dabei? Anderer Suchbegriff oder Adresse bei Steam, GOG, IGDB oder Wikipedia
          <input v-model="query" maxlength="200" aria-describedby="search-hint" />
        </label>
        <button class="quiet">Suchen</button>
        <button v-if="canSearchAutomatically" type="button" class="quiet" @click="emit('automatic')">Automatisch suchen</button>
      </form>
      <small id="search-hint">Titel und Ordner des Spiels ändern sich durch die Suche nicht.</small>
      <StatusNote v-if="searching" kind="loading">Wird gesucht …</StatusNote>
      <StatusNote v-if="searchError" kind="error">{{ searchError }}</StatusNote>
    </div>
  </section>
</template>
