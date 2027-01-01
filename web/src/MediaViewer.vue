<script setup lang="ts">
import { computed, onMounted, ref, watch } from "vue";

const props = defineProps<{
  names: string[];
  note?: string;
  /** Addresses of small pictures, in the order of the names, to jump to one. */
  thumbs?: string[];
}>();
const index = defineModel<number>("index", { required: true });
const emit = defineEmits<{ close: [] }>();

const dialog = ref<HTMLDialogElement | null>(null);
const row = ref<HTMLUListElement | null>(null);
onMounted(() => {
  dialog.value?.showModal();
  reveal("instant");
});

// Scrolls the row only, never the page behind.
function reveal(behavior: ScrollBehavior = "auto") {
  const list = row.value;
  const thumb = list?.children[index.value] as HTMLElement | undefined;
  if (!list || !thumb) return;
  const outer = list.getBoundingClientRect();
  const inner = thumb.getBoundingClientRect();
  list.scrollTo({ left: list.scrollLeft + inner.left + inner.width / 2 - outer.left - outer.width / 2, behavior });
}
watch(
  index,
  () => {
    reveal();
    // The focus follows, so that it does not stay behind on another small picture.
    if (row.value?.contains(document.activeElement)) row.value.querySelectorAll("button")[index.value]?.focus({ preventScroll: true });
  },
  { flush: "post" },
);

const name = computed(() => props.names[index.value]!);

function step(by: number) {
  if (props.names[index.value + by] !== undefined) index.value += by;
}
function onKey(event: KeyboardEvent) {
  // The arrows belong to the video or the page while one of them has the focus.
  if ((event.target as HTMLElement).closest("video, .pages")) return;
  if (event.key !== "ArrowLeft" && event.key !== "ArrowRight") return;
  // Otherwise the arrows would scroll the row of small pictures as well.
  if (row.value?.contains(event.target as Node)) event.preventDefault();
  step(event.key === "ArrowLeft" ? -1 : 1);
}
</script>

<template>
  <dialog ref="dialog" class="viewer" :aria-label="name" @close="emit('close')" @keydown="onKey">
    <header>
      <strong>{{ name }}</strong>
      <small v-if="names.length > 1">{{ index + 1 }} von {{ names.length }}</small>
      <small v-if="note" role="status">{{ note }}</small>
      <div class="actions">
        <template v-if="names.length > 1">
          <button class="quiet" :disabled="index === 0" aria-label="Zurück" @click="step(-1)">←</button>
          <button class="quiet" :disabled="index === names.length - 1" aria-label="Weiter" @click="step(1)">→</button>
        </template>
        <slot name="actions"></slot>
        <button @click="dialog?.close()">Schließen</button>
      </div>
    </header>
    <div :key="index" class="stage">
      <slot></slot>
    </div>
    <ul v-if="thumbs && thumbs.length > 1" ref="row" class="thumbs" aria-label="Alle Bilder">
      <li v-for="(address, i) in thumbs" :key="address">
        <button :aria-label="`${names[i]} ansehen`" :title="names[i]" :aria-current="i === index ? 'true' : undefined" @click="index = i">
          <img :src="address" alt="" decoding="async" />
        </button>
      </li>
    </ul>
  </dialog>
</template>
