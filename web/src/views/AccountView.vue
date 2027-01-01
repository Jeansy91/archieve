<script setup lang="ts">
import { ref } from "vue";
import StatusNote from "../StatusNote.vue";
import { useAction } from "../lib/action";
import { api, languageNames, type Language } from "../lib/api";
import { inClient } from "../lib/client";
import { session } from "../lib/session";

const { busy, error, run } = useAction();
const current = ref("");
const next = ref("");
const saved = ref(false);

const submit = () => {
  saved.value = false;
  return run(async () => {
    await api.changePassword(current.value, next.value);
    current.value = next.value = "";
    saved.value = true;
  });
};

const language = useAction();
const choose = (choice: Language) =>
  language.run(async () => {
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
  <main class="page">
    <h1>{{ session.user?.name }}</h1>
    <section v-if="!inClient" class="card">
      <h2>Meine PCs</h2>
      <p>Hier siehst du, auf welchen PCs du Spiele aus dem Web installieren kannst.</p>
      <RouterLink to="/pcs">Meine PCs ansehen</RouterLink>
    </section>
    <section class="card">
      <h2>Sprache der Beschreibungen</h2>
      <p>Fehlt ein Text in deiner Sprache, siehst du den in der anderen.</p>
      <div class="actions choice" role="group" aria-label="Sprache der Beschreibungen">
        <button
          v-for="(name, code) in languageNames"
          :key="code"
          class="quiet"
          :aria-pressed="session.user?.descriptionLanguage === code"
          :disabled="language.busy.value"
          @click="choose(code)"
        >
          {{ name }}
        </button>
      </div>
      <StatusNote v-if="language.error.value" kind="error">{{ language.error.value }}</StatusNote>
    </section>
    <section class="card">
      <h2>Passwort ändern</h2>
      <p>Alle anderen Geräte werden dabei abgemeldet.</p>
      <form @submit.prevent="submit">
        <label>
          Aktuelles Passwort
          <input v-model="current" type="password" autocomplete="current-password" required />
        </label>
        <label>
          Neues Passwort
          <input v-model="next" type="password" autocomplete="new-password" minlength="10" required />
          <small>Mindestens 10 Zeichen</small>
        </label>
        <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
        <StatusNote v-if="saved" kind="success">Dein Passwort ist geändert.</StatusNote>
        <button :disabled="busy">Passwort ändern</button>
      </form>
    </section>
  </main>
</template>
