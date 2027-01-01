<script setup lang="ts">
import { ref, watch } from "vue";
import type { ExtraFile } from "./lib/api";
import { useVisible } from "./lib/visible";

const props = defineProps<{ id: string; file: ExtraFile }>();

const canvas = ref<HTMLCanvasElement | null>(null);
const drawn = ref(false);

watch(useVisible(canvas), async () => {
  const { drawCover } = await import("./lib/pdf");
  // Without a cover, the plane and the title below it still show what it is.
  drawCover(props.id, props.file, canvas.value!, 480).then(
    () => (drawn.value = true),
    () => {},
  );
});
</script>

<template>
  <canvas ref="canvas" :class="{ drawn }"></canvas>
  <span v-if="!drawn" class="format"><b>PDF</b></span>
</template>
