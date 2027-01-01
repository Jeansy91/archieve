<script setup lang="ts">
import { computed, onMounted, ref } from "vue";
import GamePicture from "../GamePicture.vue";
import VersionOrder from "../VersionOrder.vue";
import { formatDate, useAction } from "../lib/action";
import { api, type GamePage, type GameVersion, type GameVersions } from "../lib/api";
import { formatSize } from "../lib/games";
import { session } from "../lib/session";

const props = defineProps<{ id: string }>();

const { busy, error, run } = useAction();
const game = ref<GamePage | null>(null);
const searching = ref(false);
const content = ref<GameVersions | null>(null);
const versions = computed(() => content.value?.versions);
// Systems share the names, so each one is sorted once.
const versionNames = computed(() => [...new Set(versions.value?.flatMap((v) => v.version ?? []))]);
const sorting = ref(false);

const systems = { windows: "Windows", linux: "Linux", mac: "Mac" };
const namesOf = (list: GameVersion[]) => {
  // Windows is the normal case and only worth a word next to another system.
  const mixed = versions.value?.some((v) => v.system !== "windows");
  return list
    .filter((v) => v.version || mixed)
    .map((v) => [v.version, mixed && (v.version ? `(${systems[v.system]})` : systems[v.system])].filter(Boolean).join(" "))
    .join(", ");
};

const facts = computed(() => {
  if (!game.value) return [];
  const { edition, genre, year, developer, addedAt, size } = game.value;
  return [
    ["Edition", edition],
    ["Genre", genre],
    ["Erschienen", year],
    ["Entwickler", developer],
    ["Version", namesOf(versions.value?.filter((v) => v.isNewest) ?? [])],
    ["Ältere Versionen", namesOf(versions.value?.filter((v) => !v.isNewest) ?? [])],
    ["Installieren", versions.value?.length === 0 ? "Noch nicht möglich" : ""],
    ["Größe", formatSize(size)],
    ["Hinzugefügt", formatDate(addedAt)],
  ].filter(([, value]) => value);
});

const editing = ref(false);
const edition = ref("");
function edit() {
  edition.value = game.value?.edition ?? "";
  editing.value = true;
}
const save = () =>
  run(async () => {
    game.value = await api.setEdition(props.id, edition.value);
    editing.value = false;
  });

onMounted(() =>
  run(async () => {
    game.value = await api.game(props.id);
    // The page is complete without them, for example while the drive is not connected.
    api.versions(props.id).then((found) => (content.value = found), () => {});
    if (!game.value.detailsPending) return;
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
  <main>
    <template v-if="game">
      <div class="hero">
        <img v-if="game.pictures[0]" :src="game.pictures[0]" alt="" />
        <GamePicture v-else :game="game" wide />
        <RouterLink to="/">Alle Spiele</RouterLink>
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
      <div class="about">
        <div>
          <p v-if="game.description" class="description">{{ game.description }}</p>
          <p v-else-if="searching" role="status">Beschreibung wird gesucht …</p>
          <p v-else-if="game.detailsPending">Die Beschreibung lässt sich gerade nicht laden. Schau in ein paar Minuten noch einmal vorbei.</p>
          <p v-else>Zu diesem Spiel gibt es noch keine Beschreibung.</p>
          <div v-if="game.pictures.length > 1" class="shots">
            <div v-for="picture in game.pictures.slice(1)" :key="picture"><img :src="picture" alt="" loading="lazy" /></div>
          </div>
        </div>
        <aside>
          <img v-if="game.cover" :src="game.cover" alt="" />
          <dl class="facts">
            <div v-for="[name, value] in facts" :key="name!">
              <dt>{{ name }}</dt>
              <dd>{{ value }}</dd>
            </div>
          </dl>
          <form v-if="editing" @submit.prevent="save">
            <label>
              Edition
              <input v-model="edition" maxlength="60" placeholder="z. B. Gold Edition" @vue:mounted="({ el }: { el: unknown }) => (el as HTMLInputElement).focus()" />
              <small>Leer lassen, um sie zu entfernen.</small>
            </label>
            <p v-if="error" class="error" role="alert">{{ error }}</p>
            <div class="actions">
              <button :disabled="busy">Speichern</button>
              <button type="button" class="quiet" @click="editing = false">Abbrechen</button>
            </div>
          </form>
          <VersionOrder
            v-else-if="sorting"
            :id="id"
            :versions="versionNames"
            :sorted-by-hand="content!.isSortedByHand"
            @saved="(saved) => ((content = saved), (sorting = false))"
            @cancel="sorting = false"
          />
          <div v-else-if="session.user?.isAdmin" class="actions">
            <button class="quiet" @click="edit">
              {{ game.edition ? "Edition ändern" : "Edition angeben" }}
            </button>
            <button v-if="versionNames.length > 1" class="quiet" @click="sorting = true">Versionen sortieren</button>
          </div>
        </aside>
      </div>
    </template>
    <div v-else-if="error" class="page">
      <p class="error" role="alert">{{ error }}</p>
      <RouterLink to="/">Alle Spiele</RouterLink>
    </div>
  </main>
</template>
