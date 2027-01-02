<script setup lang="ts">
import { computed, onMounted, onUnmounted } from "vue";
import { useRoute } from "vue-router";
import { loadManage, manage, needsStartFile } from "../lib/manage";
import { wishNews } from "../lib/wishes";

const route = useRoute();

const openGames = computed(
  () => manage.data?.games.filter((g) => g.state === "match" || needsStartFile(g)).length ?? 0,
);
const links = computed(() => [
  { to: "/verwaltung", title: "Übersicht", on: route.name === "admin" },
  { to: "/verwaltung/spiele", title: "Spiele", on: route.path.startsWith("/verwaltung/spiele"), count: openGames.value },
  { to: "/verwaltung/spieldateien", title: "Spieldateien", on: route.name === "admin-storage" },
  { to: "/verwaltung/wuensche", title: "Wünsche", on: route.name === "admin-wishes", count: wishNews.waiting },
  { to: "/verwaltung/nutzer", title: "Nutzer", on: route.name === "users" },
  { to: "/verwaltung/quellen", title: "Quellen", on: route.name === "admin-sources" },
  { to: "/verwaltung/ki", title: "KI", on: route.name === "ai" },
]);

/** Switching the tabs of a game keeps its page. Everything else starts anew. */
const pageKey = computed(() =>
  route.name === "admin-game" || route.name === "admin-versions" ? `game-${String(route.params.id)}` : route.path,
);

// Games are looked up in the background, so the page asks again, and sooner while archives are looked into.
let timer = 0;
let isGone = false;
async function poll() {
  clearTimeout(timer);
  await loadManage();
  if (isGone) return;
  clearTimeout(timer);
  const checking = manage.data?.games.some((g) => g.state === "checking");
  timer = window.setTimeout(poll, checking ? 3_000 : 15_000);
}
onMounted(poll);
onUnmounted(() => {
  isGone = true;
  clearTimeout(timer);
});
</script>

<template>
  <div class="shell">
    <nav class="sidebar" aria-label="Verwaltung">
      <RouterLink v-for="link in links" :key="link.to" :to="link.to" :class="{ on: link.on }">
        {{ link.title }}<span v-if="link.count">{{ link.count }}</span>
      </RouterLink>
    </nav>
    <RouterView v-slot="{ Component }">
      <component :is="Component" :key="pageKey" />
    </RouterView>
  </div>
</template>
