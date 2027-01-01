<script setup lang="ts">
import { usePlayerHeight, type ReleaseNote } from "./lib/manage";

defineProps<{ note: ReleaseNote | null; busy: boolean }>();
const emit = defineEmits<{ undo: [] }>();

const player = usePlayerHeight();
</script>

<template>
  <!-- Always there, so that a screen reader hears what appears in it. -->
  <div class="release-bar" :class="{ failed: note?.failed }" :style="{ bottom: `${player}px` }" role="status">
    <template v-if="note">
      <p>{{ note.text }}</p>
      <button v-if="note.undo" id="undo-release" type="button" class="quiet" :aria-disabled="busy" @click="emit('undo')">
        Rückgängig
      </button>
    </template>
  </div>
</template>
