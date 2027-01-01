<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, useId, useTemplateRef, watch } from "vue";
import { useRoute, useRouter } from "vue-router";
import MediaIcon from "./MediaIcon.vue";
import { session } from "./lib/session";

/** The account in the top bar of the client. Where the links are in a menu, both items show without the toggle. */
const emit = defineEmits<{ signOut: [] }>();

const route = useRoute();
const router = useRouter();
// The account is managed in the browser only.
const settings = computed(() => session.server + router.resolve({ name: "account" }).href);

const listId = useId();
const open = ref(false);
const box = useTemplateRef("box");
const toggle = useTemplateRef("toggle");
const inside = (node: EventTarget | null) => node instanceof Node && !!box.value?.contains(node);

function close() {
  if (!open.value) return;
  open.value = false;
  toggle.value?.focus();
}

/** The menu closes first, so that the focus comes back to its button after the dialog. */
function signOut() {
  close();
  emit("signOut");
}

function chosen(event: MouseEvent) {
  if ((event.target as Element).closest("a, button")) close();
}

/** Without a new target, the click outside decides. */
function focusLeft(event: FocusEvent) {
  if (event.relatedTarget && !inside(event.relatedTarget)) open.value = false;
}

function onKey(event: KeyboardEvent) {
  if (event.key === "Escape") close();
}

function onPointer(event: PointerEvent) {
  if (!inside(event.target)) open.value = false;
}

watch(
  () => route.fullPath,
  () => (open.value = false),
);

onMounted(() => {
  document.addEventListener("keydown", onKey);
  document.addEventListener("pointerdown", onPointer);
});
onUnmounted(() => {
  document.removeEventListener("keydown", onKey);
  document.removeEventListener("pointerdown", onPointer);
});
</script>

<template>
  <div ref="box" class="account" @focusout="focusLeft">
    <button ref="toggle" type="button" :aria-expanded="open" :aria-controls="listId" @click="open = !open">
      <span>{{ session.user?.name }}</span><MediaIcon name="chevron" />
    </button>
    <p>{{ session.user?.name }}</p>
    <ul :id="listId" :class="{ open }" @click="chosen">
      <li>
        <a :href="settings" target="_blank" rel="noopener noreferrer">Kontoeinstellungen<small>Öffnet im Browser</small></a>
      </li>
      <li>
        <button type="button" @click="signOut">Abmelden</button>
      </li>
    </ul>
  </div>
</template>
