<script setup lang="ts">
import { ref } from "vue";
import LanguageCard from "../LanguageCard.vue";
import PasskeyCard from "../PasskeyCard.vue";
import TwoFactorCard from "../TwoFactorCard.vue";
import StatusNote from "../StatusNote.vue";
import { useAction } from "../lib/action";
import { api } from "../lib/api";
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
</script>

<template>
  <main class="page">
    <h1>{{ session.user?.name }}</h1>
    <section class="card">
      <h2>Meine PCs</h2>
      <p>Hier siehst du, auf welchen PCs du Spiele aus dem Web installieren kannst.</p>
      <RouterLink to="/pcs">Meine PCs ansehen</RouterLink>
    </section>
    <LanguageCard />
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
    <TwoFactorCard />
    <PasskeyCard />
  </main>
</template>
