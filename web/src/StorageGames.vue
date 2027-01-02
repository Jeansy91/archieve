<script setup lang="ts">
import { computed, nextTick, ref, useId, watch } from "vue";
import { RouterLink } from "vue-router";
import GamePicture from "./GamePicture.vue";
import SelectBox from "./SelectBox.vue";
import StatusNote from "./StatusNote.vue";
import { ApiError, told } from "./lib/api";
import { client, type InstalledGame } from "./lib/client";
import { collator, countGames, formatSize } from "./lib/games";
import { pictureOf, progressOf, refresh } from "./lib/installed";
import { sizes } from "./lib/storage";

/** The games of one games folder, to see what takes the space and to remove some. */
const props = defineProps<{ games: InstalledGame[] }>();

const uid = useId();
const order = ref("size");
const orders = [
  { value: "size", label: "Größe" },
  { value: "played", label: "Zuletzt gespielt" },
  { value: "name", label: "Name" },
];

const dateFormat = new Intl.DateTimeFormat("de-DE", { dateStyle: "long" });

/** What is going on with a game. Nothing for one that is just there. */
function stateOf({ status, update, ...game }: InstalledGame) {
  if (status === "running") return "Läuft gerade";
  if (update) {
    if (update.status === "failed") return "Update unterbrochen";
    return update.status === "waiting" ? "Update wartet" : `Update: ${progressOf(update)}`;
  }
  if (status === "ready") return null;
  if (status === "waiting") return "Wartet";
  return status === "failed" ? "Installation unterbrochen" : progressOf({ status, ...game, update });
}

/** Only what is installed can be removed, and nothing that is in use. */
const isFree = ({ status, update }: InstalledGame) => status === "ready" && (!update || update.status === "failed");

const rows = computed(() => {
  const value = (game: InstalledGame) =>
    order.value === "size" ? (sizes[game.id] ?? -1) : order.value === "played" ? (game.lastPlayed ?? -1) : 0;
  return [...props.games]
    .sort((a, b) => value(b) - value(a) || collator.compare(a.title, b.title))
    .map((game) => ({ game, state: stateOf(game), free: isFree(game), size: sizes[game.id] }));
});

const picked = ref(new Set<string>());
// A game that is gone, started or updating drops out of the selection.
const chosen = computed(() => rows.value.filter((row) => row.free && picked.value.has(row.game.id)));
watch(chosen, (now) => {
  if (now.length !== picked.value.size) picked.value = new Set(now.map((row) => row.game.id));
});
function pick(id: string) {
  if (!picked.value.delete(id)) picked.value.add(id);
}

const summary = computed(() => {
  const count = `${countGames(chosen.value.length)} ausgewählt`;
  if (chosen.value.some((row) => typeof row.size !== "number")) return count;
  return `${count}, ${formatSize(chosen.value.reduce((sum, row) => sum + row.size!, 0))}`;
});

const root = ref<HTMLElement | null>(null);
const focus = async (selector: string) => {
  await nextTick();
  root.value?.querySelector<HTMLElement>(selector)?.focus();
};

const confirming = ref(false);
/** What is being removed right now, in words. Empty when nothing is. */
const progress = ref("");
const failures = ref<{ id: string; title: string; message: string }[]>([]);

function ask() {
  failures.value = [];
  confirming.value = true;
  void focus("[data-back]");
}
function back() {
  confirming.value = false;
  void focus("[data-uninstall]");
}
watch(
  () => chosen.value.length,
  (count) => count || (confirming.value = false),
);

/** One after the other. A game that cannot be removed holds up none of the others. */
async function uninstall() {
  const wanted = chosen.value.map(({ game }) => game);
  confirming.value = false;
  for (const [i, { id, title }] of wanted.entries()) {
    progress.value = wanted.length === 1 ? `${title} wird deinstalliert …` : `${i + 1} von ${wanted.length}: ${title} wird deinstalliert …`;
    if (!i) void focus(".progress-note");
    try {
      await told(client.uninstall(id));
      picked.value.delete(id);
    } catch (e) {
      if (!(e instanceof ApiError)) throw e;
      failures.value.push({ id, title, message: e.message });
    }
  }
  const held = root.value?.contains(document.activeElement);
  await refresh();
  progress.value = "";
  await nextTick();
  if (held && (document.activeElement === document.body || !document.activeElement))
    (root.value?.querySelector<HTMLElement>("[data-uninstall]") ?? root.value?.querySelector<HTMLElement>("h4") ?? root.value)?.focus();
}
</script>

<template>
  <div ref="root" class="storage-games" tabindex="-1">
    <template v-if="games.length">
      <div class="storage-title">
        <h4 tabindex="-1">Spiele <small>{{ games.length }}</small></h4>
        <div class="order">
          <label :for="`${uid}-order`">Sortieren</label>
          <SelectBox :id="`${uid}-order`" v-model="order" :options="orders" />
        </div>
      </div>
      <ul class="storage-rows">
        <li v-for="{ game, state, free, size } in rows" :key="game.id" :class="{ picked: free && picked.has(game.id) }">
          <span class="cover"><GamePicture :game="pictureOf(game)" /></span>
          <div class="text">
            <RouterLink :to="{ name: 'game', params: { id: game.id } }">{{ game.title }}</RouterLink>
            <small v-if="state">{{ state }}</small>
            <small v-else-if="game.lastPlayed !== null">Zuletzt gespielt am {{ dateFormat.format(game.lastPlayed) }}</small>
          </div>
          <span class="size">
            <template v-if="typeof size === 'number'">{{ formatSize(size) }}</template>
            <small v-else-if="size === undefined">wird ermittelt …</small>
            <small v-else>Größe unbekannt</small>
          </span>
          <label class="check">
            <input
              type="checkbox"
              :checked="free && picked.has(game.id)"
              :disabled="!free || !!progress"
              :aria-label="`${game.title} auswählen`"
              @change="pick(game.id)"
              @keydown.enter.prevent="pick(game.id)"
            />
          </label>
        </li>
      </ul>
    </template>
    <StatusNote v-else kind="empty" icon="folder">Hier liegen noch keine Spiele.</StatusNote>

    <!-- One bar, so that what failed is not hidden behind it. -->
    <div v-if="progress || chosen.length || failures.length" class="selection">
      <StatusNote v-if="failures.length && !progress" kind="error">
        <span v-for="failure in failures" :key="failure.id" class="failure">
          <b>{{ failure.title }}:</b> {{ failure.message }}
        </span>
      </StatusNote>
      <div v-if="progress" class="progress-note" tabindex="-1">
        <StatusNote kind="loading">{{ progress }}</StatusNote>
      </div>
      <template v-else-if="confirming">
        <p>
          <strong>{{ summary }}</strong>
          {{ chosen.length === 1 ? "Der Ordner des Spiels wird ganz gelöscht" : "Die Ordner der Spiele werden ganz gelöscht" }},
          auch Spielstände, die darin liegen.
        </p>
        <div class="actions">
          <button class="danger" @click="uninstall">Jetzt deinstallieren</button>
          <button class="quiet" data-back @click="back">Abbrechen</button>
        </div>
      </template>
      <template v-else-if="chosen.length">
        <p role="status"><strong>{{ summary }}</strong></p>
        <button class="danger" data-uninstall @click="ask">Deinstallieren</button>
      </template>
    </div>
  </div>
</template>
