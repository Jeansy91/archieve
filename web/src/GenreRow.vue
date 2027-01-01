<script setup lang="ts">
import { onActivated, ref } from "vue";
import MediaIcon from "./MediaIcon.vue";
import { useSideways } from "./lib/sideways";

defineProps<{
  genres: string[];
  counts: Map<string, number>;
  /** How many games "Alle" would show. */
  all: number;
  /** Empty for all genres. */
  chosen: string;
}>();
const emit = defineEmits<{ choose: [genre: string] }>();

const row = ref<HTMLDivElement | null>(null);
const arrows = ref<HTMLDivElement | null>(null);
const { before, after, overflow, update, turn } = useSideways(row, arrows);

/** Not scrollIntoView, which would move the page as well. */
function show(element: Element, behavior?: ScrollBehavior) {
  const button = element.getBoundingClientRect();
  const box = row.value!.getBoundingClientRect();
  const room = parseFloat(getComputedStyle(row.value!).paddingLeft);
  const left = Math.min(0, button.left - box.left - room) || Math.max(0, button.right - box.right + room);
  if (left) row.value!.scrollBy({ left, behavior });
}
function choose(genre: string, event: MouseEvent) {
  emit("choose", genre);
  show(event.currentTarget as Element);
}
// The browser forgets how far the row was scrolled while another page is open.
onActivated(() => {
  const chosen = row.value?.querySelector('[aria-pressed="true"]');
  if (chosen) show(chosen, "instant");
});
</script>

<template>
  <div class="filters" role="group" aria-label="Genre">
    <!-- Stays in place while the genres scroll by. -->
    <button class="quiet" :aria-pressed="!chosen" @click="emit('choose', '')">Alle {{ all }}</button>
    <div ref="row" class="genres" @scroll.passive="update">
      <button v-for="name in genres" :key="name" class="quiet" :aria-pressed="chosen === name" @click="choose(name, $event)">
        {{ name }} {{ counts.get(name) ?? 0 }}
      </button>
    </div>
    <div v-if="overflow" ref="arrows" class="turn">
      <button class="quiet" :disabled="!before" aria-label="Vorherige Genres" @click="turn(-1)"><MediaIcon name="back" /></button>
      <button class="quiet" :disabled="!after" aria-label="Weitere Genres" @click="turn(1)"><MediaIcon name="forward" /></button>
    </div>
  </div>
</template>
