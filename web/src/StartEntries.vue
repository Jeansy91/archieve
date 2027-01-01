<script setup lang="ts">
import { computed, nextTick, onMounted, reactive, ref, useTemplateRef, watch } from "vue";
import SystemIcon, { systemNames } from "./SystemIcon.vue";
import { useAction } from "./lib/action";
import { api, type GamePage, type GameVersion, type StartCandidates, type System } from "./lib/api";
import { startLabel } from "./lib/games";

const props = defineProps<{ id: string; game: GamePage; versions: GameVersion[] }>();
const emit = defineEmits<{ saved: [GamePage]; close: [] }>();

/** An entry while it is edited. */
interface Draft {
  key: number;
  name: string;
  path: string;
  arguments: string;
  /** The path is typed, not picked. */
  typed: boolean;
}

/** The option that swaps to typing. No relative path looks like this. */
const typeIt = "//";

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
/** Only of the systems that were looked at. */
const drafts = reactive<Partial<Record<System, Draft[]>>>({});
const entries = computed(() => drafts[system.value] ?? []);

const candidates = reactive<Partial<Record<System, StartCandidates>>>({});
const problems = reactive<Partial<Record<System, string>>>({});
const found = computed(() => candidates[system.value]);
const files = computed(() => found.value?.files ?? []);
const programs = computed(() => files.value.filter((f) => !f.isHelper));
const helpers = computed(() => files.value.filter((f) => f.isHelper));
const known = (path: string) => files.value.some((f) => f.path === path);

watch(
  system,
  async (now) => {
    drafts[now] ??= stored(now).map((e) => ({
      key: ++keys,
      name: e.name ?? "",
      path: e.path,
      arguments: e.arguments ?? "",
      typed: false,
    }));
    if (candidates[now]) return;
    const search = useAction();
    delete problems[now];
    await search.run(async () => {
      candidates[now] = await api.startCandidates(props.id, now);
    });
    // Without a list the paths can still be typed.
    if (search.error.value) {
      problems[now] = search.error.value;
      candidates[now] = { files: [], isComplete: true };
    }
  },
  { immediate: true },
);

const root = useTemplateRef("root");
const heading = useTemplateRef("heading");
onMounted(() => heading.value?.focus());

const row = (i: number) => root.value?.querySelectorAll("li")[i];
const labelOf = (entry: Draft, i: number) =>
  entry.name.trim() || (entry.path.trim() ? startLabel({ name: null, path: entry.path.trim() }) : `Eintrag ${i + 1}`);

async function add() {
  const list = drafts[system.value]!;
  const unused = programs.value.find((f) => !list.some((e) => e.path === f.path));
  list.push({ key: ++keys, name: "", path: unused?.path ?? "", arguments: "", typed: false });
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

async function pick(entry: Draft, event: Event) {
  const select = event.target as HTMLSelectElement;
  if (select.value !== typeIt) return void (entry.path = select.value);
  entry.typed = true;
  const item = select.closest("li");
  await nextTick();
  item?.querySelector<HTMLInputElement>("[data-path]")?.focus();
}

const valuesOf = (list: { name: string | null; path: string; arguments: string | null }[]) =>
  list.map((e) => ({ name: e.name?.trim() || null, path: e.path.trim(), arguments: e.arguments?.trim() || null }));

const { busy, error, run } = useAction();
async function save() {
  const trigger = document.activeElement as HTMLElement | null;
  await run(async () => {
    for (const of of Object.keys(drafts) as System[]) {
      const wanted = valuesOf(drafts[of]!);
      if (JSON.stringify(wanted) === JSON.stringify(valuesOf(stored(of)))) continue;
      try {
        emit("saved", await api.setStartEntries(props.id, of, wanted));
      } catch (e) {
        // The message is about this system, so show it.
        picked.value = of;
        throw e;
      }
    }
    emit("close");
  });
  // Disabling the button took the focus away.
  if (error.value) {
    await nextTick();
    trigger?.focus();
  }
}
</script>

<template>
  <form ref="root" class="starts" :aria-label="`Startdateien von ${game.title}`" @submit.prevent="save" @keydown.esc="busy || emit('close')">
    <h2 ref="heading" tabindex="-1">Startdateien</h2>

    <div v-if="systems.length > 1" class="actions choice" role="group" aria-label="System">
      <button v-for="s in systems" :key="s" type="button" class="quiet" :aria-pressed="s === system" :disabled="busy" @click="picked = s">
        <SystemIcon :system="s" aria-hidden="true" />
        {{ systemNames[s] }}
      </button>
    </div>

    <p v-if="!found" role="status">Dateien werden gesucht …</p>
    <p v-if="problems[system]" class="error" role="alert">{{ problems[system] }}</p>
    <p v-if="found && !found.isComplete" class="problem">
      Archieve kann in ein Archiv dieses Spiels nicht hineinsehen. Gib den Pfad selbst ein.
    </p>

    <template v-if="entries.length">
      <small>Der oberste Eintrag ist der Standard: Ihn startet „Spielen“. Die anderen stehen im Menü daneben.</small>
      <ol>
        <li v-for="(entry, i) in entries" :key="entry.key">
          <label>
            Name
            <input v-model="entry.name" maxlength="60" placeholder="z. B. Karteneditor" />
          </label>
          <label>
            Datei
            <input
              v-if="entry.typed || (found && !files.length)"
              v-model="entry.path"
              data-path
              placeholder="Bin/Game.exe"
              autocapitalize="off"
              autocomplete="off"
              spellcheck="false"
            />
            <select v-else :value="entry.path" @change="pick(entry, $event)">
              <option v-if="!entry.path" value="" disabled>Bitte wählen</option>
              <option v-for="f in programs" :key="f.path" :value="f.path">{{ f.path }}</option>
              <optgroup v-if="helpers.length" label="Installer und Helfer">
                <option v-for="f in helpers" :key="f.path" :value="f.path">{{ f.path }}</option>
              </optgroup>
              <option v-if="entry.path && !known(entry.path)" :value="entry.path">{{ entry.path }}</option>
              <option :value="typeIt">Pfad selbst eingeben …</option>
            </select>
          </label>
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
    <p v-else>Noch keine Startdatei festgelegt. Der Client sucht dann selbst eine aus oder fragt nach.</p>

    <div class="actions">
      <button type="button" class="quiet" data-add :disabled="!found || busy" @click="add">Eintrag hinzufügen</button>
    </div>
    <p v-if="error" class="error" role="alert">{{ error }}</p>
    <div class="actions">
      <button :disabled="busy">Speichern</button>
      <button type="button" class="quiet" :disabled="busy" @click="emit('close')">Abbrechen</button>
    </div>
  </form>
</template>
