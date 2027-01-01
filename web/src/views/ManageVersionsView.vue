<script setup lang="ts">
import { computed, nextTick, onMounted, ref, useTemplateRef } from "vue";
import StartEntries from "../StartEntries.vue";
import StatusNote from "../StatusNote.vue";
import SystemIcon, { systemNames } from "../SystemIcon.vue";
import { api, ApiError, type GamePage, type GameVersion, type GameVersions, type ManagedGame, type System } from "../lib/api";
import { formatSize } from "../lib/games";
import { session } from "../lib/session";
import { mergeNames, withOrder, withOffer } from "../lib/versions";

const props = defineProps<{ id: string; game: GamePage; entry: ManagedGame | null }>();
const emit = defineEmits<{ changed: [GamePage]; reload: [] }>();

/** As shown, which runs ahead of the server while a change is on its way. */
const content = ref<GameVersions | null>(null);
/** As the server last told. */
let confirmed: GameVersions | null = null;
const error = ref("");

const report = (e: unknown) => {
  if (!(e instanceof ApiError)) throw e;
  if (e.status === 401) session.user = null;
  else error.value = e.message;
};

onMounted(async () => {
  try {
    content.value = confirmed = await api.versions(props.id, true);
  } catch (e) {
    report(e);
  }
});

// Changes are saved one after the other. After a failed one, those that were built on it are dropped.
let chain = Promise.resolve();
let generation = 0;
let sent = 0;
function save(shown: GameVersions | null, request: () => Promise<GameVersions>, affectsReady = false) {
  error.value = "";
  if (shown) content.value = shown;
  const number = ++sent;
  const built = generation;
  chain = chain.then(async () => {
    if (built !== generation) return;
    try {
      confirmed = await request();
      if (number === sent) content.value = confirmed;
      if (affectsReady) emit("reload");
    } catch (e) {
      generation++;
      content.value = confirmed;
      report(e);
    }
  });
  return chain;
}

interface Row {
  key: string;
  /** Null if the name of the file does not tell. Such a row cannot be moved. */
  name: string | null;
  versions: GameVersion[];
}

/** One row per name, because that is what the order on the server is made of. */
const rows = computed<Row[]>(() => {
  const versions = content.value?.versions ?? [];
  const of = (name: string | null) => versions.filter((v) => v.version === name);
  const rows: Row[] = mergeNames(versions).map((name) => ({ key: name, name, versions: of(name) }));
  if (of(null).length) rows.push({ key: "", name: null, versions: of(null) });
  return rows;
});
const names = computed(() => rows.value.flatMap((r) => r.name ?? []));

const filesOf = (v: GameVersion) => {
  const [first, ...updates] = v.packages;
  const file = first || "Dateien im Spieleordner";
  return updates.length ? `${file}, mit Update: ${updates.join(", ")}` : file;
};

function offer(version: GameVersion, isOffered: boolean) {
  const shown = withOffer(content.value!, version, isOffered);
  const hidden = shown.versions.filter((v) => !v.isOffered).map(({ system, version }) => ({ system, version }));
  save(shown, () => api.hideVersions(props.id, hidden), true);
}

function reorder(from: number, to: number) {
  if (to < 0 || to >= names.value.length || from === to) return;
  const order = [...names.value];
  order.splice(to, 0, ...order.splice(from, 1));
  save({ ...withOrder(content.value!, order), isSortedByHand: true }, () => api.sortVersions(props.id, order), true);
}

const list = useTemplateRef("list");
async function move(index: number, by: number) {
  const name = names.value[index]!;
  reorder(index, index + by);
  // The focus follows the version, so that several steps work with the keyboard.
  await nextTick();
  const row = [...(list.value?.children ?? [])].find((li) => (li as HTMLElement).dataset.name === name);
  const buttons = row?.querySelectorAll<HTMLButtonElement>("[data-move]");
  const wanted = buttons?.[by < 0 ? 0 : 1];
  (wanted?.disabled ? buttons?.[by < 0 ? 1 : 0] : wanted)?.focus();
}

async function automatic() {
  await save(null, () => api.sortVersions(props.id, null), true);
  await nextTick();
  // The button is gone.
  if (document.activeElement === document.body) list.value?.querySelector<HTMLElement>("input, [data-move]:enabled")?.focus();
}

const dragged = ref<number | null>(null);
function dragStart(event: DragEvent, index: number) {
  dragged.value = index;
  event.dataTransfer!.effectAllowed = "move";
  // Firefox only drags with data.
  event.dataTransfer!.setData("text/plain", names.value[index]!);
}
function dragOver(event: DragEvent, row: Row) {
  if (dragged.value !== null && row.name !== null) event.preventDefault();
}
function drop(event: DragEvent, index: number) {
  if (dragged.value === null) return;
  event.preventDefault();
  reorder(dragged.value, index);
  dragged.value = null;
}

const offered = computed(() => content.value?.versions.filter((v) => v.isOffered) ?? []);
const hasEditor = computed(() => offered.value.length > 0 || props.game.startEntries.length > 0);
const guess = computed(() => {
  const { state, system, startFile } = props.entry ?? {};
  return state === "clear" && system && startFile ? { system: system as System, path: startFile } : null;
});
const assigned = computed(() => ["sure", "manual", "none"].includes(props.game.match.state ?? ""));
const releases = computed(() => !props.game.isReady && assigned.value);
</script>

<template>
  <StatusNote v-if="error" kind="error" :large="!content">{{ error }}</StatusNote>
  <StatusNote v-if="!content && !error" kind="loading" large>Versionen werden gesucht …</StatusNote>
  <template v-else-if="content">
    <p v-if="entry?.state === 'gog'">Archieve hat den GOG-Installer erkannt. Hier ist nichts einzustellen.</p>
    <p v-else-if="entry?.state === 'unsupported'">
      Lege eine 7z- oder ZIP-Datei oder einen entpackten Ordner dazu und lies den Ordner neu ein.
    </p>

    <section v-if="rows.length" class="block" aria-labelledby="found-versions">
      <div class="head">
        <h2 id="found-versions">Gefundene Versionen</h2>
        <p>
          Die oberste angebotene je System ist die neueste. Ziehe sie in eine andere Reihenfolge oder nimm die Pfeile. Was du
          abwählst, bekommt niemand angeboten.
        </p>
      </div>
      <div v-if="content.isSortedByHand" class="actions">
        <button type="button" class="quiet" @click="automatic">Automatisch sortieren</button>
      </div>
      <ul ref="list" class="versions">
        <li
          v-for="(row, i) in rows"
          :key="row.key"
          :data-name="row.name ?? ''"
          :draggable="row.name !== null && names.length > 1"
          :class="{ off: row.versions.every((v) => !v.isOffered), dragged: dragged === i }"
          @dragstart="dragStart($event, i)"
          @dragover="dragOver($event, row)"
          @drop="drop($event, i)"
          @dragend="dragged = null"
        >
          <span class="grip" aria-hidden="true">⠿</span>
          <div class="version">
            <b>{{ row.name ?? "Ohne Nummer" }}</b>
            <label v-for="v in row.versions" :key="v.system" class="check" :class="{ off: !v.isOffered }">
              <input
                type="checkbox"
                :checked="v.isOffered"
                :aria-label="`${row.name ?? 'Version ohne Nummer'} für ${systemNames[v.system]} anbieten`"
                @change="offer(v, ($event.target as HTMLInputElement).checked)"
              />
              <span>
                <SystemIcon :system="v.system" aria-hidden="true" />
                {{ systemNames[v.system] }}
                <span v-if="v.isNewest" class="tag">Neueste</span>
                <small>{{ filesOf(v) }}, {{ formatSize(v.size) }}</small>
              </span>
            </label>
          </div>
          <div class="moves">
            <template v-if="row.name !== null">
              <button type="button" class="quiet symbol" data-move :disabled="i === 0" :aria-label="`${row.name} nach oben`" @click="move(i, -1)">↑</button>
              <button type="button" class="quiet symbol" data-move :disabled="i === names.length - 1" :aria-label="`${row.name} nach unten`" @click="move(i, 1)">↓</button>
            </template>
          </div>
        </li>
      </ul>
    </section>
    <StatusNote v-else-if="entry?.state !== 'gog' && entry?.state !== 'unsupported'" kind="empty" icon="folder" title="Keine Version gefunden">
      Lege eine 7z- oder ZIP-Datei oder einen entpackten Ordner dazu und lies den Ordner neu ein.
    </StatusNote>

    <StartEntries
      v-if="hasEditor"
      :id="id"
      :game="game"
      :versions="offered"
      :guess="guess"
      :releases="releases"
      @saved="(page) => emit('changed', page)"
    />
  </template>
</template>
