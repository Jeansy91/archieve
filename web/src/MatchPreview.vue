<script setup lang="ts">
import { computed, nextTick, reactive, ref, useTemplateRef } from "vue";
import MarkdownText from "./MarkdownText.vue";
import MediaViewer from "./MediaViewer.vue";
import PictureStrip from "./PictureStrip.vue";
import type { PictureKind } from "./lib/api";
import type { PreviewState } from "./lib/previews";
import { session } from "./lib/session";

/** The text and pictures an entry would bring, folded to a few lines. */
const props = defineProps<{ label: string; state?: PreviewState }>();
const emit = defineEmits<{ load: [first: boolean] }>();

const open = ref(false);
const toggleButton = useTemplateRef("toggleButton");
async function toggle() {
  open.value = !open.value;
  if (!open.value) return;
  emit("load", true);
  // The entry takes a whole row now, which may move it down.
  await nextTick();
  toggleButton.value?.scrollIntoView({ block: "nearest" });
}

const language = computed(() => {
  const mine = session.user?.descriptionLanguage ?? "de";
  const other = mine === "de" ? "en" : "de";
  return props.state?.data?.[mine] ? mine : other;
});
const text = computed(() => props.state?.data?.[language.value]);

const names: Record<PictureKind, string> = { cover: "Cover", banner: "Banner", logo: "Logo", screenshots: "Bild" };
const broken = reactive(new Set<string>());
const pictures = computed(() => {
  const count: Partial<Record<PictureKind, number>> = {};
  return (props.state?.data?.pictures ?? [])
    .map((p) => {
      const number = (count[p.kind] = (count[p.kind] ?? 0) + 1);
      // Gameplay pictures are always numbered, the others from the second one on.
      const name = p.kind === "screenshots" || number > 1 ? `${names[p.kind]} ${number}` : names[p.kind];
      return { key: `${p.kind} ${p.id}`, name, address: p.preview };
    })
    .filter((p) => !broken.has(p.key));
});
const viewing = ref<number | null>(null);
</script>

<template>
  <div class="preview" :class="{ open }">
    <button ref="toggleButton" type="button" class="accordion" :aria-expanded="open" :aria-label="`Vorschau von ${label}`" @click="toggle">
      Vorschau
      <svg viewBox="0 0 24 24" aria-hidden="true"><path d="m6 9.5 6 6 6-6" /></svg>
    </button>
    <template v-if="state?.data">
      <MarkdownText v-if="text" :class="{ clamped: !open }" :text="text" :lang="language" />
      <p v-else><small>Kein Text.</small></p>
      <p v-if="state.data.problem" class="problem">{{ state.data.problem }}</p>
      <PictureStrip v-if="open && pictures.length" :pictures="pictures" @view="(i) => (viewing = i)" @broken="(key) => broken.add(key)" />
      <!-- Esc closes the large picture only, not the whole picker. -->
      <div v-if="viewing !== null && pictures[viewing]" @keydown.esc.stop>
        <MediaViewer v-model:index="viewing" :names="pictures.map((p) => p.name)" @close="viewing = null">
          <img :src="pictures[viewing]!.address" :alt="pictures[viewing]!.name" />
        </MediaViewer>
      </div>
    </template>
    <p v-else-if="state?.busy" class="waiting" role="status">Vorschau wird geladen …</p>
    <template v-else-if="state?.error">
      <p class="error" role="alert">{{ state.error }}</p>
      <div class="actions">
        <button type="button" class="quiet" @click="emit('load', true)">Noch einmal versuchen</button>
      </div>
    </template>
  </div>
</template>
