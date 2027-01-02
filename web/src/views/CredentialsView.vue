<script setup lang="ts">
import { computed, nextTick, ref, useTemplateRef } from "vue";
import { useRoute, useRouter } from "vue-router";
import FoldArt from "../FoldArt.vue";
import StatusNote from "../StatusNote.vue";
import { useAction } from "../lib/action";
import { api, ApiError, type User } from "../lib/api";
import { inClient } from "../lib/client";
import { getPasskey, passkeyProblem } from "../lib/passkeys";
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

const passkeys = props.mode === "login" && !inClient && !passkeyProblem();
const router = useRouter();
const route = useRoute();
const { busy, error, run } = useAction();
const token = ref("");
const name = ref("");
const password = ref("");

// The second step of signing in, for accounts with two-factor authentication.
const second = ref(false);
const recovery = ref(false);
const code = ref("");
const codeInput = useTemplateRef("codeInput");
const passwordInput = useTemplateRef("passwordInput");

const heading = computed(() => (second.value ? "Code eingeben" : text.value.title));
const intro = computed(() => {
  if (!second.value) return text.value.intro;
  return recovery.value
    ? "Gib einen deiner Wiederherstellungscodes ein. Jeder funktioniert nur einmal."
    : "Öffne deine Authenticator-App und gib den Code für Archieve ein.";
});

async function focusCode() {
  await nextTick();
  codeInput.value?.focus();
}

function switchCode() {
  recovery.value = !recovery.value;
  code.value = error.value = "";
  void focusCode();
}

async function back() {
  second.value = recovery.value = false;
  code.value = password.value = error.value = "";
  await nextTick();
  passwordInput.value?.focus();
}

/** Nothing comes back if the second step has to be shown first. */
async function login(): Promise<User | undefined> {
  // Authenticator apps show the code in groups.
  const given = recovery.value ? code.value.trim() : code.value.replace(/\s/g, "");
  try {
    return await api.login(name.value, password.value, second.value ? given : undefined);
  } catch (e) {
    if (!(e instanceof ApiError && e.secondFactor)) throw e;
    const first = !second.value;
    second.value = true;
    code.value = "";
    void focusCode();
    // That a code is missing is what the second step says itself. That it is blocked is not.
    if (first && e.status !== 429) return;
    throw e;
  }
}

async function enter(user: User) {
  signedIn(user);
  await router.push(wanted ?? "/");
}

const withPasskey = () =>
  run(async () => {
    const { token, options } = await api.passkeyLoginOptions();
    await enter(await api.passkeyLogin(token, await getPasskey(options)));
  });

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
          : await login();
    if (user) await enter(user);
  });
</script>

<template>
  <main class="entry">
    <FoldArt />
    <div class="entry-form">
      <h1>{{ heading }}</h1>
      <p v-if="intro">{{ intro }}</p>
      <form v-if="!second" @submit.prevent="submit">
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
            ref="passwordInput"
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
        <button v-if="passkeys" type="button" class="quiet" :disabled="busy" @click="withPasskey">Mit Passkey anmelden</button>
      </form>
      <form v-else @submit.prevent="submit">
        <label v-if="recovery">
          Wiederherstellungscode
          <input key="recovery" ref="codeInput" v-model="code" autocomplete="off" spellcheck="false" autocapitalize="off" required />
        </label>
        <label v-else>
          Code
          <input key="totp" ref="codeInput" v-model="code" autocomplete="one-time-code" inputmode="numeric" required />
        </label>
        <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
        <button :disabled="busy">Anmelden</button>
        <div class="actions">
          <button type="button" class="quiet" :disabled="busy" @click="switchCode">
            {{ recovery ? "Code aus der App verwenden" : "Wiederherstellungscode verwenden" }}
          </button>
          <button type="button" class="quiet" :disabled="busy" @click="back">Zurück</button>
        </div>
      </form>
      <p v-if="session.server" class="server">
        {{ session.server }}
        <button class="quiet" @click="changeServer">Anderer Server</button>
      </p>
    </div>
  </main>
</template>
