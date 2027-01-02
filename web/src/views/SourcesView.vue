<script setup lang="ts">
import { computed, onMounted, reactive, ref } from "vue";
import { useAction } from "../lib/action";
import { api, type IgdbSettings } from "../lib/api";
import StatusNote from "../StatusNote.vue";

const { busy, error, run } = useAction();
/** What the server has. */
const stored = ref<IgdbSettings | null>(null);
/** What is being edited. */
const form = reactive({ clientId: "", clientSecret: "" });
const saved = ref("");

/** The server keeps its secret only for the same client ID. */
const keepsSecret = computed(() => !!stored.value?.hasSecret && form.clientId.trim() === stored.value.clientId);

function fill(settings: IgdbSettings) {
  stored.value = settings;
  form.clientId = settings.clientId ?? "";
  form.clientSecret = "";
}

onMounted(() => run(async () => fill(await api.igdb())));

function change(clientId: string | null, clientSecret: string | null, done: string) {
  saved.value = "";
  return run(async () => {
    fill(await api.setIgdb(clientId, clientSecret));
    saved.value = done;
  });
}

const save = () =>
  change(
    form.clientId.trim(),
    form.clientSecret.trim() || null,
    "Gespeichert. Archieve sucht unsichere Spiele jetzt auch bei IGDB.",
  );

const turnOff = () => change(null, null, "IGDB ist ausgeschaltet.");
</script>

<template>
  <main class="page sources">
    <h1>Quellen</h1>
    <p>
      Archieve sucht Angaben, Texte und Bilder bei Steam, GOG und Wikipedia. IGDB, eine große Spieledatenbank, kannst du
      dazunehmen. Sie hilft vor allem bei alten und seltenen Spielen, die kein Shop hat. Texte gibt es dort nur auf
      Englisch.
    </p>

    <section class="card">
      <h2>IGDB</h2>
      <template v-if="stored">
        <StatusNote v-if="stored.problem" kind="error">{{ stored.problem }}</StatusNote>
        <p>Für den Zugang brauchst du eine Client-ID und ein Client-Secret von Twitch:</p>
        <ol class="steps">
          <li>Lege ein kostenloses Twitch-Konto an und schalte die Zwei-Faktor-Anmeldung ein.</li>
          <li>
            Registriere unter
            <a href="https://dev.twitch.tv/console/apps" target="_blank" rel="noopener noreferrer">dev.twitch.tv/console/apps</a>
            eine Anwendung: OAuth Redirect URL <code>https://localhost</code>, Kategorie beliebig, Client-Typ „Vertraulich“.
          </li>
          <li>Kopiere die Client-ID und erzeuge mit „Neues Geheimnis“ das Client-Secret.</li>
        </ol>
        <p><small>IGDB ist nur für nicht kommerzielle Nutzung kostenlos.</small></p>
        <form @submit.prevent="save" @input="saved = ''">
          <label>
            Client-ID
            <input v-model="form.clientId" type="text" autocomplete="off" spellcheck="false" required />
          </label>
          <label>
            Client-Secret
            <input
              v-model="form.clientSecret"
              type="password"
              autocomplete="new-password"
              :placeholder="keepsSecret ? 'Gespeichert' : ''"
              :required="!keepsSecret"
            />
            <small v-if="keepsSecret">Client-Secret ist gespeichert. Leer lassen, um es zu behalten.</small>
          </label>
          <StatusNote v-if="busy" kind="loading">Einen Moment, das kann ein paar Sekunden dauern …</StatusNote>
          <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
          <StatusNote v-if="saved" kind="success">{{ saved }}</StatusNote>
          <div class="actions">
            <button :disabled="busy">Speichern</button>
            <button v-if="stored.clientId" type="button" class="quiet" :disabled="busy" @click="turnOff">
              IGDB ausschalten
            </button>
          </div>
        </form>
      </template>
      <StatusNote v-else-if="error" kind="error">{{ error }}</StatusNote>
      <StatusNote v-else kind="loading">Einstellungen werden geladen …</StatusNote>
    </section>
  </main>
</template>
