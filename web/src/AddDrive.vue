<script setup lang="ts">
import { computed, ref } from "vue";
import DrivePicker from "./DrivePicker.vue";
import ModalDialog from "./ModalDialog.vue";
import StatusNote from "./StatusNote.vue";
import { useAction } from "./lib/action";
import { told } from "./lib/api";
import { client } from "./lib/client";
import { refresh } from "./lib/installed";

const emit = defineEmits<{ close: [] }>();

const folder = ref("");
const picking = ref(false);
const { busy, error, run } = useAction();
const waiting = computed(() => busy.value || picking.value);

async function add() {
  if (waiting.value || !folder.value) return;
  await run(async () => {
    try {
      await told(client.addGamesFolder(folder.value));
    } finally {
      await refresh();
    }
  });
  if (!error.value) emit("close");
}
</script>

<template>
  <ModalDialog title="Laufwerk hinzufügen" :busy="waiting" @close="emit('close')">
    <DrivePicker v-model="folder" v-model:picking="picking" :disabled="waiting" @confirm="add" />
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
    <template #actions>
      <button :disabled="waiting || !folder" @click="add">Hinzufügen</button>
      <button class="quiet" :disabled="waiting" @click="emit('close')">Abbrechen</button>
    </template>
  </ModalDialog>
</template>
