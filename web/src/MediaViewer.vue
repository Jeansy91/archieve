<script setup lang="ts">
import { computed, onMounted, ref } from "vue";

const props = defineProps<{ names: string[]; note?: string }>();
const index = defineModel<number>("index", { required: true });
const emit = defineEmits<{ close: [] }>();

const dialog = ref<HTMLDialogElement | null>(null);
onMounted(() => dialog.value?.showModal());

const name = computed(() => props.names[index.value]!);

function step(by: number) {
  if (props.names[index.value + by] !== undefined) index.value += by;
}
function onKey(event: KeyboardEvent) {
  // The arrows belong to the video or the page while one of them has the focus.
  if ((event.target as HTMLElement).closest("video, .pages")) return;
  if (event.key === "ArrowLeft") step(-1);
  if (event.key === "ArrowRight") step(1);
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
  </dialog>
</template>
