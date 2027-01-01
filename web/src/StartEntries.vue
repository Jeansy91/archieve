<script setup lang="ts">
import { computed, nextTick, reactive, ref, useId, useTemplateRef, watch } from "vue";
import SelectBox from "./SelectBox.vue";
import StatusNote from "./StatusNote.vue";
import SystemIcon, { systemNames } from "./SystemIcon.vue";
import { useAction } from "./lib/action";
import { api, type GamePage, type GameVersion, type StartCandidates, type System } from "./lib/api";
import { startLabel } from "./lib/games";

const props = defineProps<{
  id: string;
  game: GamePage;
  /** The offered ones. */
  versions: GameVersion[];
  /** Filled in for its system as long as the game has no entry there. */
  guess: { system: System; path: string } | null;
  /** Saving puts the game into the library. */
  releases: boolean;
}>();
const emit = defineEmits<{ saved: [GamePage] }>();

/** An entry while it is edited. */
interface Draft {
  key: number;
  name: string;
  path: string;
  arguments: string;
}

const uid = useId();

const systems = computed(() => {
  const used = [...props.versions, ...props.game.startEntries].map((x) => x.system);
  return (Object.keys(systemNames) as System[]).filter((s) => used.includes(s));
});
const picked = ref<System | null>(null);
const system = computed<System>(
  () => picked.value ?? (systems.value.includes("windows") ? "windows" : (systems.value[0] ?? "windows")),
);

let keys = 0;
const stored = (of: System) => props.game.startEntries.filter((e) => e.system === of);
const draftsOf = (list: { name: string | null; path: string; arguments: string | null }[]) =>
  list.map((e) => ({ key: ++keys, name: e.name ?? "", path: e.path, arguments: e.arguments ?? "" }));
/** Only of the systems that were looked at. */
const drafts = reactive<Partial<Record<System, Draft[]>>>({});
const entries = computed(() => drafts[system.value] ?? []);

const candidates = reactive<Partial<Record<System, StartCandidates>>>({});
const problems = reactive<Partial<Record<System, string>>>({});
const found = computed(() => candidates[system.value]);
const files = computed(() => found.value?.files ?? []);
const programs = computed(() => files.value.filter((f) => !f.isHelper));
const helpers = computed(() => files.value.filter((f) => f.isHelper));
const options = computed(() => [
  ...programs.value.map((f) => ({ value: f.path, label: f.path })),
  ...helpers.value.map((f) => ({ value: f.path, label: f.path, hint: "Installer oder Helfer" })),
]);

async function search(of: System) {
  if (candidates[of]) return;
  const action = useAction();
  delete problems[of];
  await action.run(async () => {
    candidates[of] = await api.startCandidates(props.id, of);
  });
  // Without a list the paths can still be typed.
  if (action.error.value) {
    problems[of] = action.error.value;
    candidates[of] = { files: [], isComplete: true };
  }
}
watch(
  system,
  (now) => {
    const guess = !stored(now).length && props.guess?.system === now ? props.guess.path : null;
    drafts[now] ??= draftsOf(guess ? [{ name: null, path: guess, arguments: null }] : stored(now));
    search(now);
  },
  { immediate: true },
);
// The files are those of the newest offered version. Hiding or sorting can make that another one.
watch(
  () => props.versions.filter((v) => v.isNewest).map((v) => `${v.system} ${v.version}`).join("\n"),
  () => {
    for (const of of Object.keys(candidates) as System[]) delete candidates[of];
    search(system.value);
  },
);

const root = useTemplateRef("root");
const row = (i: number) => root.value?.querySelectorAll("ol > li")[i];
const labelOf = (entry: Draft, i: number) =>
  entry.name.trim() || (entry.path.trim() ? startLabel({ name: null, path: entry.path.trim() }) : `Eintrag ${i + 1}`);

async function add() {
  const list = drafts[system.value]!;
  const unused = programs.value.find((f) => !list.some((e) => e.path === f.path));
  list.push({ key: ++keys, name: "", path: unused?.path ?? "", arguments: "" });
  await nextTick();
  row(list.length - 1)?.querySelector("input")?.focus();
}

async function move(from: number, by: number) {
  const list = drafts[system.value]!;
  const [entry] = list.splice(from, 1);
  list.splice(from + by, 0, entry!);
  // The focus follows the entry, so that several steps work with the keyboard.
  await nextTick();
  const buttons = row(from + by)?.querySelectorAll<HTMLButtonElement>("[data-move]");
  const wanted = buttons?.[by < 0 ? 0 : 1];
  (wanted?.disabled ? buttons?.[by < 0 ? 1 : 0] : wanted)?.focus();
}

async function remove(i: number) {
  const list = drafts[system.value]!;
  list.splice(i, 1);
  await nextTick();
  const next = row(Math.min(i, list.length - 1))?.querySelector<HTMLElement>("[data-remove]");
  (next ?? root.value?.querySelector<HTMLElement>("[data-add]"))?.focus();
}

const valuesOf = (list: { name: string | null; path: string; arguments: string | null }[]) =>
  list.map((e) => ({ name: e.name?.trim() || null, path: e.path.trim(), arguments: e.arguments?.trim() || null }));

const { busy, error, run } = useAction();
const note = ref("");
async function save() {
  const trigger = document.activeElement as HTMLElement | null;
  note.value = "";
  await run(async () => {
    let saved = false;
    for (const of of Object.keys(drafts) as System[]) {
      const wanted = valuesOf(drafts[of]!);
      if (JSON.stringify(wanted) === JSON.stringify(valuesOf(stored(of)))) continue;
      try {
        const page = await api.setStartEntries(props.id, of, wanted);
        // As the server stored them.
        drafts[of] = draftsOf(page.startEntries.filter((e) => e.system === of));
        emit("saved", page);
        saved = true;
      } catch (e) {
        // The message is about this system, so show it.
        picked.value = of;
        throw e;
      }
    }
    if (saved) note.value = "Gespeichert.";
    else if (props.releases && !props.game.isReady) note.value = "Wähle zuerst eine Startdatei.";
    else note.value = "Es gibt nichts zu speichern.";
  });
  // Disabling the button took the focus away.
  if (trigger && document.activeElement === document.body) {
    await nextTick();
    trigger.focus();
  }
}
</script>

<template>
  <form ref="root" class="starts" :aria-label="`Startdateien von ${game.title}`" @submit.prevent="save">
    <div class="head">
      <h2>Startdateien</h2>
      <p>Sie gelten für alle Versionen eines Systems.</p>
    </div>

    <div v-if="systems.length > 1" class="actions choice" role="group" aria-label="System">
      <button v-for="s in systems" :key="s" type="button" class="quiet" :aria-pressed="s === system" :disabled="busy" @click="picked = s">
        <SystemIcon :system="s" aria-hidden="true" />
        {{ systemNames[s] }}
      </button>
    </div>

    <StatusNote v-if="!found" kind="loading">Dateien werden gesucht …</StatusNote>
    <StatusNote v-if="problems[system]" kind="error">{{ problems[system] }}</StatusNote>
    <StatusNote v-if="found && !found.isComplete" kind="problem">
      Archieve kann in ein Archiv dieses Spiels nicht hineinsehen. Gib den Pfad selbst ein.
    </StatusNote>
    <StatusNote v-if="found?.isComplete && !files.length && !problems[system]" kind="problem">
      Archieve findet in den Dateien dieses Spiels nichts zum Starten, zum Beispiel weil es erst installiert werden muss. Gib den Pfad selbst ein.
    </StatusNote>

    <template v-if="entries.length">
      <small>Der oberste Eintrag ist der Standard: Ihn startet „Spielen“. Die anderen stehen im Menü daneben.</small>
      <ol>
        <li v-for="(entry, i) in entries" :key="entry.key">
          <label>
            Name
            <input v-model="entry.name" maxlength="60" placeholder="z. B. Karteneditor" />
          </label>
          <div class="field">
            <label :for="`${uid}-${entry.key}`">Datei</label>
            <SelectBox :id="`${uid}-${entry.key}`" v-model="entry.path" :options="options" editable placeholder="Bin/Game.exe" />
          </div>
          <label class="wide">
            Startparameter
            <input v-model="entry.arguments" maxlength="1000" placeholder="Optional" autocapitalize="off" autocomplete="off" spellcheck="false" />
          </label>
          <div class="wide bar">
            <span v-if="i === 0" class="tag">Standard</span>
            <button type="button" class="quiet symbol" data-move :disabled="i === 0" :aria-label="`${labelOf(entry, i)} nach oben`" @click="move(i, -1)">↑</button>
            <button type="button" class="quiet symbol" data-move :disabled="i === entries.length - 1" :aria-label="`${labelOf(entry, i)} nach unten`" @click="move(i, 1)">↓</button>
            <button type="button" class="quiet" data-remove :aria-label="`${labelOf(entry, i)} entfernen`" @click="remove(i)">Entfernen</button>
          </div>
        </li>
      </ol>
    </template>
    <StatusNote v-else kind="empty" icon="play">Noch keine Startdatei festgelegt. Der Client sucht dann selbst eine aus oder fragt nach.</StatusNote>

    <div class="actions">
      <button type="button" class="quiet" data-add :disabled="!found || busy" @click="add">Eintrag hinzufügen</button>
    </div>
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
    <StatusNote v-if="note" :kind="note === 'Gespeichert.' ? 'success' : 'empty'" role="status">{{ note }}</StatusNote>
    <div class="actions">
      <button :disabled="busy">{{ releases && !game.isReady ? "Freigeben" : "Speichern" }}</button>
    </div>
  </form>
</template>
