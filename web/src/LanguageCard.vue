<script setup lang="ts">
import StatusNote from "./StatusNote.vue";
import { useAction } from "./lib/action";
import { api, languageNames, type Language } from "./lib/api";
import { session } from "./lib/session";

const { busy, error, run } = useAction();
const choose = (choice: Language) =>
  run(async () => {
    const user = session.user!;
    const before = user.descriptionLanguage;
    if (choice === before) return;
    // The choice shows at once, and goes back if the server does not take it.
    user.descriptionLanguage = choice;
    try {
      await api.setDescriptionLanguage(choice);
    } catch (e) {
      user.descriptionLanguage = before;
      throw e;
    }
  });
</script>

<template>
  <section class="card">
    <h2>Sprache der Beschreibungen</h2>
    <p>Fehlt ein Text in deiner Sprache, siehst du den in der anderen.</p>
    <div class="actions choice" role="group" aria-label="Sprache der Beschreibungen">
      <button
        v-for="(name, code) in languageNames"
        :key="code"
        class="quiet"
        :aria-pressed="session.user?.descriptionLanguage === code"
        :disabled="busy"
        @click="choose(code)"
      >
        {{ name }}
      </button>
    </div>
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
  </section>
</template>
