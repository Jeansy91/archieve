<script setup lang="ts">
import { computed, ref, watch } from "vue";
import { useAction } from "./lib/action";
import { told, type GameVersions } from "./lib/api";
import { client } from "./lib/client";
import { formatSize } from "./lib/games";
import { blocked, installed, isInstalled, percentOf, progressOf, refresh, system, working } from "./lib/installed";
import { noteVersions, updateOf } from "./lib/updates";

const props = defineProps<{
  id: string;
  title: string;
  /** Null as long as they are not loaded. */
  versions: GameVersions | null;
}>();

const { busy, error, run } = useAction();
const game = computed(() => installed.games.find((g) => g.id === props.id));

// Newest first, as the server lists them. An older version without a name cannot be asked for: no name means the newest.
const choices = computed(
  () => props.versions?.versions.filter((v) => v.system === system && (v.version || v.isNewest)) ?? [],
);
const picked = ref<string | null>(null);
const version = computed({
  get: () => (choices.value.find((v) => v.version === picked.value) ?? choices.value[0])?.version ?? null,
  set: (value) => (picked.value = value),
});

const ready = computed(() => !!game.value && isInstalled(game.value));
const update = computed(() => game.value?.update ?? null);
const updating = computed(() => !!update.value && update.value.status !== "failed");
const available = computed(() => game.value && updateOf(game.value));
const playable = computed(() => game.value?.status === "ready" && !blocked(update.value));
watch(
  () => props.versions,
  (found) => found && noteVersions(props.id, found),
  { immediate: true },
);

/** The installation or update that is under way. */
const job = computed(() => {
  const found = ready.value ? update.value : game.value;
  return found && found.status !== "failed" ? found : null;
});
const percent = computed(() => (job.value ? percentOf(job.value) : undefined));
const othersFirst = computed(() =>
  installed.games.some((g) => working(g) || (!!g.update && (working(g.update) || g.update.status === "applying"))),
);
const progress = computed(() => {
  const { status, done, total } = job.value!;
  const size = status === "loading" && percent.value !== undefined ? `, ${formatSize(done)} von ${formatSize(total)}` : "";
  return progressOf(job.value!) + size;
});

/** Every action changes the overview, so it is read before the buttons work again. */
const act = (work: () => Promise<unknown>) =>
  run(async () => {
    await told(work());
    await refresh();
  });

const chooseFolder = () => act(() => client.chooseGamesFolder());
const install = (wanted: string | null) =>
  act(async () => {
    if (!installed.folder && !(await client.chooseGamesFolder())) return;
    await client.install(props.id, props.title, wanted);
  });
const load = (wanted: string | null) => act(() => client.update(props.id, wanted));
const cancel = () => act(() => client.cancelInstall(props.id));

const confirming = ref(false);
const changing = ref(false);
const choosing = computed(() => playable.value && (changing.value || !game.value!.program));
const programs = ref<string[] | null>(null);
const program = ref("");
const search = useAction();

watch(
  () => `${game.value?.status} ${update.value?.status}`,
  () => {
    confirming.value = changing.value = false;
    error.value = "";
  },
);
watch(
  choosing,
  (now) => {
    programs.value = null;
    if (!now) return;
    search.run(async () => {
      const found = await told(client.programsOf(props.id));
      const current = game.value?.program;
      program.value = current && found.includes(current) ? current : (found[0] ?? "");
      programs.value = found;
    });
  },
  { immediate: true },
);

const takeProgram = () =>
  act(async () => {
    await client.chooseProgram(props.id, program.value);
    changing.value = false;
  });
</script>

<template>
  <section v-if="installed.loaded && (game || versions)" class="install" aria-label="Installation">
    <template v-if="!game">
      <template v-if="choices.length">
        <label v-if="choices.length > 1">
          Version
          <select v-model="version">
            <option v-for="v in choices" :key="v.version ?? ''" :value="v.version">
              {{ v.version ?? "Ohne Nummer" }}{{ v.isNewest ? " (neueste)" : "" }}
            </option>
          </select>
        </label>
        <div class="actions">
          <button :disabled="busy" @click="install(version)">Installieren</button>
        </div>
        <div v-if="installed.folder" class="where">
          <small>Wird in {{ installed.folder }} installiert.</small>
          <button class="quiet" :disabled="busy" @click="chooseFolder">Ordner ändern</button>
        </div>
        <small v-else>Beim ersten Mal wählst du einen Ordner für deine Spiele.</small>
      </template>
      <small v-else>Für diesen Computer gibt es keine Version, die Archieve installieren kann.</small>
    </template>

    <template v-else-if="game.status === 'failed'">
      <p class="error" role="alert">{{ game.error }}</p>
      <div class="actions">
        <button :disabled="busy" @click="install(game.version)">Fortsetzen</button>
        <button class="quiet" :disabled="busy" @click="cancel">Verwerfen</button>
      </div>
    </template>

    <template v-else-if="ready">
      <p v-if="game.status === 'running'" role="status"><strong>Läuft gerade</strong></p>
      <p v-if="game.version || available">
        <template v-if="game.version">Version {{ game.version }} ist installiert.</template>
        {{ !available ? "" : available.version ? `Version ${available.version} ist verfügbar.` : "Eine neuere Version ist verfügbar." }}
      </p>
      <small v-if="game.aside">Das Update hat Dateien ersetzt, die du geändert hattest. Deine liegen jetzt in {{ game.aside }}.</small>
      <template v-if="update?.status === 'failed'">
        <p class="error" role="alert">{{ update.error }}</p>
        <p v-if="update.begun">Bis das Update fertig ist, lässt sich das Spiel nicht starten.</p>
        <div class="actions">
          <button :disabled="busy" @click="load(update.version)">Update fortsetzen</button>
          <button v-if="!update.begun" class="quiet" :disabled="busy" @click="cancel">Verwerfen</button>
        </div>
      </template>

      <div v-if="playable && game.program && !changing" class="actions">
        <button :disabled="busy" @click="act(() => client.start(id))">Spielen</button>
        <button v-if="available" :disabled="busy" @click="load(available.version)">Aktualisieren</button>
        <button v-if="!updating" class="quiet" @click="(changing = true), (confirming = false)">Startdatei ändern</button>
        <button v-if="!updating && !confirming" class="danger" @click="confirming = true">Deinstallieren</button>
      </div>
      <template v-else>
        <div v-if="available" class="actions">
          <button :disabled="busy" @click="load(available.version)">Aktualisieren</button>
        </div>
        <template v-if="choosing">
          <label v-if="programs?.length">
            Welche Datei startet das Spiel?
            <select v-model="program">
              <option v-for="file in programs" :key="file">{{ file }}</option>
            </select>
          </label>
          <p v-else-if="programs">Archieve findet in diesem Spiel keine Datei zum Starten.</p>
          <p v-if="search.error.value" class="error" role="alert">{{ search.error.value }}</p>
          <div v-if="programs?.length || changing" class="actions">
            <button v-if="programs?.length" :disabled="busy" @click="takeProgram">Übernehmen</button>
            <button v-if="changing" class="quiet" @click="changing = false">Abbrechen</button>
          </div>
        </template>
      </template>
      <template v-if="game.status === 'ready' && !updating">
        <template v-if="confirming">
          <p>Der ganze Ordner des Spiels wird gelöscht, auch Spielstände, die darin liegen.</p>
          <div class="actions">
            <button class="danger" :disabled="busy" @click="act(() => client.uninstall(id))">Jetzt deinstallieren</button>
            <button class="quiet" :disabled="busy" @click="confirming = false">Abbrechen</button>
          </div>
        </template>
        <!-- Without the row of the start button, it has its own. -->
        <div v-else-if="!playable || !game.program" class="actions">
          <button class="danger" @click="confirming = true">Deinstallieren</button>
        </div>
      </template>
    </template>

    <template v-if="job">
      <p v-if="job.status === 'waiting'" role="status">{{ othersFirst ? "Wartet, bis das andere Spiel fertig ist …" : "Wird vorbereitet …" }}</p>
      <p v-else-if="job.status === 'applying'" role="status">{{ progress }}</p>
      <template v-else>
        <p>{{ progress }}</p>
        <div class="done" role="progressbar" :aria-label="job.status === 'loading' ? 'Download' : 'Entpacken'" aria-valuemin="0" aria-valuemax="100" :aria-valuenow="percent">
          <div :style="{ width: `${percent ?? 0}%` }" />
        </div>
      </template>
      <div v-if="job.status !== 'applying'" class="actions">
        <button class="quiet" :disabled="busy" @click="cancel">Abbrechen</button>
      </div>
    </template>

    <p v-if="error" class="error" role="alert">{{ error }}</p>
  </section>
</template>
