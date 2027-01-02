<script setup lang="ts">
import { onMounted, ref } from "vue";
import StatusNote from "../StatusNote.vue";
import { formatDate, useAction } from "../lib/action";
import { api, type Invite, type User } from "../lib/api";
import { session } from "../lib/session";

const { busy, error, run } = useAction();
const users = ref<User[]>([]);
const invites = ref<Invite[]>([]);
const link = ref("");
const copied = ref(false);

async function refresh() {
  [users.value, invites.value] = await Promise.all([api.users(), api.invites()]);
}
onMounted(() => run(refresh));

const invite = () =>
  run(async () => {
    const { token } = await api.createInvite();
    // The part after "#" never reaches a server, so the secret stays out of access logs.
    link.value = `${location.origin}/einladung#${token}`;
    copied.value = false;
    await refresh();
  });

async function copy() {
  // Browsers only offer the clipboard over HTTPS. Without it, the user copies the field by hand.
  await navigator.clipboard?.writeText(link.value);
  copied.value = !!navigator.clipboard;
}

const revoke = (id: string) =>
  run(async () => {
    await api.deleteInvite(id);
    link.value = "";
    await refresh();
  });

const toggleAdmin = (user: User) =>
  run(async () => {
    await api.setAdmin(user.id, !user.isAdmin);
    await refresh();
  });

const pendingDelete = ref("");
const pendingReset = ref("");
const ask = (id: string, reset = false) => {
  pendingDelete.value = reset ? "" : id;
  pendingReset.value = reset ? id : "";
};
const resetTwoFactor = (user: User) =>
  run(async () => {
    await api.resetTwoFactor(user.id);
    pendingReset.value = "";
    await refresh();
  });
const remove = (user: User) =>
  run(async () => {
    await api.deleteUser(user.id);
    pendingDelete.value = "";
    await refresh();
  });
</script>

<template>
  <main class="page">
    <h1>Nutzer</h1>
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>

    <section class="card">
      <ul class="rows">
        <li v-for="user in users" :key="user.id">
          <div>
            <strong>{{ user.name }}</strong>
            <span v-if="user.isAdmin" class="tag">Admin</span>
            <span v-if="user.twoFactor" class="tag">2FA</span>
            <small>dabei seit {{ formatDate(user.createdAt) }}</small>
          </div>
          <div v-if="user.id === session.user?.id"><small>Das bist du</small></div>
          <div v-else-if="pendingDelete === user.id" class="actions">
            <button class="danger" :disabled="busy" @click="remove(user)">Endgültig löschen</button>
            <button class="quiet" @click="pendingDelete = ''">Abbrechen</button>
          </div>
          <div v-else-if="pendingReset === user.id" class="actions">
            <button class="danger" :disabled="busy" @click="resetTwoFactor(user)">Wirklich zurücksetzen</button>
            <button class="quiet" @click="pendingReset = ''">Abbrechen</button>
          </div>
          <div v-else class="actions">
            <button class="quiet" :disabled="busy" @click="toggleAdmin(user)">
              {{ user.isAdmin ? "Adminrechte entziehen" : "Zum Admin machen" }}
            </button>
            <button v-if="user.twoFactor" class="quiet" @click="ask(user.id, true)">2FA zurücksetzen</button>
            <button class="quiet" @click="ask(user.id)">Löschen</button>
          </div>
        </li>
      </ul>
    </section>

    <section class="card">
      <h2>Einladungen</h2>
      <p>Jeder Link gilt 7 Tage und für genau ein Konto.</p>
      <button :disabled="busy" @click="invite">Einladungslink erstellen</button>
      <div v-if="link" class="link">
        <label>
          Schick diesen Link weiter. Er wird nur jetzt angezeigt.
          <input :value="link" readonly @focus="($event.target as HTMLInputElement).select()" />
        </label>
        <button class="quiet" @click="copy">{{ copied ? "Kopiert" : "Kopieren" }}</button>
      </div>
      <ul v-if="invites.length" class="rows">
        <li v-for="item in invites" :key="item.id">
          <div>
            Offene Einladung
            <small>erstellt am {{ formatDate(item.createdAt) }}, gültig bis {{ formatDate(item.expiresAt) }}</small>
          </div>
          <button class="quiet" :disabled="busy" @click="revoke(item.id)">Zurückziehen</button>
        </li>
      </ul>
    </section>
  </main>
</template>
