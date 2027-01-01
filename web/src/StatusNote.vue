<script setup lang="ts">
import { computed } from "vue";
import MediaIcon, { type IconName } from "./MediaIcon.vue";

/** A status text: nothing there, loading, failed or done. A role given by the caller wins over the one of the kind. */
const props = defineProps<{
  kind: "empty" | "loading" | "error" | "problem" | "success";
  title?: string;
  icon?: IconName;
  /** For whole pages and lists. A title makes it large anyway. */
  large?: boolean;
}>();

const icons = { empty: "info", loading: "info", error: "alert", problem: "alert", success: "check" } as const;
const roles = { empty: undefined, loading: "status", error: "alert", problem: undefined, success: "status" } as const;
const big = computed(() => props.large || !!props.title);
</script>

<template>
  <div class="status-note" :class="[kind, { large: big }]" :role="roles[kind]">
    <span class="mark" aria-hidden="true">
      <span v-if="kind === 'loading'" class="busy-bars"><i></i><i></i><i></i></span>
      <MediaIcon v-else :name="icon ?? icons[kind]" />
    </span>
    <div class="body">
      <p v-if="title" class="title">{{ title }}</p>
      <p v-if="$slots.default"><slot /></p>
      <div v-if="$slots.actions" class="actions"><slot name="actions" /></div>
    </div>
  </div>
</template>
