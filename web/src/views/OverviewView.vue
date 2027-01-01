<script setup lang="ts">
import { computed, onUnmounted, ref } from "vue";
import StatusNote from "../StatusNote.vue";
import { formatDate, useAction } from "../lib/action";
import { api } from "../lib/api";
import { countGames } from "../lib/games";
import { loadManage, manage, needsStartFile } from "../lib/manage";
import { wishNews } from "../lib/wishes";

const games = computed(() => manage.data?.games ?? []);

const todos = computed(() => {
  const clear = games.value.filter((g) => g.state === "clear").length;
  return [
    {
      count: games.value.filter((g) => g.state === "match").length,
      title: "Spiele ohne Zuordnung",
      text: "Archieve ist sich nicht sicher, welches Spiel es ist",
      action: "Zuordnen",
      to: { name: "admin-games", query: { ansicht: "zuordnung" } },
    },
    {
      count: games.value.filter(needsStartFile).length,
      title: "Spiele ohne Startdatei",
      text: clear ? `Bei ${clear} davon ist sie eindeutig` : "Bei keinem ist sie eindeutig",
      action: "Freigeben",
      to: { name: "admin-games", query: { ansicht: "installation", filter: "startdatei" } },
    },
    {
      count: wishNews.waiting,
      title: "Wünsche zu entscheiden",
      text: "Entscheide, was dazukommen soll",
      action: "Ansehen",
      to: { name: "admin-wishes" },
    },
  ].filter((todo) => todo.count);
});

const timeFormat = new Intl.DateTimeFormat("de-DE", { timeStyle: "short" });
const lastScan = computed(() => {
  const iso = manage.data?.lastScan;
  if (!iso) return "Seit dem Start des Servers noch nicht eingelesen";
  const at = new Date(iso);
  const day = at.toDateString() === new Date().toDateString() ? "heute" : formatDate(iso);
  return `Zuletzt eingelesen: ${day}, ${timeFormat.format(at)} Uhr`;
});

const { busy, error, run } = useAction();
const message = ref("");
const coversLoading = ref(false);

let timer = 0;
let isGone = false;
/** Covers are loaded in the background, and the library tells when they are there. */
async function watchCovers() {
  clearTimeout(timer);
  const { coversLoading: loading } = await api.library();
  coversLoading.value = loading;
  await loadManage();
  if (loading && !isGone) timer = window.setTimeout(() => watchCovers().catch(() => {}), 3000);
}
onUnmounted(() => {
  isGone = true;
  clearTimeout(timer);
});

const scan = () => {
  message.value = "";
  return run(async () => {
    const { added, missing, total } = await api.scanLibrary();
    await watchCovers();
    const changes = [added && `${countGames(added)} dazugekommen`, missing && `${countGames(missing)} nicht mehr da`];
    if (total || missing) message.value = `${changes.filter(Boolean).join(", ") || "Alles aktuell"}.`;
    else message.value = "Im Spieleordner liegt noch kein Spiel.";
  });
};
</script>

<template>
  <main class="page">
    <header class="head">
      <h1>Übersicht</h1>
      <p v-if="manage.data && todos.length">Das wartet auf dich.</p>
    </header>
    <StatusNote v-if="manage.data && !todos.length" kind="success" title="Alles erledigt" role="none">Im Moment wartet nichts auf dich.</StatusNote>
    <StatusNote v-if="manage.error" kind="error" large>{{ manage.error }}</StatusNote>
    <StatusNote v-else-if="!manage.data" kind="loading" large>Wird geladen …</StatusNote>
    <template v-else>
      <ul v-if="todos.length" class="todos">
        <li v-for="todo in todos" :key="todo.title">
          <strong>{{ todo.count }}</strong>
          <span>
            <b>{{ todo.title }}</b>
            <small>{{ todo.text }}</small>
          </span>
          <RouterLink class="button quiet" :to="todo.to" :aria-label="`${todo.action}: ${todo.title}`">{{ todo.action }}</RouterLink>
        </li>
      </ul>
      <section class="block" aria-labelledby="games-folder">
        <h2 id="games-folder">Spieleordner</h2>
        <div class="line">
          <span>
            <b v-for="folder in manage.data.folders" :key="folder">{{ folder }}</b>
            <small>{{ lastScan }}</small>
          </span>
          <button type="button" :aria-disabled="busy" @click="scan">{{ busy ? "Wird eingelesen …" : "Ordner einlesen" }}</button>
        </div>
        <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
        <StatusNote v-if="message" kind="success">
          {{ message }} <template v-if="coversLoading">Cover werden geladen …</template>
        </StatusNote>
        <StatusNote v-if="manage.data.coverProblem" kind="error">{{ manage.data.coverProblem }}</StatusNote>
      </section>
    </template>
  </main>
</template>
