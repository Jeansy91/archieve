<script setup lang="ts">
import { computed, ref } from "vue";
import { useRoute, useRouter } from "vue-router";
import FoldArt from "../FoldArt.vue";
import StatusNote from "../StatusNote.vue";
import { useAction } from "../lib/action";
import { api } from "../lib/api";
import { leaveServer, session, signedIn } from "../lib/session";

const props = defineProps<{ mode: "setup" | "login" | "register" }>();

const texts = {
  setup: {
    title: "Willkommen bei Archieve",
    intro: "Lege dein Admin-Konto an. Das Token zeigt, dass der Server dir gehört. Andere lädst du danach per Link ein.",
    button: "Konto anlegen",
  },
  login: { title: "Anmelden", intro: "", button: "Anmelden" },
  register: {
    title: "Du bist eingeladen",
    intro: "Wähle einen Namen und ein Passwort für dein Konto.",
    button: "Konto anlegen",
  },
};
// The page that was asked for before signing in, see router.ts.
const state: unknown = history.state?.wanted;
const wanted = props.mode === "login" && typeof state === "string" && state.startsWith("/") ? state : null;
const text = computed(() => (wanted ? { ...texts.login, intro: "Danach geht es weiter zu der Seite, die du öffnen wolltest." } : texts[props.mode]));
const isNew = computed(() => props.mode !== "login");

const router = useRouter();
const route = useRoute();
const { busy, error, run } = useAction();
const token = ref("");
const name = ref("");
const password = ref("");

async function changeServer() {
  await leaveServer();
  await router.push({ name: "connect" });
}

const submit = () =>
  run(async () => {
    const user =
      props.mode === "setup"
        ? await api.setup(token.value, name.value, password.value)
        : props.mode === "register"
          ? await api.register(route.hash.slice(1), name.value, password.value)
          : await api.login(name.value, password.value);
    signedIn(user);
    await router.push(wanted ?? "/");
  });
</script>

<template>
  <main class="entry">
    <FoldArt />
    <div class="entry-form">
      <h1>{{ text.title }}</h1>
      <p v-if="text.intro">{{ text.intro }}</p>
      <form @submit.prevent="submit">
        <label v-if="mode === 'setup'">
          Token
          <input v-model="token" autocomplete="off" spellcheck="false" autocapitalize="off" required autofocus />
          <small>Steht im Log des Containers: <code>docker compose logs archieve</code></small>
        </label>
        <label>
          Name
          <input v-model="name" autocomplete="username" required maxlength="40" :autofocus="mode !== 'setup'" />
        </label>
        <label>
          Passwort
          <input
            v-model="password"
            type="password"
            :autocomplete="isNew ? 'new-password' : 'current-password'"
            :minlength="isNew ? 10 : undefined"
            required
          />
          <small v-if="isNew">Mindestens 10 Zeichen</small>
        </label>
        <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
        <button :disabled="busy">{{ text.button }}</button>
      </form>
      <p v-if="session.server" class="server">
        {{ session.server }}
        <button class="quiet" @click="changeServer">Anderer Server</button>
      </p>
    </div>
  </main>
</template>
