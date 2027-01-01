<script setup lang="ts">
import { computed, onMounted, ref } from "vue";
import { api, previewAddress, type GameExtra } from "./lib/api";
import { kindNames, sortExtras } from "./lib/extras";

const props = defineProps<{ id: string }>();

const extras = ref<GameExtra[]>([]);
onMounted(async () => {
  // The page is complete without them, for example while the drive is not connected.
  extras.value = sortExtras(await api.extras(props.id).catch(() => []));
});

/** From as many kinds as possible. */
const pictures = computed(() => {
  const all = extras.value.map((e) => e.files.filter((f) => f.view === "image"));
  return [0, 1, 2, 3].flatMap((i) => all.flatMap((files) => files[i] ?? [])).slice(0, 4);
});
const kinds = computed(() => extras.value.map((e) => kindNames[e.kind] ?? e.kind).join(", "));
</script>

<template>
  <RouterLink v-if="extras.length" :to="{ name: 'extras', params: { id } }" class="teaser">
    <div>
      <div>
        <h2>Extras</h2>
        <p>{{ kinds }}</p>
      </div>
    </div>
    <div v-for="file in pictures" :key="file.path"><img :src="previewAddress(id, file)" alt="" loading="lazy" /></div>
  </RouterLink>
</template>
