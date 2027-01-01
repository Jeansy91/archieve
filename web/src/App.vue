<script setup lang="ts">
import { ref, watch } from "vue";
import { useRouter } from "vue-router";
import AppLogo from "./AppLogo.vue";
import MusicPlayer from "./MusicPlayer.vue";
import { useAction } from "./lib/action";
import { stop } from "./lib/player";
import { leaveServer, session, signOut } from "./lib/session";

const router = useRouter();
const { busy, error, run } = useAction();
const offline = ref(false);

router.onError(() => (offline.value = true));

watch(
  () => session.user,
  (user) => {
    if (!user) stop();
    if (!user && session.loaded) router.push({ name: "login" });
  },
);

const reload = () => location.reload();

async function changeServer() {
  await leaveServer();
  location.reload();
}
</script>

<template>
  <main v-if="offline" class="card narrow">
    <h1>Der Server ist nicht erreichbar</h1>
    <p>Prüfe, ob Archieve läuft, und versuche es dann noch einmal.</p>
    <div class="actions">
      <button @click="reload">Noch einmal versuchen</button>
      <button v-if="session.server" class="quiet" @click="changeServer">Anderer Server</button>
    </div>
  </main>
  <template v-else>
    <header v-if="session.user" class="topbar">
      <RouterLink to="/" class="brand"><AppLogo />Archieve</RouterLink>
      <nav>
        <RouterLink to="/">Bibliothek</RouterLink>
        <RouterLink v-if="session.user.isAdmin" to="/nutzer">Nutzer</RouterLink>
        <RouterLink to="/konto">{{ session.user.name }}</RouterLink>
        <button class="quiet" :disabled="busy" @click="run(signOut)">Abmelden</button>
      </nav>
    </header>
    <p v-if="error" class="error" role="alert">{{ error }}</p>
    <RouterView v-slot="{ Component }">
      <!-- The library stays alive, so that going back leads to the same place in it, but only until signing out. -->
      <KeepAlive :include="session.user ? 'LibraryView' : []">
        <component :is="Component" :key="$route.path" />
      </KeepAlive>
    </RouterView>
    <MusicPlayer />
  </template>
</template>
