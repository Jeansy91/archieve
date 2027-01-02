<script setup lang="ts">
import ModalDialog from "./ModalDialog.vue";
import StatusNote from "./StatusNote.vue";
import { inClient } from "./lib/client";

defineProps<{ busy: boolean; error: string }>();
const emit = defineEmits<{ close: []; signOut: [] }>();
</script>

<template>
  <ModalDialog title="Abmelden?" :busy="busy" @close="emit('close')">
    <p>
      Danach brauchst du dein Passwort, um dich wieder anzumelden.
      <template v-if="inClient">Installierte Spiele bleiben auf diesem PC.</template>
    </p>
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>

    <template #actions>
      <button class="quiet" :disabled="busy" @click="emit('close')">Abbrechen</button>
      <button :disabled="busy" @click="emit('signOut')">Abmelden</button>
    </template>
  </ModalDialog>
</template>
