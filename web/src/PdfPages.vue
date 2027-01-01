<script setup lang="ts">
import "pdfjs-dist/legacy/web/pdf_viewer.css";
import { EventBus, PDFLinkService, PDFViewer } from "pdfjs-dist/legacy/web/pdf_viewer.mjs";
import type { PDFDocumentLoadingTask } from "pdfjs-dist/legacy/build/pdf.mjs";
import { onBeforeUnmount, onMounted, ref, shallowRef } from "vue";
import type { ExtraFile } from "./lib/api";
import { openPdf } from "./lib/pdf";

const props = defineProps<{ id: string; file: ExtraFile }>();
const emit = defineEmits<{ failed: [] }>();

const container = ref<HTMLDivElement | null>(null);
const viewer = shallowRef<PDFViewer | null>(null);
const page = ref(0);
const pages = ref(0);
let loading: PDFDocumentLoadingTask | undefined;
let closed = false;

function fail(e: unknown) {
  // Closing the viewer while loading ends up here too.
  if (closed) return;
  console.warn(e);
  emit("failed");
}

onMounted(async () => {
  const eventBus = new EventBus();
  const linkService = new PDFLinkService({ eventBus, externalLinkTarget: 2 });
  const shown = new PDFViewer({ container: container.value!, eventBus, linkService });
  linkService.setViewer(shown);
  eventBus.on("pagesinit", () => (shown.currentScaleValue = "auto"));
  eventBus.on("pagechanging", (event: { pageNumber: number }) => (page.value = event.pageNumber));
  viewer.value = shown;
  try {
    loading = openPdf(props.id, props.file, fail);
    const file = await loading.promise;
    pages.value = file.numPages;
    page.value = 1;
    shown.setDocument(file);
    linkService.setDocument(file);
    container.value?.focus();
  } catch (e) {
    fail(e);
  }
});
onBeforeUnmount(() => {
  closed = true;
  viewer.value?.cleanup();
  loading?.destroy();
});

const zoom = (factor: number) => {
  if (viewer.value) viewer.value.currentScale = Math.min(6, Math.max(0.2, viewer.value.currentScale * factor));
};
</script>

<template>
  <div class="pdf">
    <div class="actions">
      <small role="status">{{ pages ? `Seite ${page} von ${pages}` : "PDF wird geladen …" }}</small>
      <button class="quiet" aria-label="Kleiner" @click="zoom(1 / 1.25)">−</button>
      <button class="quiet" aria-label="Größer" @click="zoom(1.25)">+</button>
    </div>
    <div class="frame">
      <div ref="container" class="pages" tabindex="0"><div class="pdfViewer"></div></div>
    </div>
  </div>
</template>
