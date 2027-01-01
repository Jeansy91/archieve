<script setup lang="ts">
import { computed, defineAsyncComponent, onMounted, ref } from "vue";
import { extraAddress, previewAddress, type ExtraFile } from "./lib/api";

// Large, and most visits do not need it.
const PdfPages = defineAsyncComponent(() => import("./PdfPages.vue"));

const props = defineProps<{ id: string; files: ExtraFile[]; /** About a download. */ note: string }>();
const index = defineModel<number>("index", { required: true });
const emit = defineEmits<{ close: []; download: [ExtraFile] }>();

const dialog = ref<HTMLDialogElement | null>(null);
onMounted(() => dialog.value?.showModal());

const file = computed(() => props.files[index.value]!);
const broken = ref("");

function step(by: number) {
  if (props.files[index.value + by]) index.value += by;
}
function onKey(event: KeyboardEvent) {
  // The arrows belong to the video or the page while one of them has the focus.
  if ((event.target as HTMLElement).closest("video, .pages")) return;
  if (event.key === "ArrowLeft") step(-1);
  if (event.key === "ArrowRight") step(1);
}
</script>

<template>
  <dialog ref="dialog" class="viewer" :aria-label="file.name" @close="emit('close')" @keydown="onKey">
    <header>
      <strong>{{ file.name }}</strong>
      <small v-if="files.length > 1">{{ index + 1 }} von {{ files.length }}</small>
      <small v-if="note" role="status">{{ note }}</small>
      <div class="actions">
        <template v-if="files.length > 1">
          <button class="quiet" :disabled="index === 0" aria-label="Zurück" @click="step(-1)">←</button>
          <button class="quiet" :disabled="index === files.length - 1" aria-label="Weiter" @click="step(1)">→</button>
        </template>
        <button class="quiet" @click="emit('download', file)">Herunterladen</button>
        <button @click="dialog?.close()">Schließen</button>
      </div>
    </header>
    <div :key="file.path" class="stage">
      <p v-if="broken === file.path" role="alert">Diese Datei lässt sich nicht anzeigen. Lade sie herunter, um sie zu öffnen.</p>
      <img v-else-if="file.view === 'image'" :src="previewAddress(id, file, true)" :alt="file.name" @error="broken = file.path" />
      <video v-else-if="file.view === 'video'" :src="extraAddress(id, file)" controls autoplay @error="broken = file.path"></video>
      <PdfPages v-else :id="id" :file="file" @failed="broken = file.path" />
    </div>
  </dialog>
</template>
