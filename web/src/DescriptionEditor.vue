<script setup lang="ts">
import { onMounted, ref } from "vue";
import MarkdownText from "./MarkdownText.vue";
import { useAction } from "./lib/action";
import { api, type GamePage } from "./lib/api";

const props = defineProps<{ game: GamePage }>();
const emit = defineEmits<{ saved: [GamePage]; cancel: [] }>();

const { busy, error, run } = useAction();
const text = ref(props.game.description ?? "");
const field = ref<HTMLTextAreaElement | null>(null);
onMounted(() => field.value?.focus());

const save = (description: string) =>
  run(async () => emit("saved", await api.setDescription(props.game.id, description)));
</script>

<template>
  <form class="describe" @submit.prevent="save(text)">
    <label>
      Beschreibung
      <textarea ref="field" v-model="text" rows="12" maxlength="20000"></textarea>
      <small>Markdown: **fett**, *kursiv*, # Überschrift, - Liste, [Text](https://adresse)</small>
    </label>
    <p v-if="error" class="error" role="alert">{{ error }}</p>
    <div class="actions">
      <button :disabled="busy">Speichern</button>
      <button type="button" class="quiet" @click="emit('cancel')">Abbrechen</button>
      <button v-if="game.hasOwnDescription" type="button" class="quiet" :disabled="busy" @click="save('')">Eigene Beschreibung verwerfen</button>
    </div>
    <section v-if="text.trim()" aria-label="Vorschau">
      <small>Vorschau</small>
      <MarkdownText :text="text" />
    </section>
  </form>
</template>
