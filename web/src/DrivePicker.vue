<script setup lang="ts">
import { computed, nextTick, onMounted, ref, useId, useTemplateRef, watch } from "vue";
import MediaIcon from "./MediaIcon.vue";
import StatusNote from "./StatusNote.vue";
import { useAction } from "./lib/action";
import { told } from "./lib/api";
import { client, type Drive } from "./lib/client";
import { formatSize } from "./lib/games";
import { system } from "./lib/installed";

/** Chooses one of the drives without a games folder, and the folder on it. */
defineProps<{ disabled?: boolean }>();
/** Enter on a drive. */
const emit = defineEmits<{ confirm: [] }>();
/** The chosen folder, "" if there is none. */
const model = defineModel<string>({ required: true });
/** While the system's folder dialog is open. */
const picking = defineModel<boolean>("picking");

const group = useId();
const box = useTemplateRef("box");
const drives = ref<Drive[] | null>(null);
const selected = ref("");
/** Folders the user picked instead of the suggested ones, per drive. */
const chosen = ref<Record<string, string>>({});

const drive = computed(() => drives.value?.find((d) => d.root === selected.value));
const folder = computed(() => (drive.value ? (chosen.value[drive.value.root] ?? drive.value.folder) : ""));

const search = useAction();
const load = () =>
  search.run(async () => {
    pick.error.value = "";
    drives.value = null;
    const found = await told(client.freeDrives());
    drives.value = found;
    if (!found.some((d) => d.root === selected.value))
      selected.value = [...found].sort((a, b) => b.free - a.free)[0]?.root ?? "";
  });
const searched = ref(false);
watch(folder, (value) => (model.value = value), { immediate: true });

const pick = useAction();
watch(selected, () => (pick.error.value = ""));
async function other() {
  const { root } = drive.value!;
  const button = document.activeElement as HTMLElement | null;
  picking.value = true;
  await pick.run(async () => {
    const found = await told(client.pickFolder(root));
    if (found !== null) chosen.value[root] = found;
  });
  picking.value = false;
  await nextTick();
  button?.focus();
}

onMounted(async () => {
  await nextTick();
  const before = document.activeElement;
  await load();
  searched.value = true;
  await nextTick();
  // The dialog could only focus a way out so far. Whoever has moved on since stays there.
  const now = document.activeElement;
  if (now === document.body || (now === before && !now?.closest(".modal-body")))
    box.value?.querySelector<HTMLElement>("input:checked")?.focus();
});

const countText = computed(() => {
  const count = drives.value?.length;
  if (!count) return "";
  return count === 1 ? "1 freies Laufwerk" : `${count} freie Laufwerke`;
});

const rootText = (root: string) => (system === "windows" ? root.replace(/\\$/, "") : root);
const used = ({ free, total }: Drive) => (total ? Math.floor((1 - free / total) * 100) : 0);
</script>

<template>
  <div ref="box" class="drive-picker">
    <div class="drive-row">
      <small>{{ countText }}</small>
      <!-- Stays while searching again, so that it keeps the focus. -->
      <button v-if="searched" type="button" class="text" :aria-disabled="search.busy.value" :disabled="disabled" @click="load">
        <MediaIcon name="update" />Neu suchen
      </button>
    </div>
    <StatusNote v-if="search.busy.value" kind="loading">Laufwerke werden gesucht …</StatusNote>
    <StatusNote v-else-if="search.error.value" kind="error">{{ search.error.value }}</StatusNote>
    <template v-else-if="drives?.length">
      <div class="picks" role="radiogroup" aria-label="Laufwerk">
        <label v-for="d in drives" :key="d.root" class="pick">
          <input
            v-model="selected"
            type="radio"
            :name="group"
            :value="d.root"
            :disabled="disabled"
            @keydown.enter.prevent="emit('confirm')"
          />
          <div>
            <span><strong>{{ rootText(d.root) }}</strong> {{ d.name }}</span>
            <small>{{ formatSize(d.free) }} frei von {{ formatSize(d.total) }} · {{ used(d) }} % belegt</small>
            <div class="done" aria-hidden="true"><div :style="{ width: `${used(d)}%` }" /></div>
          </div>
          <svg viewBox="0 0 24 24" aria-hidden="true"><path d="m12 2 3 7 7.5.6-5.7 4.9 1.8 7.5L12 18l-6.6 4 1.8-7.5L1.5 9.6 9 9z" /></svg>
        </label>
      </div>
      <div class="drive-row">
        <div>
          <small>Ordner</small>
          <strong>{{ folder }}</strong>
        </div>
        <button v-if="drive" type="button" class="text" aria-label="Ordner ändern" :disabled="disabled" @click="other">Ändern</button>
      </div>
      <StatusNote v-if="pick.error.value" kind="error">{{ pick.error.value }}</StatusNote>
    </template>
    <StatusNote v-else-if="drives" kind="empty" icon="folder">
      Alle Laufwerke haben schon einen Ordner. Ein Netzlaufwerk erscheint hier, sobald es in Windows verbunden ist.
    </StatusNote>
  </div>
</template>
