<script setup lang="ts">
import { computed, nextTick, reactive, ref, useId, watch } from "vue";
import AddDrive from "./AddDrive.vue";
import StatusNote from "./StatusNote.vue";
import StorageGames from "./StorageGames.vue";
import { useAction } from "./lib/action";
import { told } from "./lib/api";
import { client, type DriveSpace } from "./lib/client";
import { formatSize } from "./lib/games";
import { installed, refresh, system } from "./lib/installed";
import { drives, loadDrive, measure, outdateSizes, sizes, sizeState } from "./lib/storage";

/** The folders of the list, then those that still hold games although they are not in it anymore. */
const groups = computed(() => {
  const listed = installed.folders.map((f) => f.path);
  const others = [...new Set(installed.games.map((g) => g.folder))].filter((path) => !listed.includes(path)).sort();
  return [...listed, ...others].map((path) => ({
    path,
    folder: installed.folders.find((f) => f.path === path),
    games: installed.games.filter((g) => g.folder === path),
  }));
});
type Group = (typeof groups.value)[number];

const uid = useId();
const section = ref<HTMLElement | null>(null);

const opened = reactive<Record<string, boolean>>({});
watch(
  () => JSON.stringify(groups.value.map((g) => g.path)),
  async () => {
    // With one folder, that is the default one.
    for (const { path } of groups.value) opened[path] ??= path === installed.folder;
    // A folder that is not in the list goes away with its last game, and the focus with it.
    const held = section.value?.contains(document.activeElement);
    await nextTick();
    if (held && document.activeElement === document.body) focusRow(null);
  },
  { immediate: true },
);

const contents = (list: Group[]) =>
  JSON.stringify(list.map((g) => [g.path, g.games.map((game) => [game.id, sizeState(game)])]));
// As text, because the overview is replaced with every bit of progress.
watch(
  () => contents(groups.value),
  () => groups.value.forEach((g) => loadDrive(g.path)),
  { immediate: true },
);
outdateSizes();
watch(
  () => contents(groups.value.filter((g) => opened[g.path])),
  () => groups.value.filter((g) => opened[g.path]).forEach((g) => void measure(g.path, g.games)),
  { immediate: true },
);

function nameOf(path: string) {
  const drive = drives[path];
  if (!drive) return path;
  const root = system === "windows" ? drive.root.replace(/\\$/, "") : drive.root;
  return drive.name ? `${root} ${drive.name}` : root;
}

function spaceOf(path: string) {
  const drive = drives[path];
  if (drive === undefined) return "";
  return drive ? `${formatSize(drive.free)} von ${formatSize(drive.total)} frei` : "Nicht erreichbar";
}

/** The parts of the bar. Without all sizes, it cannot be told what of the used space is something else. */
function partsOf({ games }: Group, { free, total }: DriveSpace) {
  const pending = games.some((g) => sizes[g.id] === undefined);
  const own = games.reduce((sum, g) => sum + (sizes[g.id] ?? 0), 0);
  const used = Math.max(0, total - free);
  const parts = pending
    ? [{ kind: "other", label: "Belegt", bytes: used }]
    : [
        { kind: "games", label: "Spiele", bytes: own },
        { kind: "other", label: "Anderes", bytes: Math.max(0, used - own) },
      ];
  return { pending, parts: [...parts, { kind: "free", label: "Frei", bytes: free }] };
}
const bars = computed(() =>
  Object.fromEntries(groups.value.map((g) => [g.path, drives[g.path] ? partsOf(g, drives[g.path]!) : null])),
);

const { busy, error, run } = useAction();

/** To a button of this folder, or to the one below the list if the button is gone. */
function focusRow(path: string | null, selector = "button") {
  const rows = [...section.value!.querySelectorAll<HTMLElement>("[data-path]")];
  const found = rows.find((row) => row.dataset.path === path)?.querySelector<HTMLElement>(selector);
  (found ?? section.value!.querySelector<HTMLElement>("[data-add]"))?.focus();
}

/** Path of the folder that waits for the confirmation to be removed. */
const pending = ref("");
/** What is to tell about games that stay in a folder which was replaced. */
const kept = ref("");
/** The folder that the notes belong to. */
const noted = ref("");
const noteIsBelow = computed(() => !installed.folders.some((f) => f.path === noted.value));

/** An action can disable or remove the focused button. `next` says where the focus goes then. */
async function act(path: string, work: () => Promise<unknown>, next: () => void) {
  const held = section.value?.contains(document.activeElement);
  kept.value = "";
  noted.value = path;
  await run(async () => {
    try {
      await told(work());
    } finally {
      await refresh();
    }
  });
  await nextTick();
  if (held && document.activeElement === document.body) next();
}

const adding = ref(false);
function add() {
  pending.value = kept.value = error.value = "";
  adding.value = true;
}

function change(path: string) {
  const games = installed.folders.find((f) => f.path === path)!.games;
  let chosen: string | null = null;
  pending.value = "";
  void act(
    path,
    async () => {
      chosen = await client.changeGamesFolder(path);
      if (chosen === null || chosen === path) return;
      // It takes the place of the other one, and stays open like that.
      opened[chosen] = true;
      noted.value = chosen;
      if (!games) return;
      kept.value =
        games === 1
          ? `Das Spiel in ${path} bleibt dort und funktioniert weiter.`
          : `Die ${games} Spiele in ${path} bleiben dort und funktionieren weiter.`;
    },
    () => focusRow(chosen ?? path, "[data-change]"),
  );
}

const makeDefault = (path: string) =>
  act(
    path,
    () => client.setDefaultFolder(path),
    () => focusRow(path, "[data-change]"),
  );

const remove = (path: string) =>
  act(
    path,
    async () => {
      await client.removeGamesFolder(path);
      pending.value = "";
    },
    () => focusRow(path, "[data-back]"),
  );

async function askToRemove(path: string) {
  if (!installed.folders.find((f) => f.path === path)!.games) return remove(path);
  pending.value = path;
  await nextTick();
  focusRow(path, "[data-back]");
}

async function keep(path: string) {
  pending.value = "";
  await nextTick();
  focusRow(path, "[data-remove]");
}
</script>

<template>
  <section ref="section" class="card storage">
    <h2>Speicherplatz</h2>
    <p>Hier landen deine Spiele, jedes in einem eigenen Ordner. Jedes Laufwerk kann einen Ordner haben.</p>
    <div v-if="groups.length" class="storage-list">
      <div v-for="(group, i) in groups" :key="group.path" class="storage-drive" :data-path="group.folder?.path">
        <h3>
          <button
            class="accordion"
            :aria-expanded="opened[group.path] === true"
            :aria-controls="`${uid}-${i}`"
            @click="opened[group.path] = !opened[group.path]"
          >
            <span class="head">
              <span class="name">{{ nameOf(group.path) }}</span>
              <span v-if="!group.folder" class="tag unlisted">Nicht mehr in der Liste</span>
              <span v-else-if="installed.folders.length > 1 && group.path === installed.folder" class="tag">Standard</span>
              <small>{{ spaceOf(group.path) }}</small>
            </span>
            <svg viewBox="0 0 24 24" aria-hidden="true"><path d="m6 9.5 6 6 6-6" /></svg>
          </button>
        </h3>
        <div v-show="opened[group.path]" :id="`${uid}-${i}`" class="storage-body">
          <!-- Without the drive, the header already says it. -->
          <p v-if="drives[group.path]" class="path">{{ group.path }}</p>
          <template v-if="bars[group.path]">
            <div class="storage-bar" aria-hidden="true">
              <template v-for="part in bars[group.path]!.parts" :key="part.kind">
                <span v-if="part.bytes" :class="part.kind" :style="{ flexGrow: part.bytes }" />
              </template>
            </div>
            <ul class="storage-legend">
              <li v-for="part in bars[group.path]!.parts" :key="part.kind">
                <i :class="part.kind" aria-hidden="true" />{{ part.label }} <b>{{ formatSize(part.bytes) }}</b>
              </li>
              <li v-if="bars[group.path]!.pending" role="status">Größe wird ermittelt …</li>
            </ul>
          </template>

          <template v-if="group.folder">
            <div v-if="pending === group.path" class="confirm">
              <p>
                {{ group.folder.games === 1 ? "Das Spiel darin bleibt" : `Die ${group.folder.games} Spiele darin bleiben` }}
                installiert und spielbar. Neue kommen nicht mehr dorthin.
              </p>
              <div class="actions">
                <button class="danger" :disabled="busy" @click="remove(group.path)">Aus der Liste nehmen</button>
                <button class="quiet" data-back :disabled="busy" @click="keep(group.path)">Abbrechen</button>
              </div>
            </div>
            <div v-else class="actions">
              <button
                v-if="group.path !== installed.folder"
                class="quiet"
                :aria-label="`Als Standard: ${group.path}`"
                :disabled="busy"
                @click="makeDefault(group.path)"
              >
                Als Standard
              </button>
              <button class="quiet" data-change :aria-label="`Ändern: ${group.path}`" :disabled="busy" @click="change(group.path)">
                Ändern
              </button>
              <button
                v-if="installed.folders.length > 1"
                class="quiet"
                data-remove
                :aria-label="`Entfernen: ${group.path}`"
                :disabled="busy"
                @click="askToRemove(group.path)"
              >
                Entfernen
              </button>
            </div>
            <template v-if="noted === group.path">
              <StatusNote v-if="kept && !error" kind="success">{{ kept }}</StatusNote>
              <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
            </template>
          </template>

          <StorageGames :games="group.games" />
        </div>
      </div>
    </div>
    <StatusNote v-if="installed.loaded && !installed.folders.length" kind="empty" icon="folder">
      Du hast noch kein Laufwerk hinzugefügt. Ohne eines kannst du nichts installieren.
    </StatusNote>
    <template v-if="noteIsBelow">
      <StatusNote v-if="kept && !error" kind="success">{{ kept }}</StatusNote>
      <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
    </template>
    <button data-add :disabled="busy || !installed.loaded" @click="add">Laufwerk hinzufügen</button>
    <AddDrive v-if="adding" @close="adding = false" />
  </section>
</template>
