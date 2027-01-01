<script setup lang="ts">
import { computed, nextTick, ref, watch } from "vue";
import MediaIcon from "./MediaIcon.vue";
import SelectBox from "./SelectBox.vue";
import StartMenu from "./StartMenu.vue";
import { useAction } from "./lib/action";
import { told, type GameVersions } from "./lib/api";
import { client } from "./lib/client";
import { space, spaceText, watchSpace } from "./lib/folders";
import { formatSize, startLabel } from "./lib/games";
import { blocked, installed, isInstalled, percentOf, progressOf, refresh, system, working } from "./lib/installed";
import { noteVersions, updateOf } from "./lib/updates";

const props = defineProps<{
  id: string;
  title: string;
  /** Null as long as they are not loaded. */
  versions: GameVersions | null;
  /** In the library. A game that is not cannot be installed, but what is installed stays. */
  isReady: boolean;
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
// SelectBox takes strings, so no number is "".
const versionText = computed({
  get: () => version.value ?? "",
  set: (value) => (version.value = value || null),
});
const versionOptions = computed(() =>
  choices.value.map((v) => ({ value: v.version ?? "", label: `${v.version ?? "Ohne Nummer"}${v.isNewest ? " (neueste)" : ""}` })),
);

const pickedFolder = ref<string | null>(null);
/** The default, until the user picks another one that is still there. */
const folder = computed({
  get: () => installed.folders.find((f) => f.path === pickedFolder.value)?.path ?? installed.folder ?? "",
  set: (value) => (pickedFolder.value = value),
});
const folderOptions = computed(() =>
  installed.folders.map(({ path }) => {
    const free = space[path] === null ? "nicht erreichbar" : spaceText(path);
    return { value: path, label: free ? `${path} (${free})` : path };
  }),
);
watchSpace(() => !game.value);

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

// The admin may have changed the ways to start it since it was installed.
watch(
  [() => props.id, ready],
  () => ready.value && client.refreshStarts(props.id).catch(() => {}),
  { immediate: true },
);

/** The ways to start it besides the one of the play button. */
const others = computed(() => {
  const entries = game.value?.entries ?? [];
  const main = entries.findIndex((e) => e.path === game.value!.program);
  return entries.filter((_, i) => i !== main);
});

/** A file to choose from, with its name if it has one. */
const fileLabel = (file: string) => {
  const name = game.value?.entries?.find((e) => e.path === file && e.name)?.name;
  return name ? `${startLabel({ name, path: file })} (${file})` : file;
};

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

const section = ref<HTMLElement | null>(null);
const focus = async (selector: string) => {
  await nextTick();
  section.value?.querySelector<HTMLElement>(selector)?.focus();
};

/** A change can remove or disable the focused button. Then the focus goes on to the first one left. */
async function keepFocus(change?: Promise<unknown>) {
  const held = section.value?.contains(document.activeElement);
  await change;
  await nextTick();
  if (held && document.activeElement === document.body)
    (section.value?.querySelector<HTMLElement>(".actions button:enabled") ?? section.value)?.focus();
}

/** Every action changes the overview, so it is read before the buttons work again. */
const act = (work: () => Promise<unknown>) =>
  keepFocus(
    run(async () => {
      await told(work());
      await refresh();
    }),
  );

const install = (wanted: string | null, target: string | null = null) =>
  act(async () => {
    if (!installed.folder && !(await client.chooseGamesFolder(null))) return;
    await client.install(props.id, props.title, wanted, target);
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
    void keepFocus();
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

/** Replaces the row of buttons, and the focus goes to the way back. */
function open(what: "confirming" | "changing") {
  (what === "confirming" ? confirming : changing).value = true;
  void focus("[data-back]");
}
function close(what: "confirming" | "changing") {
  (what === "confirming" ? confirming : changing).value = false;
  void focus(what === "confirming" ? "[data-uninstall]" : "[data-program]");
}

const takeProgram = () =>
  act(async () => {
    await client.chooseProgram(props.id, program.value);
    changing.value = false;
  });
</script>

<template>
  <section v-if="installed.loaded && (game || versions || !isReady)" ref="section" tabindex="-1" class="install" aria-label="Installation">
    <template v-if="!game">
      <small v-if="!isReady">Dieses Spiel ist noch nicht freigegeben und lässt sich deshalb nicht installieren.</small>
      <template v-else-if="choices.length">
        <div v-if="choices.length > 1" class="field">
          <label for="install-version">Version</label>
          <SelectBox id="install-version" v-model="versionText" :options="versionOptions" />
        </div>
        <div v-if="installed.folders.length > 1" class="field target">
          <label for="install-folder">Installieren in</label>
          <SelectBox id="install-folder" v-model="folder" :options="folderOptions" />
        </div>
        <div class="actions">
          <button :disabled="busy" @click="install(version, installed.folders.length > 1 ? folder : null)">Installieren</button>
        </div>
        <div v-if="installed.folder" class="where">
          <small v-if="installed.folders.length < 2">
            Wird in {{ installed.folder }} installiert.
            {{ spaceText(installed.folder) && `${spaceText(installed.folder)}.` }}
          </small>
          <RouterLink to="/einstellungen">Ordner verwalten</RouterLink>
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
    </template>

    <!-- An installed game has exactly one row of buttons, whatever is going on. -->
    <template v-if="ready">
      <p v-if="confirming">Der ganze Ordner des Spiels wird gelöscht, auch Spielstände, die darin liegen.</p>
      <template v-else-if="choosing">
        <div v-if="programs?.length" class="field program">
          <label for="install-program">Welche Datei startet das Spiel?</label>
          <SelectBox id="install-program" v-model="program" :options="programs.map((file) => ({ value: file, label: fileLabel(file) }))" />
        </div>
        <p v-else-if="programs">Archieve findet in diesem Spiel keine Datei zum Starten.</p>
        <p v-if="search.error.value" class="error" role="alert">{{ search.error.value }}</p>
      </template>
      <div class="actions row">
        <template v-if="confirming">
          <button class="danger" :disabled="busy" @click="act(() => client.uninstall(id))">Jetzt deinstallieren</button>
          <button class="quiet" data-back :disabled="busy" @click="close('confirming')">Abbrechen</button>
        </template>
        <template v-else>
          <button v-if="choosing && programs?.length" :disabled="busy" @click="takeProgram">Übernehmen</button>
          <button v-if="changing" class="quiet" data-back @click="close('changing')">Abbrechen</button>
          <template v-else>
            <span v-if="playable && game!.program" :class="{ split: others.length }">
              <button :disabled="busy" @click="act(() => client.start(id))">Spielen</button>
              <StartMenu v-if="others.length" :entries="others" :disabled="busy" @start="(entry) => act(() => client.start(id, entry))" />
            </span>
            <button v-if="available" :disabled="busy" @click="load(available.version)">Aktualisieren</button>
            <template v-if="update?.status === 'failed'">
              <button title="Update fortsetzen" :disabled="busy" @click="load(update.version)">Fortsetzen</button>
              <button v-if="!update.begun" class="quiet" :disabled="busy" @click="cancel">Verwerfen</button>
            </template>
            <button v-if="updating && update!.status !== 'applying'" class="quiet" :disabled="busy" @click="cancel">Update abbrechen</button>
            <button v-if="playable && game!.program && !updating" class="quiet symbol" data-program aria-label="Startdatei ändern" title="Startdatei ändern" @click="open('changing')">
              <MediaIcon name="settings" />
            </button>
            <button v-if="game!.status === 'ready' && !updating" class="danger symbol" data-uninstall aria-label="Deinstallieren" title="Deinstallieren" @click="open('confirming')">
              <MediaIcon name="trash" />
            </button>
          </template>
        </template>
      </div>
    </template>
    <div v-else-if="job" class="actions">
      <button class="quiet" :disabled="busy" @click="cancel">Abbrechen</button>
    </div>

    <p v-if="error" class="error" role="alert">{{ error }}</p>
  </section>
</template>
