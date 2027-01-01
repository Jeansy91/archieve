<script setup lang="ts">
import { computed, nextTick, onMounted, reactive, ref, useTemplateRef } from "vue";
import { useAction } from "./lib/action";
import { api, ApiError, type Candidates, type GameMatch, type GamePage, type MatchChange } from "./lib/api";
import { session } from "./lib/session";

const props = defineProps<{ id: string; title: string }>();
const emit = defineEmits<{ saved: [GamePage]; cancel: [] }>();

const loading = useAction();
const saving = useAction();
const match = ref<GameMatch | null>(null);
const query = ref("");
/** The newest search, null before the first one. */
const found = ref<Candidates | null>(null);
const candidates = computed(() => (found.value ?? match.value)?.candidates ?? []);
const problem = computed(() => (found.value ?? match.value)?.problem);
const broken = reactive(new Set<string>());

const load = () =>
  loading.run(async () => {
    match.value = await api.match(props.id);
    query.value = match.value.searchTerm;
  });

const heading = useTemplateRef("heading");
onMounted(() => {
  heading.value?.focus();
  load();
});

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
    if (number === searches) found.value = answer;
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401) session.user = null;
    else if (number === searches) searchError.value = e.message;
  } finally {
    if (number === searches) searching.value = false;
  }
}

/** The entry that waits for the answer about the pictures. */
const asked = ref<string | null>(null);
const replace = ref(false);
/** The entry next to which progress and errors show, null for the buttons at the end. */
const clicked = ref<string | null>(null);
const place = computed(() => (candidates.value.some((c) => c.source === clicked.value) ? clicked.value : null));

const root = useTemplateRef("root");
const focus = async (selector: string) => {
  await nextTick();
  root.value?.querySelector<HTMLElement>(selector)?.focus();
};

function choose(source: string) {
  if (!match.value!.unknownPictures) return put(source, "entry");
  asked.value = source;
  replace.value = false;
  focus(".check input");
}

function back() {
  const source = asked.value;
  asked.value = null;
  focus(`[data-source="${CSS.escape(source!)}"]`);
}

async function put(source: string | null, mode: MatchChange["mode"]) {
  const trigger = document.activeElement as HTMLElement | null;
  clicked.value = source;
  const replacePictures = mode === "entry" && asked.value === source && replace.value;
  await saving.run(async () => emit("saved", await api.setMatch(props.id, { source, mode, replacePictures })));
  // Disabling the buttons took the focus away.
  if (saving.error.value) {
    await nextTick();
    trigger?.focus();
  }
}

function escape() {
  if (saving.busy.value) return;
  if (asked.value) back();
  else emit("cancel");
}
</script>

<template>
  <section ref="root" class="picker" :aria-label="`Zuordnung von ${title}`" @keydown.esc="escape">
    <h2 ref="heading" tabindex="-1">Welches Spiel ist „{{ title }}“?</h2>

    <p v-if="loading.busy.value" role="status">Einträge werden gesucht …</p>
    <template v-else-if="!match">
      <p class="error" role="alert">{{ loading.error.value }}</p>
      <div class="actions">
        <button type="button" class="quiet" @click="load">Noch einmal versuchen</button>
        <button type="button" class="quiet" @click="emit('cancel')">Abbrechen</button>
      </div>
    </template>

    <fieldset v-else :disabled="saving.busy.value">
      <small>Eigene Texte und eigene Bilder bleiben.</small>
      <p v-if="problem" class="problem" role="alert">{{ problem }}</p>
      <p v-if="!candidates.length">Nichts gefunden.</p>
      <ul v-else class="candidates">
        <li v-for="c in candidates" :key="c.source">
          <img v-if="c.picture && !broken.has(c.picture)" :src="c.picture" alt="" loading="lazy" @error="broken.add(c.picture)" />
          <svg v-else viewBox="0 0 460 215" aria-hidden="true">
            <circle cx="300" cy="80" r="34" fill="var(--line)" />
            <path d="M60 215 170 95 240 170 300 125 400 215Z" fill="var(--line)" />
          </svg>
          <div>
            <strong>{{ c.title }}</strong>
            <small>{{ [c.year, c.shop].filter(Boolean).join(", ") }}</small>
            <p v-if="c.source === match.source || c.fits" class="tags">
              <span v-if="c.source === match.source" class="tag">Aktuell</span>
              <span v-if="c.fits" class="tag">Passt</span>
            </p>
            <label v-if="asked === c.source" class="check">
              <input v-model="replace" type="checkbox" />
              {{
                match.unknownPictures === 1
                  ? "Auch das eine Bild im Ordner ersetzen, bei dem Archieve nicht weiß, ob es von dir ist"
                  : `Auch die ${match.unknownPictures} Bilder im Ordner ersetzen, bei denen Archieve nicht weiß, ob sie von dir sind`
              }}
            </label>
            <p v-if="place === c.source && saving.busy.value" role="status">Bilder und Texte werden geladen …</p>
            <p v-if="place === c.source && saving.error.value" class="error" role="alert">{{ saving.error.value }}</p>
            <div class="actions">
              <template v-if="asked === c.source">
                <button type="button" @click="put(c.source, 'entry')">Übernehmen</button>
                <button type="button" class="quiet" @click="back">Zurück</button>
              </template>
              <button
                v-else
                type="button"
                class="quiet"
                :data-source="c.source"
                :aria-label="`${c.title} (${[c.year, c.shop].filter(Boolean).join(', ')}) wählen`"
                @click="choose(c.source)"
              >
                Wählen
              </button>
              <a :href="c.address" target="_blank" rel="noopener noreferrer" :aria-label="`${c.title} bei ${c.shop} ansehen`">Ansehen</a>
            </div>
          </div>
        </li>
      </ul>

      <form class="link" role="search" @submit.prevent="search">
        <label>
          Titel oder Adresse bei Steam, GOG oder Wikipedia
          <input v-model="query" placeholder="Titel oder Adresse bei Steam, GOG oder Wikipedia" maxlength="200" />
        </label>
        <button class="quiet">Suchen</button>
      </form>
      <p v-if="searching" role="status">Wird gesucht …</p>
      <p v-if="searchError" class="error" role="alert">{{ searchError }}</p>

      <p v-if="!place && saving.busy.value" role="status">Bilder und Texte werden geladen …</p>
      <p v-if="!place && saving.error.value" class="error" role="alert">{{ saving.error.value }}</p>
      <div class="actions">
        <button type="button" class="quiet" @click="put(null, 'none')">Kein Eintrag</button>
        <button v-if="match.state === 'manual' || match.state === 'none'" type="button" class="quiet" @click="put(null, 'auto')">
          Automatisch suchen
        </button>
        <button type="button" class="quiet" @click="emit('cancel')">Abbrechen</button>
      </div>
      <small>Bei „Kein Eintrag“ sucht Archieve für dieses Spiel nichts mehr.</small>
    </fieldset>
  </section>
</template>
