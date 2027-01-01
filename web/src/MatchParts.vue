<script setup lang="ts">
import { computed, reactive, ref, useTemplateRef } from "vue";
import MatchPictures from "./MatchPictures.vue";
import MatchText from "./MatchText.vue";
import StatusNote from "./StatusNote.vue";
import type { Candidate, PictureKind, PictureState } from "./lib/api";
import { pictureKindList, type PictureOffer } from "./lib/matching";
import type { PreviewState } from "./lib/previews";

/** "What should Archieve take from the marked entries?": the text and the four kinds of pictures. */
const props = defineProps<{
  marked: Candidate[];
  states: Map<string, PreviewState>;
  offers: Record<PictureKind, Map<string, PictureOffer>>;
  /** All ids chosen by hand, and those of them that count. */
  selected: Record<PictureKind, string[]>;
  chosen: Record<PictureKind, string[]>;
  kinds: PictureState[];
  /** The entry the text comes from. */
  lead: string | null;
  ownText: boolean;
  /** The pictures will come from other entries than now. */
  entriesChanged: boolean;
}>();
const emit = defineEmits<{ retry: [source: string]; select: [kind: PictureKind, ids: string[]] }>();
const text = defineModel<string | null>("text", { required: true });

type Part = PictureKind | "text";

const parts = useTemplateRef("parts");
/** Two columns: one part is always open. */
const isWide = () => getComputedStyle(parts.value!).gridTemplateColumns.split(" ").length > 1;
// Decided once: on wide pages the text is open from the start, on narrow ones all are folded.
const open = ref<Part | null>(matchMedia("(min-width: 55rem)").matches ? "text" : null);
const toggle = (part: Part) => (open.value = open.value === part && !isWide() ? null : part);

const state = (kind: PictureKind) => props.kinds.find((k) => k.kind === kind)!;
const loading = computed(() => props.marked.some((c) => props.states.get(c.source)?.busy));
/** Entries that are loading or have something to tell. */
const news = computed(() =>
  props.marked
    .map((entry) => ({ entry, state: props.states.get(entry.source) }))
    .filter(({ state }) => state && (state.busy || state.error || state.data?.problem)),
);

const heading = useTemplateRef("heading");
function retry(source: string) {
  // The button is gone while it loads.
  heading.value?.focus();
  emit("retry", source);
}

const list = new Intl.ListFormat("de");
const broken = reactive(new Set<string>());

const rows = computed(() => {
  const leading = props.marked.find((c) => c.source === props.lead);
  const textRow = { part: "text" as Part, title: "Text", image: "", status: leading ? `Von ${leading.shop}` : "Nichts markiert" };
  const pictureRows = pictureKindList.map(({ kind, title }) => {
    const { state: folder, current } = state(kind);
    const offers = props.offers[kind];
    const ids = props.chosen[kind];
    // What the game has stays on show, unless it is going to change.
    const now = !props.entriesChanged || folder === "own" ? current.find((a) => !broken.has(a)) : undefined;
    const first = [...offers.values()].find((o) => !broken.has(o.preview));
    let image = now ?? first?.preview ?? "";
    let status: string;
    if (folder === "own") status = kind === "screenshots" ? "Eigene Bilder bleiben" : "Eigenes Bild bleibt";
    else if (ids.length) {
      const shops = list.format([...new Set(ids.flatMap((id) => offers.get(id)?.shop ?? []))]);
      const count = kind === "screenshots" ? `${ids.length} gewählt` : "Gewählt";
      status = [count, shops].filter(Boolean).join(", ");
      image = offers.get(ids[0]!)?.preview ?? image;
    } else if (now || offers.size) status = "Automatisch";
    else status = loading.value ? "Wird geladen …" : "Nichts gefunden";
    return { part: kind as Part, title, image, status };
  });
  return [textRow, ...pictureRows];
});

const noSteamGrid = computed(
  () =>
    props.marked.length > 0 &&
    props.marked.every((c) => props.states.get(c.source)?.data && !props.states.get(c.source)!.busy) &&
    !Object.values(props.offers).some((o) => [...o.values()].some((p) => p.shop === "SteamGridDB")),
);
</script>

<template>
  <section class="match-step" aria-labelledby="parts-title">
    <div>
      <h2 id="parts-title" ref="heading" tabindex="-1">Was soll Archieve davon nehmen?</h2>
      <p>Ohne deine Wahl nimmt Archieve das Beste aus den markierten Einträgen.</p>
    </div>

    <ul v-if="news.length" class="entry-news">
      <li v-for="{ entry, state: s } in news" :key="entry.source">
        <StatusNote v-if="s!.busy" kind="loading">{{ entry.title }} ({{ entry.shop }}) wird geladen …</StatusNote>
        <template v-else>
          <StatusNote :kind="s!.error ? 'error' : 'problem'" role="alert">
            {{ entry.title }} ({{ entry.shop }}): {{ s!.error ?? s!.data!.problem }}
          </StatusNote>
          <button
            type="button"
            class="quiet"
            :aria-label="`Noch einmal versuchen: ${entry.title} (${entry.shop})`"
            @click="retry(entry.source)"
          >
            Noch einmal versuchen
          </button>
        </template>
      </li>
    </ul>

    <div class="parts-box">
      <div ref="parts" class="parts">
        <template v-for="row in rows" :key="row.part">
          <button
            :id="`part-${row.part}`"
            type="button"
            class="accordion part"
            :aria-expanded="open === row.part"
            :aria-controls="open === row.part ? `panel-${row.part}` : undefined"
            @click="toggle(row.part)"
          >
            <span class="thumb" :data-kind="row.part">
              <svg v-if="row.part === 'text'" class="lines" viewBox="0 0 24 24" aria-hidden="true">
                <path d="M3 5h18M3 10h18M3 15h18M3 20h11" />
              </svg>
              <img v-else-if="row.image" :src="row.image" alt="" @error="broken.add(row.image)" />
            </span>
            <span class="part-name">
              <strong>{{ row.title }}</strong>
              <small>{{ row.status }}</small>
            </span>
            <svg class="arrow" viewBox="0 0 24 24" aria-hidden="true"><path d="m6 9.5 6 6 6-6" /></svg>
          </button>
          <div v-if="open === row.part" :id="`panel-${row.part}`" class="part-panel" role="region" :aria-labelledby="`part-${row.part}`">
            <StatusNote v-if="!marked.length" kind="empty">Markiere oben zuerst einen Eintrag.</StatusNote>
            <template v-else-if="row.part === 'text'">
              <StatusNote v-if="ownText" kind="problem">Deine eigene Beschreibung gilt weiter.</StatusNote>
              <p v-if="marked.length > 1">Die anderen Einträge ergänzen den gewählten Text.</p>
              <MatchText
                v-for="entry in marked"
                :key="entry.source"
                :entry="entry"
                :state="states.get(entry.source)"
                :chosen="lead === entry.source"
                @choose="text = entry.source"
              />
            </template>
            <MatchPictures
              v-else
              :key="row.part"
              :kind="row.part"
              :offers="offers[row.part]"
              :selected="selected[row.part]"
              :chosen="chosen[row.part]"
              :own="state(row.part).state === 'own'"
              :loading="loading"
              @select="(ids) => emit('select', row.part as PictureKind, ids)"
            />
          </div>
        </template>
      </div>
    </div>

    <small v-if="noSteamGrid">
      Mehr Auswahl gibt es mit einem Schlüssel für SteamGridDB. Wie du ihn einträgst, steht in der Anleitung unter „Cover“.
    </small>
  </section>
</template>
