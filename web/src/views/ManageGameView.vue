<script setup lang="ts">
import { computed, nextTick, onMounted, ref, useTemplateRef, watch } from "vue";
import { useRoute } from "vue-router";
import GamePicture from "../GamePicture.vue";
import ReleaseBar from "../ReleaseBar.vue";
import StatusNote from "../StatusNote.vue";
import { useAction } from "../lib/action";
import { api, ApiError, type GamePage } from "../lib/api";
import { loadManage, manage, stateTexts, useRelease } from "../lib/manage";
import { session } from "../lib/session";

const props = defineProps<{ id: string }>();
const route = useRoute();

const { error, run } = useAction();
const game = ref<GamePage | null>(null);
const searching = ref(false);
const entry = computed(() => manage.data?.games.find((g) => g.id === props.id) ?? null);

function changed(page: GamePage) {
  game.value = page;
  loadManage();
}
/** After a change that only the server knows the result of. */
async function reload() {
  try {
    const [page] = await Promise.all([api.game(props.id), loadManage()]);
    game.value = page;
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401) session.user = null;
  }
}
// Released in the background, or by somebody else.
watch(
  () => entry.value?.state,
  (state, before) => state && before && (state === "ready") !== game.value?.isReady && reload(),
);

const { note, busy, release, undo } = useRelease();
const heading = useTemplateRef("heading");
async function releaseGuess() {
  const { system, startFile } = entry.value!;
  if (await release([{ id: props.id, system: system!, path: startFile! }])) {
    await reload();
    await nextTick();
    document.getElementById("undo-release")?.focus();
  }
}
async function takeBack() {
  if (await undo()) {
    await reload();
    await nextTick();
    heading.value?.focus();
  }
}

const tabs = [
  { name: "admin-game", title: "Metadaten", text: "Was das Spiel ist" },
  { name: "admin-versions", title: "Versionen", text: "Was installiert und gestartet wird" },
];

onMounted(() =>
  run(async () => {
    const [page] = await Promise.all([api.game(props.id), loadManage()]);
    game.value = page;
    if (!page.detailsPending) return;
    // What is known already shows at once, the rest follows.
    searching.value = true;
    try {
      game.value = await api.loadDetails(props.id);
    } finally {
      searching.value = false;
    }
  }),
);
</script>

<template>
  <main class="page manage-page">
    <template v-if="game">
      <header class="game-head">
        <div class="cover"><GamePicture :game="game" /></div>
        <div>
          <h1 ref="heading" tabindex="-1">{{ game.title }}</h1>
          <small>{{ [game.edition, game.year, game.folder && `Ordner: ${game.folder}`].filter(Boolean).join(", ") }}</small>
          <div class="tools">
            <strong v-if="entry" :class="{ success: entry.state === 'ready' }">{{ stateTexts[entry.state] }}</strong>
            <RouterLink v-if="game.isReady" class="button quiet" :to="{ name: 'game', params: { id } }">Spielseite ansehen</RouterLink>
            <button
              v-else-if="entry?.state === 'clear' && entry.startFile && route.name === 'admin-game'"
              type="button"
              :aria-disabled="busy.size > 0"
              @click="releaseGuess"
            >
              Freigeben
            </button>
          </div>
        </div>
      </header>
      <nav class="tabs two" aria-label="Bereich">
        <RouterLink v-for="tab in tabs" :key="tab.name" :to="{ name: tab.name, params: { id } }" class="button tab">
          <span>{{ tab.title }}<small>{{ tab.text }}</small></span>
        </RouterLink>
      </nav>
      <RouterView v-slot="{ Component }">
        <component :is="Component" :key="route.name" :id="id" :game="game" :entry="entry" :searching="searching" @changed="changed" @reload="reload" />
      </RouterView>
      <ReleaseBar :note="note" :busy="busy.size > 0" @undo="takeBack" />
    </template>
    <template v-else>
      <h1>Spiel</h1>
      <StatusNote v-if="error" kind="error" large>
        {{ error }}
        <template #actions><RouterLink :to="{ name: 'admin-games' }">Alle Spiele verwalten</RouterLink></template>
      </StatusNote>
      <template v-else>
        <StatusNote kind="loading" large>Wird geladen …</StatusNote>
        <RouterLink :to="{ name: 'admin-games' }">Alle Spiele verwalten</RouterLink>
      </template>
    </template>
  </main>
</template>
