<script setup lang="ts">
import { computed, onMounted, ref } from "vue";
import StatusNote from "./StatusNote.vue";
import TwoFactorDialog from "./TwoFactorDialog.vue";
import { useAction } from "./lib/action";
import { api, type TwoFactorSecret, type TwoFactorStatus } from "./lib/api";
import { session } from "./lib/session";

const { busy, error, run } = useAction();
const status = ref<TwoFactorStatus>();
const dialog = ref<"setup" | "renew" | "disable">();
const secret = ref<TwoFactorSecret>();

const load = () =>
  run(async () => {
    status.value = await api.twoFactor();
    if (session.user) session.user.twoFactor = status.value.enabled;
  });
onMounted(load);

const setUp = () =>
  run(async () => {
    secret.value = await api.twoFactorSecret();
    dialog.value = "setup";
  });

function changed(enabled: boolean) {
  if (session.user) session.user.twoFactor = enabled;
  void load();
}

const left = computed(() => {
  const count = status.value?.recoveryCodesLeft ?? 0;
  if (count === 0) return "Du hast keine Wiederherstellungscodes mehr. Erstelle neue.";
  const codes = count === 1 ? "1 Wiederherstellungscode" : `${count} Wiederherstellungscodes`;
  return count <= 3 ? `Nur noch ${codes} übrig. Erstelle bald neue.` : `Noch ${codes} übrig.`;
});
</script>

<template>
  <section class="card">
    <h2>Zwei-Faktor-Anmeldung</h2>
    <p>
      Beim Anmelden gibst du zusätzlich zum Passwort einen Code aus einer Authenticator-App auf deinem Handy ein. So kommt
      niemand nur mit deinem Passwort in dein Konto.
    </p>
    <StatusNote v-if="!status && busy" kind="loading">Wird geladen …</StatusNote>
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
    <template v-if="status?.enabled">
      <StatusNote kind="success">Eingeschaltet</StatusNote>
      <StatusNote v-if="status.recoveryCodesLeft <= 3" kind="problem">{{ left }}</StatusNote>
      <p v-else>{{ left }}</p>
      <div class="actions">
        <button class="quiet" @click="dialog = 'renew'">Neue Wiederherstellungscodes</button>
        <button class="quiet" @click="dialog = 'disable'">Ausschalten</button>
      </div>
    </template>
    <button v-else-if="status" :disabled="busy" @click="setUp">Einrichten</button>
    <TwoFactorDialog v-if="dialog" :mode="dialog" :secret="secret" @changed="changed" @close="dialog = undefined" />
  </section>
</template>
