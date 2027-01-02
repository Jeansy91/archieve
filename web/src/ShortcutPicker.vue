<script setup lang="ts">
import type { Places } from "./lib/client";
import { system } from "./lib/installed";

defineProps<{ disabled?: boolean }>();
const places = defineModel<Places>({ required: true });

const options = [
  { key: "desktop", label: "Auf dem Desktop" },
  { key: "menu", label: system === "windows" ? "Im Startmenü" : "Im Anwendungsmenü" },
] as const;

const set = (key: keyof Places, event: Event) =>
  (places.value = { ...places.value, [key]: (event.target as HTMLInputElement).checked });
</script>

<template>
  <fieldset class="field shortcuts" :disabled="disabled">
    <legend>Verknüpfungen</legend>
    <label v-for="{ key, label } in options" :key="key" class="check">
      <input type="checkbox" :checked="places[key]" @change="set(key, $event)" />
      {{ label }}
    </label>
  </fieldset>
</template>
