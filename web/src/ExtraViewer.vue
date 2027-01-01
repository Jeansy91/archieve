<script setup lang="ts">
import { computed, defineAsyncComponent, ref } from "vue";
import MediaViewer from "./MediaViewer.vue";
import { extraAddress, previewAddress, type ExtraFile } from "./lib/api";

// Large, and most visits do not need it.
const PdfPages = defineAsyncComponent(() => import("./PdfPages.vue"));

const props = defineProps<{ id: string; files: ExtraFile[]; /** About a download. */ note: string }>();
const index = defineModel<number>("index", { required: true });
const emit = defineEmits<{ close: []; download: [ExtraFile] }>();

const file = computed(() => props.files[index.value]!);
const broken = ref("");
</script>

<template>
  <MediaViewer v-model:index="index" :names="files.map((f) => f.name)" :note="note" @close="emit('close')">
    <template #actions>
      <button class="quiet" @click="emit('download', file)">Herunterladen</button>
    </template>
    <p v-if="broken === file.path" role="alert">Diese Datei lässt sich nicht anzeigen. Lade sie herunter, um sie zu öffnen.</p>
    <img v-else-if="file.view === 'image'" :src="previewAddress(id, file, true)" :alt="file.name" @error="broken = file.path" />
    <video v-else-if="file.view === 'video'" :src="extraAddress(id, file)" controls autoplay @error="broken = file.path"></video>
    <PdfPages v-else :id="id" :file="file" @failed="broken = file.path" />
  </MediaViewer>
</template>
