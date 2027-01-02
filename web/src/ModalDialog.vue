<script setup lang="ts">
import { nextTick, onBeforeUnmount, onMounted, onUnmounted, ref, useId, useTemplateRef, watch } from "vue";
import MediaIcon from "./MediaIcon.vue";

/** A window over the page. It is open as long as it is mounted; `close` asks the parent to remove it. */
// With `sticky`, only the caller's own buttons close: for what would be lost.
const props = defineProps<{ title: string; busy?: boolean; sticky?: boolean }>();
const emit = defineEmits<{ close: [] }>();

const heading = useId();
const dialog = useTemplateRef("dialog");
const opener = document.activeElement as HTMLElement | null;

function close() {
  if (!props.busy && !props.sticky) emit("close");
}

// A browser may close a dialog on its own, for example with the back gesture.
function reopen() {
  if (props.sticky && dialog.value?.isConnected && !dialog.value.open) dialog.value.showModal();
}

// Calm buttons and checkboxes in the content are side matters, so they never get the first focus.
const focusFirst = () =>
  (
    dialog.value?.querySelector<HTMLElement>(".modal-body :is(input:not([type=checkbox]), select, textarea, button:not(.text)):enabled") ??
    dialog.value?.querySelector<HTMLElement>(".modal-actions button:not(.quiet):enabled") ??
    dialog.value?.querySelector<HTMLElement>(".modal-actions button:enabled") ??
    dialog.value?.querySelector<HTMLElement>("button:enabled")
  )?.focus();

// On the document, as a disabled button leaves the focus outside. A list inside that took Esc has prevented it.
function onKey(event: KeyboardEvent) {
  if (event.key !== "Escape" || event.defaultPrevented || event.isComposing) return;
  event.preventDefault();
  close();
}

/** Only a click that also began beside the panel closes, not a selection that was dragged out of it. */
const beside = ref(false);

// Disabling the focused button loses the focus, so it is given back afterwards.
let held: HTMLElement | null = null;
watch(
  () => props.busy,
  async (busy) => {
    if (busy) {
      held = document.activeElement as HTMLElement | null;
      return;
    }
    await nextTick();
    if (dialog.value?.contains(document.activeElement)) return;
    if (held?.isConnected && dialog.value?.contains(held)) held.focus();
    else focusFirst();
  },
);

onMounted(() => {
  dialog.value?.showModal();
  focusFirst();
  document.addEventListener("keydown", onKey);
});
onBeforeUnmount(() => dialog.value?.close());
onUnmounted(() => {
  document.removeEventListener("keydown", onKey);
  if (opener?.isConnected) opener.focus();
});
</script>

<template>
  <dialog
    ref="dialog"
    class="modal"
    :aria-labelledby="heading"
    @cancel.prevent="close"
    @close="reopen"
    @mousedown="beside = $event.target === dialog"
    @click="beside && $event.target === dialog && close()"
  >
    <div class="modal-panel">
      <header>
        <h2 :id="heading">{{ title }}</h2>
        <button v-if="!sticky" type="button" class="icon" aria-label="Schließen" title="Schließen" :disabled="busy" @click="close">
          <MediaIcon name="close" />
        </button>
      </header>
      <div class="modal-body">
        <slot></slot>
      </div>
      <div class="modal-actions actions">
        <slot name="actions"></slot>
      </div>
    </div>
  </dialog>
</template>
