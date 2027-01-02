<script setup lang="ts">
import { nextTick, reactive, ref, useTemplateRef, watch } from "vue";
import { useRoute } from "vue-router";
import ShopIcon from "./ShopIcon.vue";
import StatusNote from "./StatusNote.vue";
import { api, ApiError, type Wish, type WishHit, type WishSearch } from "./lib/api";
import { session } from "./lib/session";

const props = defineProps<{
  /** Null while they are not loaded. Keeps the hits in step with the lists below. */
  wishes: Wish[] | null;
  added: (wish: Wish) => Promise<void>;
}>();

const route = useRoute();
const query = ref("");
const found = ref<WishSearch | null>(null);
const searching = ref(false);
const searchError = ref("");
const broken = reactive(new Set<string>());

// Both by source, so that one hit does not hold up the next.
const busy = reactive(new Set<string>());
const errors = reactive(new Map<string, string>());
const done = ref<{ source: string; text: string } | null>(null);

// Only the answer of the newest search counts.
let searches = 0;
async function search() {
  if (!query.value.trim()) return;
  const number = ++searches;
  searching.value = true;
  searchError.value = "";
  done.value = null;
  errors.clear();
  try {
    const answer = await api.searchWishes(query.value.trim());
    if (number === searches) found.value = answer;
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401) session.user = null;
    else if (number === searches) {
      found.value = null;
      searchError.value = e.message;
    }
  } finally {
    if (number === searches) searching.value = false;
  }
}

watch(
  () => route.query.titel,
  (title) => {
    if (typeof title !== "string" || !title.trim()) return;
    query.value = title.slice(0, 200);
    search();
  },
  { immediate: true },
);

function wishOf(hit: WishHit) {
  if (!hit.wish || !props.wishes) return hit.wish;
  const listed = props.wishes.find((w) => w.id === hit.wish!.id);
  if (listed) return listed;
  // Everybody sees these two states, so a missing one is gone.
  return hit.wish.state === "open" || hit.wish.state === "accepted" ? null : hit.wish;
}

/** What a hit offers. Only the server knows whether a done wish can be opened again without its game. */
function offer(hit: WishHit) {
  if (hit.inLibrary === "yes") return hit.game?.isReady === false ? "preparing" : "library";
  const wish = wishOf(hit);
  if (!wish) return "wish";
  if (wish.state === "declined") return "declined";
  if (wish.state === "done") return hit.inLibrary === null && !hit.game ? "wish" : "done";
  return wish.isMine ? "mine" : "join";
}

const root = useTemplateRef("root");

async function add(hit: WishHit) {
  if (busy.has(hit.source)) return;
  const trigger = document.activeElement as HTMLElement | null;
  const tile = trigger?.closest("li");
  busy.add(hit.source);
  errors.delete(hit.source);
  done.value = null;
  try {
    const wish = await api.addWish(hit.source);
    hit.wish = wish;
    await props.added(wish);
    done.value = { source: hit.source, text: `„${wish.title}“ ist gewünscht.` };
    // The button is gone: stay at this game.
    await nextTick();
    const here = document.activeElement === document.body || !!tile?.contains(document.activeElement);
    if (here && root.value?.contains(tile ?? null)) tile!.querySelector<HTMLElement>("a[target]")?.focus();
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401) session.user = null;
    else errors.set(hit.source, e.message);
    await nextTick();
    trigger?.focus();
  } finally {
    busy.delete(hit.source);
  }
}
</script>

<template>
  <section ref="root" class="picker" aria-label="Spiel suchen">
    <form class="link" role="search" @submit.prevent="search">
      <label>
        Titel oder Adresse bei Steam oder GOG
        <input v-model="query" maxlength="200" />
      </label>
      <button class="quiet">Suchen</button>
    </form>
    <StatusNote v-if="searching" kind="loading">Wird gesucht …</StatusNote>
    <StatusNote v-if="searchError" kind="error">{{ searchError }}</StatusNote>

    <template v-if="found">
      <StatusNote v-if="found.problem" role="alert" kind="problem">{{ found.problem }}</StatusNote>
      <StatusNote v-if="!found.hits.length" kind="empty" icon="search" role="status">Nichts gefunden.</StatusNote>
      <ul v-else class="candidates">
        <li v-for="hit in found.hits" :key="hit.source">
          <img v-if="hit.picture && !broken.has(hit.picture)" :src="hit.picture" alt="" loading="lazy" @error="broken.add(hit.picture)" />
          <svg v-else viewBox="0 0 460 215" aria-hidden="true">
            <circle cx="300" cy="80" r="34" fill="var(--line)" />
            <path d="M60 215 170 95 240 170 300 125 400 215Z" fill="var(--line)" />
          </svg>
          <div>
            <strong>{{ hit.title }}</strong>
            <small><ShopIcon :name="hit.shop" labelled class="before" />{{ hit.year }}</small>
            <small v-if="hit.inLibrary === 'maybe' && hit.game && hit.game.isReady !== false">
              Vielleicht schon da:
              <RouterLink :to="{ name: 'game', params: { id: hit.game.id } }">{{ hit.game.title }}</RouterLink>
            </small>
            <p v-if="hit.game?.isReady === false">Liegt schon auf dem Server, wird noch vorbereitet</p>
            <p v-if="offer(hit) === 'mine'"><span class="tag">Schon gewünscht</span></p>
            <p v-else-if="offer(hit) === 'declined'">
              Abgelehnt<template v-if="wishOf(hit)?.reason">: {{ wishOf(hit)!.reason }}</template>
            </p>
            <p v-else-if="offer(hit) === 'done'">Schon erfüllt</p>
            <StatusNote v-if="done?.source === hit.source" kind="success">{{ done.text }}</StatusNote>
            <StatusNote v-if="errors.has(hit.source)" kind="error">{{ errors.get(hit.source) }}</StatusNote>
            <div class="actions">
              <button
                v-if="offer(hit) === 'wish' || offer(hit) === 'join'"
                type="button"
                class="quiet"
                :disabled="busy.has(hit.source)"
                :aria-label="`${offer(hit) === 'join' ? 'Mir auch' : 'Wünschen'}: ${hit.title} (${[hit.year, hit.shop].filter(Boolean).join(', ')})`"
                @click="add(hit)"
              >
                {{ offer(hit) === "join" ? "Mir auch" : "Wünschen" }}
              </button>
              <template v-else-if="offer(hit) === 'library'">
                <RouterLink v-if="hit.game" :to="{ name: 'game', params: { id: hit.game.id } }">In der Bibliothek</RouterLink>
                <span v-else>In der Bibliothek</span>
              </template>
              <a :href="hit.address" target="_blank" rel="noopener noreferrer" :aria-label="`${hit.title} bei ${hit.shop} ansehen`">Ansehen</a>
            </div>
          </div>
        </li>
      </ul>
    </template>
  </section>
</template>
