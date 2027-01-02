<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, reactive, ref, useTemplateRef, watch } from "vue";
import { onBeforeRouteLeave, useRouter } from "vue-router";
import MatchEntries from "../MatchEntries.vue";
import MatchParts from "../MatchParts.vue";
import StatusNote from "../StatusNote.vue";
import { useAction } from "../lib/action";
import { api, type Candidate, type Candidates, type GameMatch, type GamePage, type MatchChange, type PictureKind } from "../lib/api";
import { loadManage } from "../lib/manage";
import {
  assignmentFor, entryOf, initialEntries, matchVisit, maxEntries, pictureKindList, picturesOf, sameList, type PictureOffer,
} from "../lib/matching";
import { usePreviews } from "../lib/previews";

const props = defineProps<{ id: string }>();
const router = useRouter();

const loading = useAction();
const saving = useAction();
const game = ref<GamePage | null>(null);
const match = ref<GameMatch | null>(null);
/** The newest search, null before the first one. */
const found = ref<Candidates | null>(null);
const candidates = computed(() => (found.value ?? match.value)?.candidates ?? []);

/** In the order of marking. */
const marked = ref<Candidate[]>([]);
const markedSources = computed(() => marked.value.map((c) => c.source));
/** Stay at the top of the list, so that nothing moves while marking. */
const pinned = ref<Candidate[]>([]);
const listed = computed(() => {
  const top = new Set(pinned.value.map((c) => c.source));
  return [...pinned.value, ...candidates.value.filter((c) => !top.has(c.source))];
});

function toggle(entry: Candidate) {
  const index = markedSources.value.indexOf(entry.source);
  if (index >= 0) marked.value.splice(index, 1);
  else if (marked.value.length < maxEntries) marked.value.push(entry);
}

function searched(answer: Candidates) {
  const unique = new Map([...pinned.value, ...marked.value].map((c) => [c.source, c]));
  pinned.value = [...unique.values()];
  found.value = answer;
}

const previews = usePreviews(props.id);
watch(markedSources, (now, before) => {
  before.filter((source) => !now.includes(source)).forEach(previews.drop);
  now.forEach(previews.load);
});

/** What the marked entries offer, each picture once, those of SteamGridDB first, as the automatic choice takes them. */
const offers = computed(() => {
  const all: Record<PictureKind, Map<string, PictureOffer>> = { cover: new Map(), banner: new Map(), logo: new Map(), screenshots: new Map() };
  const found = markedSources.value.flatMap((source) => previews.states.get(source)?.data?.pictures ?? []);
  found.sort((a, b) => Number(b.shop === "SteamGridDB") - Number(a.shop === "SteamGridDB"));
  for (const p of found) if (!all[p.kind].has(p.id)) all[p.kind].set(p.id, p);
  return all;
});
/** Every marked entry has answered, and completely. */
const complete = computed(() =>
  markedSources.value.every((source) => {
    const state = previews.states.get(source);
    return !!state?.data && !state.busy && !state.error && !state.data.problem;
  }),
);

/** The entry chosen for the text, null as long as nobody chose. */
const textChoice = ref<string | null>(null);
/** Ids chosen by hand. Those of unmarked entries stay here, in case they are marked again. */
const selected = reactive<Record<PictureKind, string[]>>({ cover: [], banner: [], logo: [], screenshots: [] });

const state = (kind: PictureKind) => match.value!.pictureKinds.find((k) => k.kind === kind)!;
const unmarked = (id: string) => {
  const entry = entryOf(id);
  return !!entry && !markedSources.value.includes(entry);
};
/** Not offered by anybody anymore. Only sure once everything has answered. */
const vanished = (kind: PictureKind, id: string) => complete.value && !unmarked(id) && !offers.value[kind].has(id);
const chosenOf = (kind: PictureKind, limit: number) =>
  selected[kind].filter((id) => !unmarked(id) && !vanished(kind, id)).slice(0, limit);
const chosen = computed(
  () => Object.fromEntries(pictureKindList.map((k) => [k.kind, chosenOf(k.kind, k.limit)])) as Record<PictureKind, string[]>,
);

const current = computed(() => ({
  texts: match.value?.texts.map((c) => c.source) ?? [],
  pictures: match.value?.pictures.map((c) => c.source) ?? [],
}));
const assignment = computed(() => assignmentFor(current.value, markedSources.value, textChoice.value));
/** The lists as they are, in the same form as those to send. */
const unchanged = computed(() => {
  const known = [...new Set([...current.value.texts, ...current.value.pictures])];
  return assignmentFor(current.value, known, null);
});
const entriesChange = computed(
  () => !sameList(assignment.value.texts, unchanged.value.texts) || !sameList(assignment.value.pictures, unchanged.value.pictures),
);
const picturesChange = computed(() => !sameList(picturesOf(assignment.value), picturesOf(current.value)));

/** What is to send per kind. A missing kind stays as it is. */
const picks = computed(() => {
  const all: NonNullable<MatchChange["picks"]> = {};
  for (const { kind } of pictureKindList) {
    const { state: folder, picked } = state(kind);
    if (folder === "own") continue;
    const now = chosen.value[kind];
    const before = picked.filter((id) => !vanished(kind, id));
    if (!sameList(now, before) || (!selected[kind].length && picked.length)) all[kind] = now;
  }
  return all;
});

/** Kinds whose files in the folder could be replaced, although they might be the user's. */
const affected = computed(() =>
  !marked.value.length || !match.value
    ? []
    : pictureKindList.filter((k) => state(k.kind).state === "unknown" && (picturesChange.value || picks.value[k.kind])),
);
const replace = ref(false);
const required = computed(() => affected.value.filter((k) => picks.value[k.kind]?.length));
const names = (kinds: { title: string }[]) => new Intl.ListFormat("de").format(kinds.map((k) => k.title));

const shops = computed(() => new Intl.ListFormat("de").format([...new Set(marked.value.map((c) => c.shop))]));
const summary = computed(() => {
  if (!marked.value.length) return "Nichts markiert: Archieve sucht für dieses Spiel nichts mehr.";
  const own = [
    ...(textChoice.value && markedSources.value.includes(textChoice.value) ? ["Text"] : []),
    ...pictureKindList.filter((k) => chosen.value[k.kind].length).map((k) => k.title),
  ];
  return `Zugeordnet: ${shops.value}. Selbst gewählt: ${own.join(", ") || "nichts"}.`;
});

/** The request for what was chosen, null if there is nothing to tell the server. */
function change(): MatchChange | null {
  const { state: was } = match.value!;
  if (!marked.value.length) return was === "none" ? null : { source: null, mode: "none", replacePictures: false };
  const hasPicks = Object.keys(picks.value).length > 0;
  // Saving an unsure match as it is confirms it.
  const mode = was === "unsure" || entriesChange.value ? "entries" : hasPicks ? "pictures" : null;
  if (!mode) return null;
  const allowed = replace.value && affected.value.length > 0;
  return {
    source: null,
    mode,
    ...(mode === "entries" ? assignment.value : current.value),
    replacePictures: allowed && picturesChange.value,
    ...(hasPicks && { picks: picks.value }),
    ...(allowed && !picturesChange.value && { replace: affected.value.map((k) => k.kind) }),
  };
}

// Only whoever is still here is taken back.
let isGone = false;
onUnmounted(() => (isGone = true));
function leave() {
  if (window.history.state?.back) router.back();
  else router.replace({ name: "admin-game", params: { id: props.id } });
}
onBeforeRouteLeave((to) => {
  if (to.name !== "admin-games" && to.name !== "admin-game") matchVisit.value = null;
});

const asked = ref(false);
const replaceBox = useTemplateRef("replaceBox");
const applyButton = useTemplateRef("applyButton");
const missing = computed(() => asked.value && !replace.value && required.value.length > 0);

function done() {
  const title = game.value!.title;
  matchVisit.value = { ...(matchVisit.value?.id === props.id && matchVisit.value), id: props.id, savedTitle: title };
  leave();
}

async function send(body: MatchChange) {
  await saving.run(async () => {
    await api.setMatch(props.id, body);
    // The page one goes back to shows the new state at once.
    await loadManage();
    if (!isGone) done();
  });
  // Disabling the buttons took the focus away.
  if (saving.error.value) {
    await nextTick();
    applyButton.value?.focus();
  }
}

async function apply() {
  asked.value = true;
  if (missing.value) {
    // The message makes the bar higher, which must not cover the box.
    await nextTick();
    replaceBox.value?.focus({ preventScroll: true });
    replaceBox.value?.scrollIntoView({ block: "center" });
    return;
  }
  const body = change();
  if (body) send(body);
  else leave();
}
const automatic = () => send({ source: null, mode: "auto", replacePictures: false });

function onKey(event: KeyboardEvent) {
  // Esc closes a large picture or the menu first.
  if (event.key !== "Escape" || event.defaultPrevented || saving.busy.value) return;
  if (!(event.target as HTMLElement).closest?.("dialog, .topbar")) leave();
}

// The bar at the lower edge stays above the music.
const playerHeight = ref(0);
const playerObserver = new ResizeObserver(([entry]) => (playerHeight.value = (entry!.target as HTMLElement).offsetHeight));

const heading = useTemplateRef("heading");
const load = () =>
  loading.run(async () => {
    const [page, answer] = await Promise.all([api.game(props.id), api.match(props.id)]);
    game.value = page;
    match.value = answer;
    for (const k of answer.pictureKinds) selected[k.kind] = [...k.picked];
    const initial = initialEntries(answer);
    pinned.value = [...initial];
    marked.value = initial;
    await nextTick();
    heading.value?.focus();
  });

onMounted(() => {
  addEventListener("keydown", onKey);
  const player = document.querySelector(".player");
  if (player) playerObserver.observe(player);
  load();
});
onUnmounted(() => {
  removeEventListener("keydown", onKey);
  playerObserver.disconnect();
});
</script>

<template>
  <main class="page match-page" :style="{ '--player': `${playerHeight}px` }">
    <template v-if="!match || !game">
      <StatusNote v-if="loading.busy.value" kind="loading" large>Einträge werden gesucht …</StatusNote>
      <StatusNote v-else kind="error" large>
        {{ loading.error.value }}
        <template #actions>
          <button type="button" class="quiet" @click="load">Noch einmal versuchen</button>
          <button type="button" class="quiet" @click="leave">Abbrechen</button>
        </template>
      </StatusNote>
    </template>

    <template v-else>
      <header class="match-head">
        <h1 ref="heading" tabindex="-1">{{ game.title }}</h1>
        <small>{{ game.year ? `${game.year}, ` : "" }}Ordner: {{ match.folder }}</small>
      </header>

      <fieldset :disabled="saving.busy.value">
        <MatchEntries
          :id="id"
          :entries="listed"
          :marked="markedSources"
          :term="match.searchTerm"
          :problem="(found ?? match).problem"
          :can-search-automatically="match.state === 'manual' || match.state === 'none'"
          @toggle="toggle"
          @found="searched"
          @automatic="automatic"
        />
        <MatchParts
          v-model:text="textChoice"
          :marked="marked"
          :states="previews.states"
          :offers="offers"
          :selected="selected"
          :chosen="chosen"
          :kinds="match.pictureKinds"
          :lead="assignment.texts[0] ?? null"
          :own-text="match.ownText"
          :entries-changed="picturesChange"
          @retry="previews.retry"
          @select="(kind, ids) => (selected[kind] = ids)"
        />

        <label v-if="affected.length" class="check">
          <input ref="replaceBox" v-model="replace" type="checkbox" />
          Auch {{ names(affected) }} im Ordner ersetzen, wo Archieve nicht weiß, ob die Bilder von dir sind
        </label>

        <div class="apply-bar">
          <div>
            <p aria-live="polite">{{ summary }}</p>
            <StatusNote v-if="missing" kind="error">
              Archieve weiß nicht, ob das, was im Ordner liegt, von dir ist. Setze den Haken darüber oder nimm die Wahl bei
              {{ names(required) }} zurück.
            </StatusNote>
            <StatusNote v-if="saving.busy.value" kind="loading">Bilder und Texte werden geladen …</StatusNote>
            <StatusNote v-if="saving.error.value" kind="error">{{ saving.error.value }}</StatusNote>
          </div>
          <button ref="applyButton" type="button" @click="apply">Übernehmen</button>
          <button type="button" class="quiet" @click="leave">Abbrechen</button>
        </div>
      </fieldset>
    </template>
  </main>
</template>
