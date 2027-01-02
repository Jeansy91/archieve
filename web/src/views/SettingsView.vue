<script setup lang="ts">
import { nextTick, ref } from "vue";
import AddDrive from "../AddDrive.vue";
import { useAction } from "../lib/action";
import { told } from "../lib/api";
import { client, type GamesFolder } from "../lib/client";
import RemoteAccess from "../RemoteAccess.vue";
import RenewalCard from "../RenewalCard.vue";
import StartupCard from "../StartupCard.vue";
import StatusNote from "../StatusNote.vue";
import { spaceText, watchSpace } from "../lib/folders";
import { countGames } from "../lib/games";
import { installed, refresh } from "../lib/installed";

const { busy, error, run } = useAction();
watchSpace();

const about = ({ path, games }: GamesFolder) =>
  [spaceText(path), games ? countGames(games) : "noch keine Spiele"].filter(Boolean).join(" · ");

const section = ref<HTMLElement | null>(null);
/** To a button of the row of this folder, or to the one below the list if the row is gone. */
function focusRow(path: string | null, selector = "button") {
  const rows = [...section.value!.querySelectorAll<HTMLElement>("li")];
  const found = rows.find((row) => row.dataset.path === path)?.querySelector<HTMLElement>(selector);
  (found ?? section.value!.querySelector<HTMLElement>("[data-add]"))?.focus();
}

/** Path of the folder that waits for the confirmation to be removed. */
const pending = ref("");
/** What is to tell about games that stay in a folder which was replaced. */
const kept = ref("");

/** An action can disable or remove the focused button. `next` says where the focus goes then. */
async function act(work: () => Promise<unknown>, next: () => void) {
  const held = section.value?.contains(document.activeElement);
  kept.value = "";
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

function change({ path, games }: GamesFolder) {
  let chosen: string | null = null;
  pending.value = "";
  void act(
    async () => {
      chosen = await client.changeGamesFolder(path);
      if (chosen === null || chosen === path || !games) return;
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
    () => client.setDefaultFolder(path),
    () => focusRow(path),
  );

const remove = (path: string) =>
  act(
    async () => {
      await client.removeGamesFolder(path);
      pending.value = "";
    },
    () => focusRow(path, "[data-back]"),
  );

async function askToRemove({ path, games }: GamesFolder) {
  if (!games) return remove(path);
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
  <main class="page">
    <h1>Einstellungen</h1>

    <section ref="section" class="card">
      <h2>Installationspfade</h2>
      <p>Hier landen deine Spiele, jedes in einem eigenen Ordner. Jedes Laufwerk kann einen Ordner haben.</p>
      <ul v-if="installed.folders.length" class="rows folders">
        <li v-for="folder in installed.folders" :key="folder.path" :data-path="folder.path">
          <div>
            <strong>{{ folder.path }}</strong>
            <span v-if="installed.folders.length > 1 && folder.path === installed.folder" class="tag">Standard</span>
            <small>{{ about(folder) }}</small>
          </div>
          <div v-if="pending === folder.path" class="confirm">
            <p>
              {{ folder.games === 1 ? "Das Spiel darin bleibt" : `Die ${folder.games} Spiele darin bleiben` }} installiert
              und spielbar. Neue kommen nicht mehr dorthin.
            </p>
            <div class="actions">
              <button class="danger" :disabled="busy" @click="remove(folder.path)">Aus der Liste nehmen</button>
              <button class="quiet" data-back :disabled="busy" @click="keep(folder.path)">Abbrechen</button>
            </div>
          </div>
          <div v-else class="actions">
            <button
              v-if="folder.path !== installed.folder"
              class="quiet"
              :aria-label="`Als Standard: ${folder.path}`"
              :disabled="busy"
              @click="makeDefault(folder.path)"
            >
              Als Standard
            </button>
            <button class="quiet" data-change :aria-label="`Ändern: ${folder.path}`" :disabled="busy" @click="change(folder)">
              Ändern
            </button>
            <button
              v-if="installed.folders.length > 1"
              class="quiet"
              data-remove
              :aria-label="`Entfernen: ${folder.path}`"
              :disabled="busy"
              @click="askToRemove(folder)"
            >
              Entfernen
            </button>
          </div>
        </li>
      </ul>
      <StatusNote v-else-if="installed.loaded" kind="empty" icon="folder">
        Du hast noch kein Laufwerk hinzugefügt. Ohne eines kannst du nichts installieren.
      </StatusNote>
      <StatusNote v-if="kept && !error" kind="success">{{ kept }}</StatusNote>
      <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
      <button data-add :disabled="busy || !installed.loaded" @click="add">Laufwerk hinzufügen</button>
      <AddDrive v-if="adding" @close="adding = false" />
    </section>

    <StartupCard />

    <RemoteAccess />

    <RenewalCard />
  </main>
</template>
