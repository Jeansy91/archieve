<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from "vue";
import MediaIcon from "./MediaIcon.vue";
import { previewAddress, type ExtraFile } from "./lib/api";
import { nameOf } from "./lib/extras";

defineProps<{ id: string; files: ExtraFile[]; /** Show the first one large. */ opening: boolean }>();
const emit = defineEmits<{ view: [ExtraFile] }>();

const strip = ref<HTMLUListElement | null>(null);
const before = ref(false);
const after = ref(false);

function update() {
  const { scrollLeft, clientWidth, scrollWidth } = strip.value!;
  before.value = scrollLeft > 1;
  after.value = scrollLeft + clientWidth < scrollWidth - 1;
}
const observer = new ResizeObserver(update);
onMounted(() => observer.observe(strip.value!));
onBeforeUnmount(() => observer.disconnect());

// A little less than what is visible, so that the eye finds its place again.
const turn = (direction: number) => strip.value!.scrollBy({ left: direction * strip.value!.clientWidth * 0.85 });
</script>

<template>
  <div class="pictures">
    <button v-if="opening" class="opening" :aria-label="`${nameOf(files[0]!)} ansehen`" :title="nameOf(files[0]!)" @click="emit('view', files[0]!)">
      <img :src="previewAddress(id, files[0]!, true)" alt="" loading="lazy" decoding="async" />
    </button>
    <!-- Few pictures fill one row, many two. -->
    <ul ref="strip" :class="{ double: files.length > 7 }" @scroll.passive="update">
      <li v-for="file in opening ? files.slice(1) : files" :key="file.path">
        <button :aria-label="`${nameOf(file)} ansehen`" :title="nameOf(file)" @click="emit('view', file)">
          <img :src="previewAddress(id, file)" alt="" loading="lazy" decoding="async" />
        </button>
      </li>
    </ul>
    <div v-if="before || after" class="turn">
      <button class="quiet" :disabled="!before" aria-label="Vorherige Bilder" @click="turn(-1)"><MediaIcon name="back" /></button>
      <button class="quiet" :disabled="!after" aria-label="Weitere Bilder" @click="turn(1)"><MediaIcon name="forward" /></button>
    </div>
  </div>
</template>
