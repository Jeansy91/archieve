<script setup lang="ts">
import { computed, nextTick, ref, watch } from "vue";
import InstallDialog from "./InstallDialog.vue";
import MediaIcon from "./MediaIcon.vue";
import SelectBox from "./SelectBox.vue";
import ShortcutPicker from "./ShortcutPicker.vue";
import StartMenu from "./StartMenu.vue";
import StatusNote from "./StatusNote.vue";
import { useAction } from "./lib/action";
import { told, type GameVersions } from "./lib/api";
import { client, type Places } from "./lib/client";
import { formatSize, startLabel } from "./lib/games";
import { dueMove, installed, isInstalled, moveText, percentOf, progressOf, refresh, startable, system, working } from "./lib/installed";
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

const ready = computed(() => !!game.value && isInstalled(game.value));
const update = computed(() => game.value?.update ?? null);
const updating = computed(() => !!update.value && update.value.status !== "failed");
const available = computed(() => game.value && updateOf(game.value));
const playable = computed(() => !!game.value && startable(game.value));
const move = computed(() => game.value && dueMove(game.value));
const failedMove = computed(() => (game.value?.moving?.status === "failed" ? game.value.moving : null));
/** Its files are on the way, so that nothing can be done with the game. */
const isMoving = computed(() => move.value?.status === "moving");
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
const pauseText = "Solange ein Spiel läuft, lädt Archieve nichts herunter. Danach geht es von selbst weiter.";
/** Unpacking and applying go on while a game runs. */
const paused = computed(() => installed.paused && (job.value?.status === "waiting" || job.value?.status === "loading"));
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

const install = (wanted: string | null, target: string | null = null, shortcuts: Places | null = null) =>
  act(() => client.install(props.id, props.title, wanted, target, shortcuts));

const asking = ref(false);
function ask() {
  error.value = "";
  asking.value = true;
}
function dismiss() {
  asking.value = false;
  error.value = "";
}
async function installChosen(wanted: string | null, target: string | null, shortcuts: Places | null) {
  await install(wanted, target, shortcuts);
  if (!error.value) asking.value = false;
}
// Another game, or this one is on its way already: nothing left to ask.
watch([() => props.id, () => !!game.value || !choices.value.length], () => (asking.value = false));

const load = (wanted: string | null) => act(() => client.update(props.id, wanted));
const cancel = () => act(() => client.cancelInstall(props.id));
const moveTo = (to: string) => act(() => client.moveGame(props.id, to));
const cancelMove = () => act(() => client.cancelMove(props.id));

const confirming = ref(false);
const changing = ref(false);
const choosing = computed(() => playable.value && (changing.value || !game.value!.program));
const programs = ref<string[] | null>(null);
const program = ref("");
const search = useAction();

watch(
  () => `${game.value?.status} ${update.value?.status} ${game.value?.moving?.status}`,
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

/** The shortcuts as chosen in the panel, and as they are. Null until read. */
const places = ref<Places | null>(null);
let savedPlaces: Places | null = null;
const reading = useAction();
const changeLabel = system === "mac" ? "Startdatei ändern" : "Startdatei und Verknüpfungen";
watch(changing, (now) => {
  places.value = null;
  reading.error.value = "";
  if (!now || system === "mac") return;
  reading.run(async () => {
    const found = await told(client.shortcutsOf(props.id));
    savedPlaces = found;
    places.value = { ...found };
  });
});

/** Replaces the row of buttons, and the focus goes to the way back. */
function open(what: "confirming" | "changing") {
  (what === "confirming" ? confirming : changing).value = true;
  void focus("[data-back]");
}
function close(what: "confirming" | "changing") {
  (what === "confirming" ? confirming : changing).value = false;
  void focus(what === "confirming" ? "[data-uninstall]" : "[data-program]");
}

/** There is something to save once the search is over: a file to start with, or the shortcuts. */
const savable = computed(() => !!programs.value?.length || (!search.busy.value && !!places.value));

const takeChoice = () =>
  act(async () => {
    if (programs.value?.length && program.value !== game.value!.program) await client.chooseProgram(props.id, program.value);
    const wanted = places.value;
    if (wanted && (wanted.desktop !== savedPlaces!.desktop || wanted.menu !== savedPlaces!.menu))
      await client.setShortcuts(props.id, wanted);
    changing.value = false;
  });
</script>

<template>
  <section v-if="installed.loaded && (game || versions || !isReady)" ref="section" tabindex="-1" class="install" aria-label="Installation">
    <template v-if="!game">
      <StatusNote v-if="!isReady" kind="problem">
        Dieses Spiel ist noch nicht freigegeben und lässt sich deshalb nicht installieren.
      </StatusNote>
      <div v-else-if="choices.length" class="actions">
        <button :disabled="busy" @click="ask">Installieren</button>
      </div>
      <StatusNote v-else kind="empty">Für diesen Computer gibt es keine Version, die Archieve installieren kann.</StatusNote>
    </template>

    <template v-else-if="game.status === 'failed'">
      <StatusNote kind="error">{{ game.error }}</StatusNote>
      <div class="actions">
        <button :disabled="busy" @click="install(game.version)">Fortsetzen</button>
        <button class="quiet" :disabled="busy" @click="cancel">Verwerfen</button>
      </div>
    </template>

    <template v-else-if="ready">
      <StatusNote v-if="game.status === 'running'" kind="success" icon="play">Läuft gerade</StatusNote>
      <p v-if="game.version || available">
        <template v-if="game.version">Version {{ game.version }} ist installiert.</template>
        {{ !available ? "" : available.version ? `Version ${available.version} ist verfügbar.` : "Eine neuere Version ist verfügbar." }}
      </p>
      <small v-if="game.aside">Das Update hat Dateien ersetzt, die du geändert hattest. Deine liegen jetzt in {{ game.aside }}.</small>
      <template v-if="update?.status === 'failed'">
        <StatusNote kind="error">{{ update.error }}</StatusNote>
        <p v-if="update.begun">Bis das Update fertig ist, lässt sich das Spiel nicht starten.</p>
      </template>
      <StatusNote v-if="failedMove" kind="error">{{ failedMove.error }}</StatusNote>
      <StatusNote v-if="move?.status === 'waiting'" kind="loading">{{ moveText(move) }}</StatusNote>
      <template v-else-if="move">
        <p>{{ moveText(move) }}</p>
        <div class="done" role="progressbar" aria-label="Verschieben" aria-valuemin="0" aria-valuemax="100" :aria-valuenow="percentOf(move)">
          <div :style="{ width: `${percentOf(move) ?? 0}%` }" />
        </div>
      </template>
    </template>

    <template v-if="job">
      <StatusNote v-if="paused && job.status === 'waiting'" kind="empty" icon="pause" role="status">{{ pauseText }}</StatusNote>
      <StatusNote v-else-if="job.status === 'waiting'" kind="loading">
        {{ othersFirst ? "Wartet, bis das andere Spiel fertig ist …" : "Wird vorbereitet …" }}
      </StatusNote>
      <StatusNote v-else-if="job.status === 'applying'" kind="loading">{{ progress }}</StatusNote>
      <template v-else>
        <p>{{ progress }}</p>
        <div class="done" role="progressbar" :aria-label="job.status === 'loading' ? 'Download' : 'Entpacken'" aria-valuemin="0" aria-valuemax="100" :aria-valuenow="percent">
          <div :style="{ width: `${percent ?? 0}%` }" />
        </div>
        <small v-if="paused">{{ pauseText }}</small>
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
        <StatusNote v-else-if="programs" kind="empty" icon="search">
          Archieve findet in diesem Spiel keine Datei zum Starten.
        </StatusNote>
        <StatusNote v-if="search.error.value" kind="error">{{ search.error.value }}</StatusNote>
        <ShortcutPicker v-if="places" v-model="places" :disabled="busy" />
        <StatusNote v-if="reading.error.value" kind="error">{{ reading.error.value }}</StatusNote>
      </template>
      <div class="actions row">
        <template v-if="confirming">
          <button class="danger" :disabled="busy" @click="act(() => client.uninstall(id))">Jetzt deinstallieren</button>
          <button class="quiet" data-back :disabled="busy" @click="close('confirming')">Abbrechen</button>
        </template>
        <template v-else>
          <button v-if="choosing && savable" :disabled="busy" @click="takeChoice">Übernehmen</button>
          <button v-if="changing" class="quiet" data-back @click="close('changing')">Abbrechen</button>
          <template v-else>
            <span v-if="(playable || (isMoving && game!.status === 'ready')) && game!.program" :class="{ split: others.length }">
              <button :disabled="busy || isMoving" @click="act(() => client.start(id))">Spielen</button>
              <StartMenu v-if="others.length" :entries="others" :disabled="busy || isMoving" @start="(entry) => act(() => client.start(id, entry))" />
            </span>
            <button v-if="available" :disabled="busy" @click="load(available.version)">Aktualisieren</button>
            <template v-if="update?.status === 'failed'">
              <button title="Update fortsetzen" :disabled="busy" @click="load(update.version)">Fortsetzen</button>
              <button v-if="!update.begun" class="quiet" :disabled="busy" @click="cancel">Verwerfen</button>
            </template>
            <button v-if="move" class="quiet" :disabled="busy" @click="cancelMove">Verschieben abbrechen</button>
            <!-- A failed update comes first, and the settings offer both for the move too. -->
            <template v-if="failedMove && update?.status !== 'failed'">
              <button title="Nochmal verschieben" :disabled="busy" @click="moveTo(failedMove.to)">Nochmal</button>
              <button class="quiet" :disabled="busy" @click="cancelMove">Verwerfen</button>
            </template>
            <button v-if="updating && update!.status !== 'applying'" class="quiet" :disabled="busy" @click="cancel">Update abbrechen</button>
            <button v-if="(playable || isMoving) && game!.program && !updating" :disabled="isMoving" class="quiet symbol" data-program :aria-label="changeLabel" :title="changeLabel" @click="open('changing')">
              <MediaIcon name="settings" />
            </button>
            <button v-if="game!.status === 'ready' && !updating" :disabled="!!move" class="danger symbol" data-uninstall aria-label="Deinstallieren" title="Deinstallieren" @click="open('confirming')">
              <MediaIcon name="trash" />
            </button>
          </template>
        </template>
      </div>
    </template>
    <div v-else-if="job" class="actions">
      <button class="quiet" :disabled="busy" @click="cancel">Abbrechen</button>
    </div>

    <StatusNote v-if="error && !asking" kind="error">{{ error }}</StatusNote>

    <InstallDialog
      v-if="asking"
      :title="title"
      :versions="choices"
      :busy="busy"
      :error="error"
      @install="installChosen"
      @close="dismiss"
    />
  </section>
</template>
