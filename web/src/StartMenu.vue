<script setup lang="ts">
import { nextTick, ref, useId, useTemplateRef, watch } from "vue";
import MediaIcon from "./MediaIcon.vue";
import type { InstalledEntry } from "./lib/client";
import { startLabel } from "./lib/games";

/** The second half of the play button: the other ways to start the game. */
const props = defineProps<{ entries: InstalledEntry[]; disabled: boolean }>();
const emit = defineEmits<{ start: [InstalledEntry] }>();

const menuId = useId();
const open = ref(false);
const toggle = useTemplateRef("toggle");
const menu = useTemplateRef("menu");
const items = () => [...(menu.value?.querySelectorAll("button") ?? [])];

async function show(from: "first" | "last" = "first") {
  open.value = true;
  await nextTick();
  items().at(from === "first" ? 0 : -1)?.focus();
}
function close() {
  open.value = false;
  toggle.value?.focus();
}
watch(
  () => props.disabled,
  (now) => now && (open.value = false),
);

function keys(event: KeyboardEvent) {
  const all = items();
  const at = all.indexOf(document.activeElement as HTMLButtonElement);
  const to = { ArrowDown: at + 1, ArrowUp: at - 1, Home: 0, End: all.length - 1 }[event.key];
  if (event.key === "Escape") close();
  else if (to === undefined) return;
  else all[(to + all.length) % all.length]?.focus();
  event.preventDefault();
}

function left(event: FocusEvent) {
  if (!(event.currentTarget as HTMLElement).contains(event.relatedTarget as Node | null)) open.value = false;
}

function choose(entry: InstalledEntry) {
  close();
  emit("start", entry);
}
</script>

<template>
  <span class="more" @focusout="left">
    <button
      ref="toggle"
      type="button"
      class="symbol"
      aria-label="Anderes starten"
      title="Anderes starten"
      aria-haspopup="menu"
      :aria-expanded="open"
      :aria-controls="open ? menuId : undefined"
      :disabled="disabled"
      @click="open ? close() : show()"
      @keydown.down.prevent="show()"
      @keydown.up.prevent="show('last')"
      @keydown.esc="open && close()"
    >
      <MediaIcon name="chevron" />
    </button>
    <!-- A click must not take the focus away before it counts. -->
    <ul v-if="open" :id="menuId" ref="menu" class="menu" role="menu" aria-label="Anderes starten" @keydown="keys" @mousedown.prevent>
      <li v-for="(entry, i) in entries" :key="i" role="none">
        <button type="button" role="menuitem" tabindex="-1" @click="choose(entry)">{{ startLabel(entry) }}</button>
      </li>
    </ul>
  </span>
</template>
