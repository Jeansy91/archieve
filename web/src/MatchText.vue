<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, onUpdated, ref, useTemplateRef } from "vue";
import MarkdownText from "./MarkdownText.vue";
import ShopIcon from "./ShopIcon.vue";
import { languageNames, type Candidate } from "./lib/api";
import type { PreviewState } from "./lib/previews";
import { session } from "./lib/session";

/** The whole text of one entry, long ones folded. */
const props = defineProps<{ entry: Candidate; state?: PreviewState; chosen: boolean }>();
const emit = defineEmits<{ choose: [] }>();

const language = computed(() => {
  const mine = session.user?.descriptionLanguage ?? "de";
  const other = mine === "de" ? "en" : "de";
  return props.state?.data?.[mine] ? mine : other;
});
const text = computed(() => props.state?.data?.[language.value]);

const open = ref(false);
/** Whether folding hides something. */
const cut = ref(false);
const root = useTemplateRef("root");
function update() {
  const box = root.value?.querySelector<HTMLElement>(".markdown");
  if (box && !open.value) cut.value = box.scrollHeight > box.clientHeight + 1;
}
const observer = new ResizeObserver(update);
onMounted(() => observer.observe(root.value!));
onUpdated(update);
onBeforeUnmount(() => observer.disconnect());

/** The whole card chooses, but not its links and buttons. */
function click(event: MouseEvent) {
  if (!(event.target as HTMLElement).closest("a, button") && !getSelection()?.toString()) emit("choose");
}
</script>

<template>
  <div ref="root" class="match-text" :class="{ chosen }" @click="click">
    <button type="button" :aria-pressed="chosen" :aria-label="`Text von ${entry.title} (${entry.shop})`" @click="emit('choose')">
      <strong><ShopIcon :name="entry.shop" labelled class="before" />{{ entry.title }}</strong>
      <small v-if="text">{{ languageNames[language] }}</small>
      <span v-if="chosen" class="tag">Gewählt</span>
    </button>
    <template v-if="text">
      <MarkdownText :class="{ clamped: !open }" :text="text" :lang="language" />
      <button v-if="cut || open" type="button" class="quiet" :aria-expanded="open" @click="open = !open">
        {{ open ? "Weniger ansehen" : "Mehr ansehen" }}
      </button>
    </template>
    <p v-else-if="state?.data"><small>Kein Text.</small></p>
    <p v-else-if="state?.error"><small>Der Text ließ sich nicht laden.</small></p>
    <p v-else><small>Text wird geladen …</small></p>
  </div>
</template>
