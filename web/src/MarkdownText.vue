<script setup lang="ts">
import { computed } from "vue";
import { toHtml } from "./lib/markdown";

const props = defineProps<{ text: string }>();
const html = computed(() => toHtml(props.text));
</script>

<template>
  <!-- Safe: toHtml shows HTML in the text as text and drops dangerous links. -->
  <div class="markdown" v-html="html"></div>
</template>
