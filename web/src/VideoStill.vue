<script setup lang="ts">
import { ref } from "vue";
import { extraAddress, type ExtraFile } from "./lib/api";
import { useVisible } from "./lib/visible";

defineProps<{ id: string; file: ExtraFile }>();

const video = ref<HTMLVideoElement | null>(null);
const visible = useVisible(video);
</script>

<template>
  <!-- A few seconds in, because most videos start black. -->
  <video ref="video" :src="visible ? `${extraAddress(id, file)}#t=4` : undefined" preload="metadata" muted></video>
</template>
