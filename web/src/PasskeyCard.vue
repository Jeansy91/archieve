<script setup lang="ts">
import { onMounted, ref } from "vue";
import PasskeyDialog from "./PasskeyDialog.vue";
import StatusNote from "./StatusNote.vue";
import { formatDate, useAction } from "./lib/action";
import { api, type Passkey } from "./lib/api";
import { passkeyProblem } from "./lib/passkeys";

const { busy, error, run } = useAction();
const passkeys = ref<Passkey[]>();
const adding = ref(false);
const added = ref(false);
const pendingDelete = ref("");
const problem = passkeyProblem();
const origin = location.origin;

const refresh = async () => {
  passkeys.value = await api.passkeys();
};
onMounted(() => run(refresh));

function add() {
  added.value = false;
  adding.value = true;
}

function saved() {
  added.value = true;
  void run(refresh);
}

const remove = (id: string) => {
  added.value = false;
  return run(async () => {
    await api.deletePasskey(id);
    pendingDelete.value = "";
    await refresh();
  });
};
</script>

<template>
  <section class="card passkeys">
    <h2>Passkeys</h2>
    <p>
      Mit einem Passkey meldest du dich per Fingerabdruck, Gesicht oder PIN deines Geräts an, ohne Passwort und Code. Dein
      Passwort gilt weiterhin.
    </p>
    <StatusNote v-if="!passkeys && busy" kind="loading">Wird geladen …</StatusNote>
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
    <StatusNote v-if="added" kind="success">Der Passkey ist hinzugefügt.</StatusNote>
    <StatusNote v-if="passkeys && !passkeys.length" kind="empty">Du hast noch keinen Passkey.</StatusNote>
    <ul v-else-if="passkeys" class="rows">
      <li v-for="item in passkeys" :key="item.id">
        <div>
          <strong>{{ item.name }}</strong>
          <small>
            angelegt am {{ formatDate(item.createdAt) }},
            {{ item.lastUsedAt ? `zuletzt benutzt am ${formatDate(item.lastUsedAt)}` : "noch nie benutzt" }}
          </small>
          <small v-if="item.origin !== origin">gilt nur unter {{ item.origin }}</small>
          <small v-if="pendingDelete === item.id">Lösche ihn auch auf deinem Gerät oder in deinem Passwortmanager.</small>
        </div>
        <div v-if="pendingDelete === item.id" class="actions">
          <button class="danger" :disabled="busy" @click="remove(item.id)">Endgültig löschen</button>
          <button class="quiet" @click="pendingDelete = ''">Abbrechen</button>
        </div>
        <button v-else class="quiet" @click="pendingDelete = item.id">Löschen</button>
      </li>
    </ul>
    <StatusNote v-if="problem" kind="empty">{{ problem }}</StatusNote>
    <button v-else :disabled="busy" @click="add">Passkey hinzufügen</button>
    <PasskeyDialog v-if="adding" @added="saved" @close="adding = false" />
  </section>
</template>
