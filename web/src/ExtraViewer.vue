<script setup lang="ts">
import { listen } from "@tauri-apps/api/event";
import { computed, defineAsyncComponent, onUnmounted, ref, useTemplateRef, watch } from "vue";
import MediaViewer from "./MediaViewer.vue";
import StatusNote from "./StatusNote.vue";
import { extraAddress, previewAddress, type ExtraFile } from "./lib/api";
import { inClient } from "./lib/client";
import { playing } from "./lib/renewal";

// Large, and most visits do not need it.
const PdfPages = defineAsyncComponent(() => import("./PdfPages.vue"));

const props = defineProps<{ id: string; files: ExtraFile[]; /** About a download. */ note: string }>();
const index = defineModel<number>("index", { required: true });
const emit = defineEmits<{ close: []; download: [ExtraFile] }>();

const file = computed(() => props.files[index.value]!);
const broken = ref("");

// A video that is taken off the page does not always say that it stopped.
const stopped = () => playing("video", false);
watch([file, broken], stopped);
onUnmounted(stopped);

// A window of the client that is closed only hides, and a video is not to play on unseen.
const video = useTemplateRef("video");
if (inClient) {
  const unlisten = listen("hidden", () => video.value?.pause());
  onUnmounted(() => void unlisten.then((stop) => stop()));
}
</script>

<template>
  <MediaViewer v-model:index="index" :names="files.map((f) => f.name)" :note="note" @close="emit('close')">
    <template #actions>
      <button class="quiet" @click="emit('download', file)">Herunterladen</button>
    </template>
    <StatusNote v-if="broken === file.path" kind="problem" role="alert">
      Diese Datei lässt sich nicht anzeigen. Lade sie herunter, um sie zu öffnen.
    </StatusNote>
    <img v-else-if="file.view === 'image'" :src="previewAddress(id, file, true)" :alt="file.name" @error="broken = file.path" />
    <video
      v-else-if="file.view === 'video'"
      ref="video"
      :src="extraAddress(id, file)"
      controls
      autoplay
      @play="playing('video', true)"
      @pause="stopped"
      @error="broken = file.path"
    ></video>
    <PdfPages v-else :id="id" :file="file" @failed="broken = file.path" />
  </MediaViewer>
</template>
