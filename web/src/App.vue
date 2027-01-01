<script setup lang="ts">
import { computed, ref, watch } from "vue";
import { useRouter } from "vue-router";
import AppLogo from "./AppLogo.vue";
import InstalledBar from "./InstalledBar.vue";
import MusicPlayer from "./MusicPlayer.vue";
import { useAction } from "./lib/action";
import { inClient } from "./lib/client";
import { installed } from "./lib/installed";
import { stop } from "./lib/player";
import { leaveServer, manages, session, signOut } from "./lib/session";
import { loadWishNews, wishNews } from "./lib/wishes";

const router = useRouter();
const { busy, error, run } = useAction();
const offline = ref(false);

router.onError(() => (offline.value = true));

// Without the server, installed games can still be started.
const barred = computed(() => inClient && installed.games.length > 0 && (offline.value || !!session.user));

watch(
  () => session.user,
  (user) => {
    if (!user) stop();
    if (!user && session.loaded) router.push({ name: "login" });
  },
);

watch([() => session.user?.id, () => router.currentRoute.value.fullPath], loadWishNews);

const wishCount = computed(() => wishNews.news + (manages.value ? wishNews.waiting : 0));
const wishLabel = computed(() => {
  if (!wishCount.value) return undefined;
  const { news, waiting } = wishNews;
  const parts = ["Wünsche"];
  if (news) parts.push(news === 1 ? "1 Neuigkeit" : `${news} Neuigkeiten`);
  if (manages.value && waiting) parts.push(waiting === 1 ? "1 wartet auf dich" : `${waiting} warten auf dich`);
  return parts.join(", ");
});

const reload = () => location.reload();

async function changeServer() {
  await leaveServer();
  location.reload();
}
</script>

<template>
  <!-- Without the bar, both boxes are as if they were not there. -->
  <div class="frame" :class="{ barred }">
    <InstalledBar v-if="barred" :offline="offline" />
    <div class="frame-page">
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
            <RouterLink to="/wuensche" :aria-label="wishLabel">
              Wünsche<span v-if="wishCount" class="tag" aria-hidden="true">{{ wishCount }}</span>
            </RouterLink>
            <RouterLink v-if="manages" to="/nutzer">Nutzer</RouterLink>
            <RouterLink v-if="manages" to="/zuordnung">Zuordnung</RouterLink>
            <RouterLink v-if="manages" to="/ki">KI</RouterLink>
            <RouterLink v-if="!inClient" to="/windows-client">Client</RouterLink>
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
    </div>
  </div>
</template>
