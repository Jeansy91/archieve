<script setup lang="ts">
defineProps<{ name: keyof typeof paths }>();
</script>

<script lang="ts">
const paths = {
  play: "M7 4v16l13-8z",
  pause: "M6 4h4v16H6zM14 4h4v16h-4z",
  next: "M5 4v16l10-8zM16 4h3v16h-3z",
  previous: "M19 4v16L9 12zM5 4h3v16H5z",
  back: "M15.5 3.5 18 6l-6 6 6 6-2.5 2.5L7 12z",
  forward: "M8.5 3.5 6 6l6 6-6 6 2.5 2.5L17 12z",
  download: "M10.5 3h3v9h4L12 18 6.5 12h4zM4 19h16v2.5H4z",
  update: "M12 4a8 8 0 1 0 8 8h-3a5 5 0 1 1-5-5v3.5l6-5-6-5z",
  volume: "M3 9v6h4l6 5V4L7 9zM16 8l1.5-1.5a8 8 0 0 1 0 11L16 16a5.5 5.5 0 0 0 0-8z",
  close: "M6.2 4 12 9.8 17.8 4 20 6.2 14.2 12l5.8 5.8-2.2 2.2L12 14.2 6.2 20 4 17.8 9.8 12 4 6.2z",
};
</script>

<template>
  <svg class="media-icon" viewBox="0 0 24 24" aria-hidden="true"><path :d="paths[name]" /></svg>
</template>
