<script setup lang="ts">
import { computed, nextTick, onMounted, ref, useId, useTemplateRef } from "vue";
import ModalDialog from "./ModalDialog.vue";
import { countGames, formatSize } from "./lib/games";
import { installed } from "./lib/installed";
import { drives, loadDrive, nameOf } from "./lib/storage";

/** Chooses the games folder that the games of another one are moved to. */
const props = defineProps<{
  /** Where they are now. */
  folder: string;
  count: number;
  /** Of all of them together, null if that is unknown. */
  size: number | null;
}>();
const emit = defineEmits<{ close: []; move: [folder: string]; add: [] }>();

const group = useId();
const box = useTemplateRef("box");

/** Why nothing can be moved there. Empty if it can. */
function reasonFor(path: string) {
  const drive = drives[path];
  if (drive === undefined) return "Wird geprüft …";
  if (drive === null) return "Nicht erreichbar";
  // On the same drive the client only renames, which takes no space.
  const takesRoom = drive.root !== drives[props.folder]?.root;
  return takesRoom && props.size !== null && drive.free < props.size ? "Zu wenig Platz" : "";
}

const targets = computed(() =>
  installed.folders.filter((f) => f.path !== props.folder).map(({ path }) => ({ path, reason: reasonFor(path) })),
);

const picked = ref("");
/** The one of the user, else the default one, else the first that works. */
const target = computed({
  get: () => {
    const usable = targets.value.filter((t) => !t.reason).map((t) => t.path);
    return [picked.value, installed.folder, usable[0]].find((path) => path && usable.includes(path)) ?? "";
  },
  set: (path) => (picked.value = path),
});

const move = () => target.value && emit("move", target.value);

installed.folders.forEach(({ path }) => loadDrive(path));

onMounted(async () => {
  await nextTick();
  box.value?.querySelector<HTMLElement>("input:checked")?.focus();
});
</script>

<template>
  <ModalDialog :title="count === 1 ? 'Spiel verschieben' : 'Spiele verschieben'" @close="emit('close')">
    <p>
      <strong>{{ countGames(count) }}{{ size === null ? "" : `, ${formatSize(size)}` }}</strong>
    </p>
    <template v-if="targets.length">
      <div ref="box" class="picks" role="radiogroup" aria-label="Ziel">
        <label v-for="t in targets" :key="t.path" class="pick">
          <input v-model="target" type="radio" :name="group" :value="t.path" :disabled="!!t.reason" @keydown.enter.prevent="move" />
          <div>
            <span><strong>{{ nameOf(t.path) }}</strong></span>
            <small v-if="nameOf(t.path) !== t.path">{{ t.path }}</small>
            <small v-if="drives[t.path]">{{ formatSize(drives[t.path]!.free) }} frei von {{ formatSize(drives[t.path]!.total) }}</small>
            <small v-if="t.reason" class="reason">{{ t.reason }}</small>
          </div>
          <svg viewBox="0 0 24 24" aria-hidden="true"><path d="m12 2 3 7 7.5.6-5.7 4.9 1.8 7.5L12 18l-6.6 4 1.8-7.5L1.5 9.6 9 9z" /></svg>
        </label>
      </div>
      <p>{{ count === 1 ? "Das Original wird" : "Die Originale werden" }} erst gelöscht, wenn alles kopiert ist.</p>
    </template>
    <p v-else>
      Zum Verschieben brauchst du {{ installed.folders.length ? "ein zweites Laufwerk" : "ein Laufwerk" }}. Jedes Laufwerk
      kann einen Ordner für Spiele haben.
    </p>
    <template #actions>
      <button class="quiet" @click="emit('close')">Abbrechen</button>
      <button v-if="targets.length" :disabled="!target" @click="move">Verschieben</button>
      <button v-else @click="emit('add')">Laufwerk hinzufügen</button>
    </template>
  </ModalDialog>
</template>
