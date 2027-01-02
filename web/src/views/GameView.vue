<script setup lang="ts">
import { computed, onMounted, ref, watch } from "vue";
import { useRouter } from "vue-router";
import ExtrasTeaser from "../ExtrasTeaser.vue";
import FoldedText from "../FoldedText.vue";
import GameInstall from "../GameInstall.vue";
import GamePicture from "../GamePicture.vue";
import MediaIcon from "../MediaIcon.vue";
import MediaViewer from "../MediaViewer.vue";
import PictureStrip from "../PictureStrip.vue";
import RemoteInstall from "../RemoteInstall.vue";
import StatusNote from "../StatusNote.vue";
import SystemIcon from "../SystemIcon.vue";
import { formatDate, useAction } from "../lib/action";
import { api, type GamePage, type GameVersion, type GameVersions, type MatchLink } from "../lib/api";
import { inClient } from "../lib/client";
import { originOf } from "../lib/description";
import { formatSize } from "../lib/games";
import { shopName } from "../lib/matching";
import { manages, session } from "../lib/session";

const props = defineProps<{ id: string }>();

const { error, run } = useAction();
const game = ref<GamePage | null>(null);
const searching = ref(false);
// The first picture is the large one at the top of the page.
const shots = computed(() => (game.value?.pictures.slice(1) ?? []).map((address, i) => ({ key: address, name: `Bild ${i + 1}`, address })));
const viewing = ref<number | null>(null);
const broken = ref("");
function view(index: number) {
  broken.value = "";
  viewing.value = index;
}
const content = ref<GameVersions | null>(null);
const versions = computed(() => content.value?.versions);

const listOf = (isNewest: boolean) => {
  // A game without a version for Windows only has nothing to tell.
  const shown = versions.value?.filter((v) => v.version || v.system !== "windows" || versions.value!.length > 1);
  const list = shown?.filter((v) => v.isNewest === isNewest);
  return list?.length ? list : null;
};

const olderVersions = "Ältere Versionen";
const showOlder = ref(false);

const matchRow = "Zuordnung";
const picturesRow = "Bilder";
const shopOf = (entry: MatchLink) => shopName(entry.source) ?? entry.name ?? "Eintrag";

const facts = computed((): [string, string | number | GameVersion[]][] => {
  if (!game.value) return [];
  const { edition, genre, year, developer, addedAt, size, isGog, match } = game.value;
  const all: [string, string | number | GameVersion[] | null][] = [
    ["Edition", edition],
    ["Genre", genre],
    ["Erschienen", year],
    ["Entwickler", developer],
    ["Herkunft", isGog ? "GOG" : ""],
    // The links themselves come from the game, the number only decides whether the row shows.
    [matchRow, match.texts.length],
    [picturesRow, match.pictures.length],
    ["Version", listOf(true)],
    [olderVersions, listOf(false)],
    // Otherwise there is a button for it. The client tells more.
    ["Installieren", !inClient && versions.value?.length === 0 ? "Noch nicht möglich" : ""],
    ["Größe", formatSize(size)],
    ["Hinzugefügt", formatDate(addedAt)],
  ];
  return all.filter((fact): fact is [string, string | number | GameVersion[]] => !!fact[1]);
});

const origin = computed(() => originOf(game.value));

const router = useRouter();
const webEdit = computed(() => session.server + router.resolve({ name: "admin-game", params: { id: props.id } }).href);

async function load() {
  game.value = await api.game(props.id);
  if (!game.value.detailsPending) return;
  // What is known already shows at once, the rest follows.
  searching.value = true;
  try {
    game.value = await api.loadDetails(props.id);
  } finally {
    searching.value = false;
  }
}

// Loads run one after another, so that an older answer never replaces a newer one.
let loading = Promise.resolve();

onMounted(() => {
  loading = run(async () => {
    // The page is complete without them, for example while the drive is not connected.
    api.versions(props.id).then((found) => (content.value = found), () => {});
    await load();
  });
});

// In the client the language can change in the browser while the page is open.
watch(
  () => session.user?.descriptionLanguage,
  (language) => {
    // If it fails, the page stays as it is.
    if (language) loading = loading.then(load).catch(() => {});
  },
);
</script>

<template>
  <main>
    <template v-if="game">
      <div class="hero">
        <img v-if="game.pictures[0]" :src="game.pictures[0]" alt="" />
        <GamePicture v-else :game="game" wide />
        <img v-if="game.logo" class="logo" :src="game.logo" alt="" />
        <RouterLink to="/">Alle Spiele</RouterLink>
        <a v-if="inClient && session.user?.isAdmin && session.server" class="edit" :href="webEdit" target="_blank" rel="noopener noreferrer"><MediaIcon name="edit" />Im Web bearbeiten</a>
        <div class="planes">
          <div>
            <div>
              <h1 :class="{ long: game.title.length > 32 }">{{ game.title }}</h1>
              <p v-if="game.edition || game.genre || game.year">{{ [game.edition, game.genre, game.year].filter(Boolean).join(", ") }}</p>
            </div>
          </div>
          <div>
            <strong>{{ formatSize(game.size) }}</strong>
          </div>
        </div>
      </div>
      <!-- Shows under the top bar once the banner has scrolled away. The h1 names the page already. -->
      <div class="title-bar" aria-hidden="true">
        <img v-if="game.pictures[0]" :src="game.pictures[0]" alt="" />
        <GamePicture v-else :game="game" wide />
        <div class="planes">
          <div>
            <b>{{ game.title }}</b>
          </div>
          <div>
            <strong>{{ formatSize(game.size) }}</strong>
          </div>
        </div>
      </div>
      <div class="about">
        <div>
          <GameInstall v-if="inClient" :id="id" :title="game.title" :versions="content" :is-ready="game.isReady !== false" />
          <RemoteInstall v-else :id="id" :size="game.size" :versions="content" :is-ready="game.isReady !== false" />
          <div v-if="game.isReady === false && !inClient" class="doubt">
            <StatusNote kind="problem">Dieses Spiel ist noch nicht freigegeben.</StatusNote>
          </div>
          <div v-if="game.description" class="description">
            <FoldedText :text="game.description" :lang="game.descriptionLanguage ?? undefined">
              <p v-if="origin?.article" class="origin">
                <a :href="origin.article" title="Wikipedia, CC BY-SA 4.0" target="_blank" rel="noopener noreferrer">Quelle</a>
              </p>
            </FoldedText>
            <p v-if="origin?.other" class="origin">{{ origin.other }}</p>
          </div>
          <StatusNote v-else-if="searching" kind="loading">Beschreibung wird gesucht …</StatusNote>
          <StatusNote v-else-if="game.detailsPending" kind="empty">
            Die Beschreibung lässt sich gerade nicht laden. Schau in ein paar Minuten noch einmal vorbei.
          </StatusNote>
          <StatusNote v-else kind="empty" icon="text">Zu diesem Spiel gibt es noch keine Beschreibung.</StatusNote>
          <PictureStrip v-if="shots.length" :pictures="shots" @view="view" />
          <MediaViewer v-if="viewing !== null && shots[viewing]" v-model:index="viewing" :names="shots.map((s) => s.name)" :thumbs="shots.map((s) => s.address)" @close="viewing = null">
            <StatusNote v-if="broken === shots[viewing]!.address" kind="problem" role="alert">
              Dieses Bild lässt sich nicht anzeigen. Versuche es später noch einmal.
            </StatusNote>
            <img v-else class="own-size" :src="shots[viewing]!.address" :alt="shots[viewing]!.name" @error="broken = shots[viewing]!.address" />
          </MediaViewer>
          <ExtrasTeaser :id="id" />
        </div>
        <aside>
          <img v-if="game.cover" :src="game.cover" alt="" />
          <dl class="facts">
            <div v-for="[name, value] in facts" :key="name">
              <dt v-if="name === olderVersions && Array.isArray(value)">
                <button class="accordion" :aria-expanded="showOlder" @click="showOlder = !showOlder">
                  {{ value.length === 1 ? "1 ältere Version" : `${value.length} ältere Versionen` }}
                  <svg viewBox="0 0 24 24" aria-hidden="true"><path d="m6 9.5 6 6 6-6" /></svg>
                </button>
              </dt>
              <dt v-else>{{ name }}</dt>
              <dd v-if="name === matchRow || name === picturesRow">
                <template v-for="(entry, i) in name === matchRow ? game.match.texts : game.match.pictures" :key="entry.source">
                  <template v-if="i">, </template>
                  <a v-if="entry.address" :href="entry.address" :title="entry.name ?? undefined" target="_blank" rel="noopener noreferrer">{{ shopOf(entry) }}</a>
                  <span v-else :title="entry.name ?? undefined">{{ shopOf(entry) }}</span>
                </template>
              </dd>
              <dd v-else-if="Array.isArray(value)" v-show="name !== olderVersions || showOlder">
                <ul>
                  <li v-for="v in value" :key="`${v.system} ${v.version}`">{{ v.version }} <SystemIcon :system="v.system" /></li>
                </ul>
              </dd>
              <dd v-else>{{ value }}</dd>
            </div>
          </dl>
          <div v-if="manages" class="actions">
            <RouterLink class="button quiet" :to="{ name: 'admin-game', params: { id } }">In der Verwaltung bearbeiten</RouterLink>
          </div>
        </aside>
      </div>
    </template>
    <div v-else-if="error" class="page">
      <StatusNote kind="error" large>
        {{ error }}
        <template #actions><RouterLink to="/">Alle Spiele</RouterLink></template>
      </StatusNote>
    </div>
  </main>
</template>
