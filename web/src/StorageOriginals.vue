<script setup lang="ts">
import { computed, nextTick, onMounted, ref, useTemplateRef, watch } from "vue";
import ModalDialog from "./ModalDialog.vue";
import StatusNote from "./StatusNote.vue";
import { formatDate, useAction } from "./lib/action";
import { api, ApiError, type OriginalItem, type StorageOriginal } from "./lib/api";
import { formatSize } from "./lib/games";
import { session } from "./lib/session";

const props = defineProps<{
  /** Changes when the server has other originals than before. */
  stamp: string;
}>();
/** Something was restored or deleted, so the report is out of date. */
const emit = defineEmits<{ changed: [] }>();

const list = ref<StorageOriginal[] | null>(null);
const loadError = ref("");

// Only the answer of the newest request counts.
let loads = 0;

async function load() {
  const number = ++loads;
  try {
    const found = await api.originals();
    if (number !== loads) return;
    list.value = found;
    loadError.value = "";
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    if (number !== loads) return;
    if (e.status === 401) session.user = null;
    else loadError.value = e.message;
  }
}
onMounted(load);
watch(() => props.stamp, load);

const games = computed(() => {
  const found = new Map<string, { gameId: string; title: string; originals: StorageOriginal[] }>();
  for (const original of list.value ?? []) {
    let game = found.get(original.gameId);
    if (!game) found.set(original.gameId, (game = { gameId: original.gameId, title: original.title, originals: [] }));
    game.originals.push(original);
  }
  return [...found.values()];
});
const total = computed(() => (list.value ?? []).reduce((sum, o) => sum + o.size, 0));
const countText = (count: number) => (count === 1 ? "1 Original" : `${count} Originale`);

const { busy, error, run } = useAction();
const done = ref("");
const failures = ref<string[]>([]);
const top = useTemplateRef("top");

function reset() {
  done.value = "";
  failures.value = [];
}

function show(found: StorageOriginal[]) {
  // A list that is still on its way is older.
  loads++;
  list.value = found;
  loadError.value = "";
}

async function act(work: () => Promise<void>) {
  if (busy.value) return;
  reset();
  await run(work);
  emit("changed");
  // The server may have done a part of it.
  if (error.value) await load();
  await nextTick();
  if (!document.activeElement || document.activeElement === document.body) top.value?.focus();
}

const restore = (original: StorageOriginal) =>
  act(async () => {
    show(await api.restoreOriginal(original));
    done.value = `${original.title}: ${original.name} ist zurück.`;
  });

/** What waits to be confirmed. */
const doomed = ref<StorageOriginal[] | null>(null);
const doomedSize = computed(() => (doomed.value ?? []).reduce((sum, o) => sum + o.size, 0));

function ask(originals: StorageOriginal[]) {
  if (!busy.value) doomed.value = originals;
}

function remove() {
  const items: OriginalItem[] = doomed.value!.map(({ gameId, name }) => ({ gameId, name }));
  const titles = new Map(doomed.value!.map((o) => [o.gameId, o.title]));
  doomed.value = null;
  return act(async () => {
    let deleted = 0;
    for (let i = 0; i < items.length; i += 1000) {
      const part = items.slice(i, i + 1000);
      const result = await api.deleteOriginals(part);
      show(result.originals);
      deleted += part.length - result.failed.length;
      failures.value = [...failures.value, ...result.failed.map((f) => `${titles.get(f.gameId)}, ${f.name}: ${f.message}`)];
    }
    if (deleted) done.value = `${countText(deleted)} gelöscht.`;
  });
}
</script>

<template>
  <section class="block originals" aria-labelledby="originals-heading">
    <h2 id="originals-heading" ref="top" tabindex="-1">Originale</h2>
    <StatusNote v-if="loadError" kind="error">
      {{ loadError }}
      <template #actions><button type="button" class="quiet" @click="load">Noch einmal laden</button></template>
    </StatusNote>
    <StatusNote v-if="!list && !loadError" kind="loading">Wird geladen …</StatusNote>
    <StatusNote v-if="busy" kind="loading">Einen Moment …</StatusNote>
    <StatusNote v-if="done" kind="success">{{ done }}</StatusNote>
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
    <StatusNote v-if="failures.length" kind="error">
      <span class="failures" role="list">
        <span v-for="f in failures" :key="f" role="listitem">{{ f }}</span>
      </span>
    </StatusNote>
    <StatusNote v-if="list && !list.length" kind="empty" large>
      Hier erscheinen die vollständigen Versionen, die Archieve beim Umwandeln durch Updates ersetzt hat. Sie bleiben, bis du
      sie löschst.
    </StatusNote>
    <template v-if="list?.length">
      <div class="bulk">
        <div class="head">
          <p>{{ countText(list.length) }}, zusammen {{ formatSize(total) }}</p>
          <small>„Zurückholen“ bringt die vollständige Version wieder und entfernt das Update.</small>
        </div>
        <button type="button" class="quiet" :aria-disabled="busy" @click="ask(list)">Alle löschen</button>
      </div>
      <div v-for="game in games" :key="game.gameId" class="original-game">
        <h3>{{ game.title }}</h3>
        <ul>
          <li v-for="o in game.originals" :key="o.name">
            <div class="name">
              <b>{{ o.name }}</b>
              <small>{{ formatSize(o.size) }}, ersetzt am {{ formatDate(o.movedAt) }}</small>
              <small v-if="o.replacedBy">Ersetzt durch {{ o.replacedBy }}</small>
              <small v-if="!o.canRestore">Lässt sich nicht zurückholen.</small>
            </div>
            <div class="actions">
              <button
                v-if="o.canRestore"
                type="button"
                class="quiet"
                :aria-label="`Zurückholen: ${o.title}, ${o.name}`"
                :aria-disabled="busy"
                @click="restore(o)"
              >
                Zurückholen
              </button>
              <button type="button" class="quiet" :aria-label="`Löschen: ${o.title}, ${o.name}`" :aria-disabled="busy" @click="ask([o])">
                Löschen
              </button>
            </div>
          </li>
        </ul>
      </div>
    </template>

    <ModalDialog v-if="doomed" :title="doomed.length === 1 ? 'Original löschen?' : 'Alle Originale löschen?'" @close="doomed = null">
      <p v-if="doomed.length === 1">
        {{ doomed[0]!.title }}: {{ doomed[0]!.name }} ({{ formatSize(doomedSize) }}) wird gelöscht.
      </p>
      <p v-else>{{ countText(doomed.length) }} mit zusammen {{ formatSize(doomedSize) }} werden gelöscht.</p>
      <p>Das lässt sich nicht rückgängig machen.</p>
      <template #actions>
        <button type="button" class="quiet" @click="doomed = null">Abbrechen</button>
        <button type="button" @click="remove">Löschen</button>
      </template>
    </ModalDialog>
  </section>
</template>
