<script setup lang="ts">
defineProps<{ name: keyof typeof paths }>();
</script>

<script lang="ts">
const paths = {
  play: "M7 4v16l13-8z",
  edit: "M16 3l5 5L9 20l-6 1 1-6z",
  pause: "M6 4h4v16H6zM14 4h4v16h-4z",
  next: "M5 4v16l10-8zM16 4h3v16h-3z",
  previous: "M19 4v16L9 12zM5 4h3v16H5z",
  back: "M15.5 3.5 18 6l-6 6 6 6-2.5 2.5L7 12z",
  forward: "M8.5 3.5 6 6l6 6-6 6 2.5 2.5L17 12z",
  download: "M10.5 3h3v9h4L12 18 6.5 12h4zM4 19h16v2.5H4z",
  update: "M12 4a8 8 0 1 0 8 8h-3a5 5 0 1 1-5-5v3.5l6-5-6-5z",
  settings: "M19.1 10.1L21.9 10.4L21.9 13.6L19.1 13.9L18.4 15.7L20.1 17.9L17.9 20.1L15.7 18.4L13.9 19.1L13.6 21.9L10.4 21.9L10.1 19.1L8.3 18.4L6.1 20.1L3.9 17.9L5.6 15.7L4.9 13.9L2.1 13.6L2.1 10.4L4.9 10.1L5.6 8.3L3.9 6.1L6.1 3.9L8.3 5.6L10.1 4.9L10.4 2.1L13.6 2.1L13.9 4.9L15.7 5.6L17.9 3.9L20.1 6.1L18.4 8.3zM12 8.5a3.5 3.5 0 1 0 0 7 3.5 3.5 0 1 0 0-7z",
  trash: "M9 3h6v2h5v3H4V5h5zM6 10h12l-1 11H7z",
  volume: "M3 9v6h4l6 5V4L7 9zM16 8l1.5-1.5a8 8 0 0 1 0 11L16 16a5.5 5.5 0 0 0 0-8z",
  chevron: "M4 9.5 6.5 7 12 12.5 17.5 7 20 9.5l-8 8z",
  menu: "M4 5h16v3H4zM4 10.5h16v3H4zM4 16h16v3H4z",
  close: "M6.2 4 12 9.8 17.8 4 20 6.2 14.2 12l5.8 5.8-2.2 2.2L12 14.2 6.2 20 4 17.8 9.8 12 4 6.2z",
  alert: "M10.2 3h3.6l-.6 11h-2.4zM10.3 16.5h3.4V20h-3.4z",
  check: "M3.5 12.5 6 10l4 4 8-8.5L20.5 8 10 19z",
  info: "M10.3 4h3.4v3.4h-3.4zM10.3 10h3.4v10h-3.4z",
  search: "M10 3a7 7 0 1 0 4.2 12.6l4.6 4.6 2.2-2.2-4.8-4.8A7 7 0 0 0 10 3zM10 6a4 4 0 1 1 0 8 4 4 0 1 1 0-8z",
  star: "m12 2 3 7 7.5.6-5.7 4.9 1.8 7.5L12 18l-6.6 4 1.8-7.5L1.5 9.6 9 9z",
  pc: "M2 4h20v13H2zM5 7v7h14V7zM8 18.5h8V21H8z",
  folder: "M2 4h8l2 3h10v13H2z",
  text: "M4 4h16v3H4zM4 10.5h16v3H4zM4 17h10v3H4z",
};

export type IconName = keyof typeof paths;
</script>

<template>
  <svg class="media-icon" viewBox="0 0 24 24" aria-hidden="true"><path :d="paths[name]" /></svg>
</template>
