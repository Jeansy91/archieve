<script setup lang="ts">
import { computed, onMounted, ref } from "vue";
import GamePicture from "../GamePicture.vue";
import { formatDate, useAction } from "../lib/action";
import { api, type GamePage } from "../lib/api";
import { formatSize } from "../lib/games";
import { session } from "../lib/session";

const props = defineProps<{ id: string }>();

const { busy, error, run } = useAction();
const game = ref<GamePage | null>(null);
const searching = ref(false);

const facts = computed(() => {
  if (!game.value) return [];
  const { edition, genre, year, developer, addedAt, size } = game.value;
  return [
    ["Edition", edition],
    ["Genre", genre],
    ["Erschienen", year],
    ["Entwickler", developer],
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
          <button v-else-if="session.user?.isAdmin" class="quiet" @click="edit">
            {{ game.edition ? "Edition ändern" : "Edition angeben" }}
          </button>
        </aside>
      </div>
    </template>
    <div v-else-if="error" class="page">
      <p class="error" role="alert">{{ error }}</p>
      <RouterLink to="/">Alle Spiele</RouterLink>
    </div>
  </main>
</template>
