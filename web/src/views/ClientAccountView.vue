<script setup lang="ts">
import { useRouter } from "vue-router";
import LanguageCard from "../LanguageCard.vue";
import { session } from "../lib/session";

// Password and security are managed in the browser only.
const web = session.server + useRouter().resolve({ name: "account" }).href;
</script>

<template>
  <main class="page">
    <h1>Kontoeinstellungen</h1>

    <LanguageCard />

    <section class="card">
      <h2>Passwort und Sicherheit</h2>
      <p>Passwort, Zwei-Faktor-Anmeldung und Passkeys änderst du im Web. Beim ersten Mal meldest du dich dort an.</p>
      <a :href="web" target="_blank" rel="noopener noreferrer">Im Web öffnen</a>
    </section>
  </main>
</template>
