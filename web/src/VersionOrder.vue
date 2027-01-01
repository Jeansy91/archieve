<script setup lang="ts">
import { nextTick, ref } from "vue";
import { useAction } from "./lib/action";
import { api, type GameVersions } from "./lib/api";

const props = defineProps<{
  id: string;
  /** Newest first. */
  versions: string[];
  sortedByHand: boolean;
}>();
const emit = defineEmits<{ saved: [GameVersions]; cancel: [] }>();

const { busy, error, run } = useAction();
const order = ref([...props.versions]);
const list = ref<HTMLElement | null>(null);

async function move(from: number, by: number) {
  const [version] = order.value.splice(from, 1);
  order.value.splice(from + by, 0, version!);
  // The focus follows the version, so that several steps work with the keyboard.
  await nextTick();
  const buttons = list.value?.children[from + by]?.querySelectorAll("button");
  const wanted = buttons?.[by < 0 ? 0 : 1];
  (wanted?.disabled ? buttons?.[by < 0 ? 1 : 0] : wanted)?.focus();
}

const save = (versions: string[] | null) =>
  run(async () => emit("saved", await api.sortVersions(props.id, versions)));
</script>

<template>
  <form @submit.prevent="save(order)">
    <strong>Versionen, neueste zuerst</strong>
    <ol ref="list" class="order">
      <li v-for="(version, i) in order" :key="version">
        <span>{{ version }}</span>
        <button type="button" class="quiet" :disabled="i === 0" :aria-label="`${version} nach oben`" @click="move(i, -1)">↑</button>
        <button type="button" class="quiet" :disabled="i === order.length - 1" :aria-label="`${version} nach unten`" @click="move(i, 1)">↓</button>
      </li>
    </ol>
    <p v-if="error" class="error" role="alert">{{ error }}</p>
    <div class="actions">
      <button :disabled="busy">Speichern</button>
      <button type="button" class="quiet" @click="emit('cancel')">Abbrechen</button>
      <button v-if="sortedByHand" type="button" class="quiet" :disabled="busy" @click="save(null)">Automatisch sortieren</button>
    </div>
  </form>
</template>
