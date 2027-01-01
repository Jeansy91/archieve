<script setup lang="ts">
// The "legacy" build also runs in browsers that are a few versions behind.
import "pdfjs-dist/legacy/web/pdf_viewer.css";
import {
  getDocument,
  GlobalWorkerOptions,
  PDFDataRangeTransport,
  type PDFDocumentLoadingTask,
} from "pdfjs-dist/legacy/build/pdf.mjs";
import { EventBus, PDFLinkService, PDFViewer } from "pdfjs-dist/legacy/web/pdf_viewer.mjs";
import worker from "pdfjs-dist/legacy/build/pdf.worker.min.mjs?url";
import { onBeforeUnmount, onMounted, ref, shallowRef } from "vue";
import { extraPart, type ExtraFile } from "./lib/api";

GlobalWorkerOptions.workerSrc = worker;

const props = defineProps<{ id: string; file: ExtraFile }>();
const emit = defineEmits<{ failed: [] }>();

const container = ref<HTMLDivElement | null>(null);
const viewer = shallowRef<PDFViewer | null>(null);
const page = ref(0);
const pages = ref(0);
let loading: PDFDocumentLoadingTask | undefined;
let closed = false;

/** Loads only the parts that are shown, because an artbook can have 1 GB. */
class Parts extends PDFDataRangeTransport {
  constructor() {
    super(props.file.size, null);
  }
  override async requestDataRange(begin: number, end: number) {
    try {
      this.onDataRange(begin, new Uint8Array(await extraPart(props.id, props.file, begin, end)));
    } catch (e) {
      fail(e);
    }
  }
}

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
    loading = getDocument({
      range: new Parts(),
      disableAutoFetch: true,
      disableStream: true,
      rangeChunkSize: 1 << 20,
      cMapUrl: "/pdf/cmaps/",
      iccUrl: "/pdf/iccs/",
      standardFontDataUrl: "/pdf/standard_fonts/",
      wasmUrl: "/pdf/wasm/",
    });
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
