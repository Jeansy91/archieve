<script setup lang="ts">
import { computed, nextTick, onMounted, ref, useTemplateRef, watch } from "vue";
import MatchEntry from "./MatchEntry.vue";
import MatchPreview from "./MatchPreview.vue";
import { useAction } from "./lib/action";
import { api, ApiError, type Candidate, type Candidates, type GameMatch, type GamePage, type MatchChange } from "./lib/api";
import { usePreviews } from "./lib/previews";
import { session } from "./lib/session";

const props = defineProps<{ id: string; title: string; showFolder?: boolean }>();
const emit = defineEmits<{ saved: [GamePage]; cancel: [] }>();

const loading = useAction();
const saving = useAction();
const match = ref<GameMatch | null>(null);
const query = ref("");
/** The newest search, null before the first one. */
const found = ref<Candidates | null>(null);
const candidates = computed(() => (found.value ?? match.value)?.candidates ?? []);
const problem = computed(() => (found.value ?? match.value)?.problem);

/** Texts and pictures are chosen apart, each from up to `limit` entries. */
const separate = ref(false);
const limit = 5;
const kinds = [
  { key: "texts", label: "Texte" },
  { key: "pictures", label: "Bilder" },
] as const;
type Kind = (typeof kinds)[number]["key"];
/** In the order of their priority. */
const chosen = ref<Record<Kind, Candidate[]>>({ texts: [], pictures: [] });
/** Stay at the top of the list, so that nothing moves while choosing. */
const pinned = ref<Candidate[]>([]);
const unique = (entries: Candidate[]) => [...new Map(entries.map((c) => [c.source, c])).values()];
const listed = computed(() => {
  if (!separate.value) return candidates.value;
  const top = new Set(pinned.value.map((c) => c.source));
  return [...pinned.value, ...candidates.value.filter((c) => !top.has(c.source))];
});

// Wikipedia has no pictures.
const hasPictures = (c: Candidate) => c.shop !== "Wikipedia";
/** The texts of the game as it is now, or the guess. */
const currentTexts = computed(() => {
  const { texts = [], current = null } = match.value ?? {};
  return texts.length || !current ? texts : [current];
});
/** The entries whose pictures a choice leads to. */
const picturesOf = (texts: Candidate[], pictures: Candidate[]) => (pictures.length ? pictures : texts.filter(hasPictures));
const sourcesOf = (entries: Candidate[]) => entries.map((c) => c.source);

const assigned = computed(
  () => new Set([match.value?.source, ...sourcesOf([...(match.value?.texts ?? []), ...(match.value?.pictures ?? [])])]),
);
const hasSeparate = computed(() => (match.value?.texts.length ?? 0) > 1 || !!match.value?.pictures.length);

const previews = usePreviews(props.id);
// The shops limit requests, so only likely entries are loaded unasked.
watch(
  () => listed.value.filter((c) => assigned.value.has(c.source) || c.fits).map((c) => c.source),
  (sources) => sources.forEach((source) => previews.states.has(source) || previews.load(source)),
);

const load = () =>
  loading.run(async () => {
    match.value = await api.match(props.id);
    query.value = match.value.searchTerm;
    const pictures = picturesOf(currentTexts.value, match.value.pictures);
    chosen.value = { texts: [...currentTexts.value], pictures: [...pictures] };
    pinned.value = unique([...currentTexts.value, ...pictures]);
    separate.value = hasSeparate.value;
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
    if (number !== searches) return;
    // What is chosen stays in the list, whatever the search finds.
    pinned.value = unique([...pinned.value, ...chosen.value.texts, ...chosen.value.pictures]);
    found.value = answer;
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

const about = (c: Candidate) => `${c.title} (${[c.year, c.shop].filter(Boolean).join(", ")})`;

/** Where an entry is in the order of a kind, -1 if it is not chosen. */
const position = (kind: Kind, source: string) => chosen.value[kind].findIndex((c) => c.source === source);
const numbered = (kind: Kind, label: string, source: string) => {
  const index = position(kind, source);
  return index < 0 || chosen.value[kind].length < 2 ? label : `${label} ${index + 1}`;
};
const full = (kind: Kind) => chosen.value[kind].length >= limit;

function toggle(kind: Kind, entry: Candidate) {
  const list = chosen.value[kind];
  const index = position(kind, entry.source);
  if (index < 0) list.push(entry);
  else list.splice(index, 1);
}

/** The shops in their order, with the title where one shop has several entries. */
const namesOf = (entries: Candidate[]) =>
  entries.map((c) => (entries.filter((e) => e.shop === c.shop).length > 1 ? `${c.title} (${c.shop})` : c.shop)).join(", ");
const summary = computed(() => {
  const { texts, pictures } = chosen.value;
  return `Texte: ${namesOf(texts) || "keine"}. Bilder: ${namesOf(pictures) || "wie die Texte"}.`;
});

const picturesChange = computed(
  () =>
    String(sourcesOf(picturesOf(chosen.value.texts, chosen.value.pictures))) !==
    String(sourcesOf(picturesOf(currentTexts.value, match.value?.pictures ?? []))),
);
const asksApart = computed(() => !!match.value?.unknownPictures && picturesChange.value);
const pictureQuestion = computed(() =>
  match.value?.unknownPictures === 1
    ? "Auch das eine Bild im Ordner ersetzen, bei dem Archieve nicht weiß, ob es von dir ist"
    : `Auch die ${match.value?.unknownPictures} Bilder im Ordner ersetzen, bei denen Archieve nicht weiß, ob sie von dir sind`,
);

function showSeparate() {
  asked.value = null;
  replace.value = false;
  separate.value = true;
  heading.value?.focus();
}

function showSimple() {
  separate.value = false;
  replace.value = false;
  focus(".separate");
}

function apply() {
  send(null, {
    mode: "entries",
    source: null,
    texts: sourcesOf(chosen.value.texts),
    pictures: sourcesOf(chosen.value.pictures),
    replacePictures: asksApart.value && replace.value,
  });
}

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

const put = (source: string | null, mode: "entry" | "none" | "auto") =>
  send(source, { source, mode, replacePictures: mode === "entry" && asked.value === source && replace.value });

async function send(near: string | null, change: MatchChange) {
  const trigger = document.activeElement as HTMLElement | null;
  clicked.value = near;
  await saving.run(async () => emit("saved", await api.setMatch(props.id, change)));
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
      <small v-if="showFolder">Ordner: {{ match.folder }}</small>
      <small>Eigene Texte und eigene Bilder bleiben.</small>
      <p v-if="separate">Wähle, woher Texte und Bilder kommen. Mehrere ergänzen sich, der zuerst gewählte Eintrag geht vor.</p>
      <div class="search">
        <form class="link" role="search" @submit.prevent="search">
          <label>
            Suchbegriff oder Adresse bei Steam, GOG oder Wikipedia
            <input v-model="query" maxlength="200" :aria-describedby="`${id}-search-hint`" />
          </label>
          <button class="quiet">Suchen</button>
        </form>
        <small :id="`${id}-search-hint`">Titel und Ordner des Spiels ändern sich dadurch nicht.</small>
        <p v-if="searching" role="status">Wird gesucht …</p>
        <p v-if="searchError" class="error" role="alert">{{ searchError }}</p>
      </div>
      <p v-if="problem" class="problem" role="alert">{{ problem }}</p>
      <p v-if="!listed.length">Nichts gefunden.</p>
      <ul v-else class="candidates">
        <MatchEntry v-for="c in listed" :key="c.source" :entry="c" :current="assigned.has(c.source)">
          <MatchPreview
            :label="about(c)"
            :state="previews.states.get(c.source)"
            @load="(first) => previews.load(c.source, first)"
          />
          <template v-if="separate">
            <div class="actions">
              <div class="actions choice">
                <template v-for="kind in kinds" :key="kind.key">
                  <button
                    v-if="kind.key === 'texts' || hasPictures(c)"
                    type="button"
                    class="quiet"
                    :aria-pressed="position(kind.key, c.source) >= 0"
                    :aria-label="`${numbered(kind.key, kind.label, c.source)} von ${about(c)}`"
                    :disabled="position(kind.key, c.source) < 0 && full(kind.key)"
                    @click="toggle(kind.key, c)"
                  >
                    {{ numbered(kind.key, kind.label, c.source) }}
                  </button>
                </template>
              </div>
              <a :href="c.address" target="_blank" rel="noopener noreferrer" :aria-label="`${c.title} bei ${c.shop} ansehen`">Ansehen</a>
            </div>
          </template>
          <template v-else>
            <label v-if="asked === c.source" class="check">
              <input v-model="replace" type="checkbox" />
              {{ pictureQuestion }}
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
                :aria-label="`${about(c)} wählen`"
                @click="choose(c.source)"
              >
                Wählen
              </button>
              <a :href="c.address" target="_blank" rel="noopener noreferrer" :aria-label="`${c.title} bei ${c.shop} ansehen`">Ansehen</a>
            </div>
          </template>
        </MatchEntry>
      </ul>

      <div v-if="separate" class="apply">
        <p aria-live="polite"><strong>{{ summary }}</strong></p>
        <small v-if="full('texts') || full('pictures')">Je höchstens {{ limit }} Einträge.</small>
        <label v-if="asksApart" class="check">
          <input v-model="replace" type="checkbox" />
          {{ pictureQuestion }}
        </label>
        <p v-if="!chosen.texts.length">Wähle mindestens einen Eintrag für die Texte.</p>
        <div class="actions">
          <button type="button" :disabled="!chosen.texts.length" @click="apply">Übernehmen</button>
          <button v-if="!hasSeparate" type="button" class="quiet" @click="showSimple">Zurück</button>
        </div>
      </div>

      <p v-if="(separate || !place) && saving.busy.value" role="status">Bilder und Texte werden geladen …</p>
      <p v-if="(separate || !place) && saving.error.value" class="error" role="alert">{{ saving.error.value }}</p>
      <div class="actions">
        <button type="button" class="quiet" @click="put(null, 'none')">Kein Eintrag</button>
        <button v-if="match.state === 'manual' || match.state === 'none'" type="button" class="quiet" @click="put(null, 'auto')">
          Automatisch suchen
        </button>
        <button type="button" class="quiet" @click="emit('cancel')">Abbrechen</button>
        <button v-if="!separate" type="button" class="quiet separate" @click="showSeparate">Texte und Bilder getrennt wählen</button>
      </div>
      <small>Bei „Kein Eintrag“ sucht Archieve für dieses Spiel nichts mehr.</small>
    </fieldset>
  </section>
</template>
