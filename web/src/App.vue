<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from "vue";
import { useRouter } from "vue-router";
import InstalledBar from "./InstalledBar.vue";
import MusicPlayer from "./MusicPlayer.vue";
import SignOutDialog from "./SignOutDialog.vue";
import StartProblemDialog from "./StartProblemDialog.vue";
import TopBar from "./TopBar.vue";
import { useAction } from "./lib/action";
import { inClient } from "./lib/client";
import { loadInstalls } from "./lib/installs";
import { installed } from "./lib/installed";
import { stop } from "./lib/player";
import { leaveServer, refreshUser, session, signOut } from "./lib/session";
import { loadWishNews } from "./lib/wishes";

const router = useRouter();
const { busy, error, run } = useAction();
const offline = ref(false);
const confirmingSignOut = ref(false);

function askSignOut() {
  error.value = "";
  confirmingSignOut.value = true;
}

router.onError(() => (offline.value = true));

// Without the server, installed games can still be started.
const barred = computed(() => inClient && installed.games.length > 0 && (offline.value || !!session.user));

watch(
  () => session.user,
  (user) => {
    if (!user) {
      stop();
      confirmingSignOut.value = false;
    }
    if (!user && session.loaded) router.push({ name: "login" });
  },
);

watch([() => session.user?.id, () => router.currentRoute.value.fullPath], () => {
  void loadWishNews();
  void loadInstalls();
});

// Coming back from the browser, where the account may have changed.
if (inClient) {
  onMounted(() => window.addEventListener("focus", refreshUser));
  onUnmounted(() => window.removeEventListener("focus", refreshUser));
}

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
        <TopBar v-if="session.user" @sign-out="askSignOut" />
        <RouterView v-slot="{ Component }">
          <!-- The library stays alive, so that going back leads to the same place in it, but only until signing out. -->
          <KeepAlive :include="session.user ? 'LibraryView' : []">
            <!-- The administration is one page with its own parts, see AdminLayout.vue. -->
            <component :is="Component" :key="$route.matched[0]?.path === '/verwaltung' ? '/verwaltung' : $route.path" />
          </KeepAlive>
        </RouterView>
        <MusicPlayer />
        <SignOutDialog
          v-if="confirmingSignOut && session.user"
          :busy="busy"
          :error="error"
          @close="confirmingSignOut = false"
          @sign-out="run(signOut)"
        />
      </template>
      <StartProblemDialog v-if="inClient" :offline="offline" />
    </div>
  </div>
</template>
