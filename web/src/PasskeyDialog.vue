<script setup lang="ts">
import { ref, useId } from "vue";
import ModalDialog from "./ModalDialog.vue";
import StatusNote from "./StatusNote.vue";
import { useAction } from "./lib/action";
import { api } from "./lib/api";
import { createPasskey } from "./lib/passkeys";
import { session } from "./lib/session";

const emit = defineEmits<{ close: []; added: [] }>();

function deviceName() {
  const agent = navigator.userAgent;
  if (/iPhone/.test(agent)) return "iPhone";
  // An iPad says that it is a Mac.
  if (/iPad/.test(agent) || (/Macintosh/.test(agent) && navigator.maxTouchPoints > 1)) return "iPad";
  if (/Android/.test(agent)) return "Android";
  if (/Windows/.test(agent)) return "Windows";
  if (/Macintosh/.test(agent)) return "Mac";
  if (/Linux/.test(agent)) return "Linux";
  return "Passkey";
}

const { busy, error, run } = useAction();
const form = useId();
const name = ref(deviceName());
const password = ref("");
const code = ref("");

const submit = () =>
  run(async () => {
    const given = /^[\d\s]+$/.test(code.value) ? code.value.replace(/\s/g, "") : code.value.trim();
    const { token, options } = await api.passkeyOptions(password.value, session.user?.twoFactor ? given : undefined);
    try {
      await api.addPasskey(token, name.value, await createPasskey(options));
    } catch (e) {
      // The code is used up now.
      code.value = "";
      throw e;
    }
    emit("added");
    emit("close");
  });
</script>

<template>
  <ModalDialog title="Passkey hinzufügen" :busy="busy" @close="emit('close')">
    <p>Nach „Weiter“ fragt dich dein Browser, wo der Passkey gespeichert werden soll.</p>
    <form :id="form" @submit.prevent="submit">
      <label>
        Dein Passwort
        <input v-model="password" type="password" autocomplete="current-password" required />
      </label>
      <label v-if="session.user?.twoFactor">
        Code
        <input v-model="code" autocomplete="one-time-code" spellcheck="false" autocapitalize="off" required />
        <small>Aus der Authenticator-App oder ein Wiederherstellungscode</small>
      </label>
      <label>
        Name
        <input v-model="name" autocomplete="off" maxlength="40" required />
        <small>Damit du ihn wiedererkennst</small>
      </label>
    </form>
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>

    <template #actions>
      <button type="button" class="quiet" :disabled="busy" @click="emit('close')">Abbrechen</button>
      <button type="submit" :form="form" :disabled="busy">Weiter</button>
    </template>
  </ModalDialog>
</template>
