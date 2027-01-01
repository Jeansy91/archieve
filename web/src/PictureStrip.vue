<script setup lang="ts">
import { onBeforeUnmount, onMounted, onUpdated, ref } from "vue";
import MediaIcon from "./MediaIcon.vue";

defineProps<{
  pictures: { key: string; name: string; address: string }[];
  /** Large address of the first picture. When given, it is shown large and left out of the row. */
  opening?: string;
  /** Two rows instead of one. */
  double?: boolean;
}>();
const emit = defineEmits<{ view: [index: number]; broken: [key: string] }>();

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
// Other pictures do not change the size of the row itself.
onUpdated(update);
onBeforeUnmount(() => observer.disconnect());

// A little less than what is visible, so that the eye finds its place again.
const turn = (direction: number) => strip.value!.scrollBy({ left: direction * strip.value!.clientWidth * 0.85 });
</script>

<template>
  <div class="pictures">
    <button v-if="opening" class="opening" :aria-label="`${pictures[0]!.name} ansehen`" :title="pictures[0]!.name" @click="emit('view', 0)">
      <img :src="opening" alt="" loading="lazy" decoding="async" />
    </button>
    <ul ref="strip" :class="{ double }" @scroll.passive="update">
      <li v-for="(picture, index) in opening ? pictures.slice(1) : pictures" :key="picture.key">
        <button :aria-label="`${picture.name} ansehen`" :title="picture.name" @click="emit('view', opening ? index + 1 : index)">
          <img :src="picture.address" alt="" loading="lazy" decoding="async" @error="emit('broken', picture.key)" />
        </button>
      </li>
    </ul>
    <div v-if="before || after" class="turn">
      <button class="quiet" :disabled="!before" aria-label="Vorherige Bilder" @click="turn(-1)"><MediaIcon name="back" /></button>
      <button class="quiet" :disabled="!after" aria-label="Weitere Bilder" @click="turn(1)"><MediaIcon name="forward" /></button>
    </div>
  </div>
</template>
