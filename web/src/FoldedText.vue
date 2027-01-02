<script setup lang="ts">
import { nextTick, onBeforeUnmount, onMounted, onUpdated, ref, watch } from "vue";
import MarkdownText from "./MarkdownText.vue";

const props = defineProps<{ text: string; lang?: string }>();

const root = ref<HTMLDivElement | null>(null);
const open = ref(false);
/** Whether the folded text hides something. Only narrow pages cut it, see style.css. */
const cut = ref(false);
const markdown = () => root.value!.querySelector<HTMLElement>(".markdown")!;

function update() {
  // The open text tells nothing, so the last answer stays.
  if (open.value) return;
  const { scrollHeight, clientHeight } = markdown();
  cut.value = scrollHeight > clientHeight + 1;
}
const observer = new ResizeObserver(update);
onMounted(() => observer.observe(markdown()));
// Another text does not have to change the size of the box.
onUpdated(update);
onBeforeUnmount(() => observer.disconnect());
watch(
  () => props.text,
  () => (open.value = false),
);

async function toggle() {
  open.value = !open.value;
  if (open.value) return;
  await nextTick();
  update();
  // The top bar and a game's slim banner cover the upper edge of the window, see style.css.
  const edge = parseFloat(getComputedStyle(document.documentElement).scrollPaddingTop) || 0;
  if (root.value!.getBoundingClientRect().top < edge) root.value!.scrollIntoView({ block: "nearest" });
}

/** A link that got the focus from the keyboard must not stay in the hidden part. */
async function reveal(event: FocusEvent) {
  const link = event.target as HTMLElement;
  if (open.value || !link.matches("a:focus-visible")) return;
  const box = markdown();
  // The browser may already have scrolled the box to show the link.
  if (!box.scrollTop && link.getBoundingClientRect().bottom <= box.getBoundingClientRect().bottom + 1) return;
  box.scrollTop = 0;
  open.value = true;
  await nextTick();
  link.scrollIntoView({ block: "nearest" });
}
</script>

<template>
  <div ref="root" class="folded-text" :class="{ folded: !open }">
    <MarkdownText :text="text" :lang="lang" @focusin="reveal" />
    <div v-show="open || !cut">
      <slot />
    </div>
    <button v-if="open || cut" type="button" class="quiet fold-toggle" :aria-expanded="open" @click="toggle">
      {{ open ? "Weniger ansehen" : "Mehr ansehen" }}
    </button>
  </div>
</template>
