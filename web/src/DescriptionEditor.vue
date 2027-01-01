<script setup lang="ts">
import { onMounted, reactive, ref, watch } from "vue";
import MarkdownText from "./MarkdownText.vue";
import StatusNote from "./StatusNote.vue";
import { useAction } from "./lib/action";
import { api, languageNames, type GamePage, type Language } from "./lib/api";
import { session } from "./lib/session";

const props = defineProps<{ game: GamePage }>();
/** "changed" comes with every answer of the server, "close" when there is nothing left to do. */
const emit = defineEmits<{ changed: [GamePage]; close: [] }>();

const { busy, error, run } = useAction();
const languages: Language[] = ["de", "en"];
const language = ref<Language>(props.game.descriptionLanguage ?? session.user!.descriptionLanguage);
// Both keep what was typed while the other one is shown.
const drafts = reactive({ de: props.game.descriptions.de.text ?? "", en: props.game.descriptions.en.text ?? "" });
const isChanged = (l: Language) => drafts[l].trim() !== (props.game.descriptions[l].text ?? "").trim();
// A new text may arrive while the form is open. Drafts nobody typed in follow it.
watch(
  () => props.game.descriptions,
  (now, before) => {
    for (const l of languages) if (drafts[l].trim() === (before[l].text ?? "").trim()) drafts[l] = now[l].text ?? "";
  },
);
const field = ref<HTMLTextAreaElement | null>(null);
onMounted(() => field.value?.focus());

const save = () =>
  run(async () => {
    // Unchanged texts are left alone, saving them would be for nothing.
    for (const l of languages.filter(isChanged)) emit("changed", await api.setDescription(props.game.id, drafts[l], l));
    emit("close");
  });

const discard = () =>
  run(async () => {
    const chosen = language.value;
    const keepOpen = languages.some((l) => l !== chosen && isChanged(l));
    const page = await api.setDescription(props.game.id, "", chosen);
    drafts[chosen] = page.descriptions[chosen].text ?? "";
    emit("changed", page);
    if (!keepOpen) emit("close");
  });
</script>

<template>
  <form class="describe" @submit.prevent="save">
    <div class="actions choice" role="group" aria-label="Sprache des Textes">
      <button v-for="l in languages" :key="l" type="button" class="quiet" :aria-pressed="language === l" @click="language = l">
        {{ languageNames[l] }}
      </button>
    </div>
    <label>
      Beschreibung auf {{ languageNames[language] }}
      <textarea ref="field" v-model="drafts[language]" :lang="language" rows="12" maxlength="20000"></textarea>
      <small>Markdown: **fett**, *kursiv*, # Überschrift, - Liste, [Text](https://adresse)</small>
    </label>
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
    <div class="actions">
      <button :disabled="busy">Speichern</button>
      <button type="button" class="quiet" @click="emit('close')">Abbrechen</button>
      <button v-if="game.descriptions[language].isOwn" type="button" class="quiet" :disabled="busy" @click="discard">
        Eigene Beschreibung verwerfen
      </button>
    </div>
    <section v-if="drafts[language].trim()" aria-label="Vorschau">
      <small>Vorschau</small>
      <MarkdownText :text="drafts[language]" :lang="language" />
    </section>
  </form>
</template>
