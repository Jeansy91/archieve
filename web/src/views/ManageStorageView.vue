<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, reactive, ref, useTemplateRef, watch } from "vue";
import { useRoute, useRouter } from "vue-router";
import GamePicture from "../GamePicture.vue";
import ModalDialog from "../ModalDialog.vue";
import PackSettingsForm from "../PackSettings.vue";
import StatusNote from "../StatusNote.vue";
import StorageJobs from "../StorageJobs.vue";
import StorageOriginals from "../StorageOriginals.vue";
import SystemIcon from "../SystemIcon.vue";
import { useAction } from "../lib/action";
import {
  api,
  ApiError,
  type ConvertItem,
  type PackSettings,
  type StorageFinding,
  type StorageReport,
  type StorageRules,
  type VersionFormat,
} from "../lib/api";
import { activityOf, isActive, packProblem } from "../lib/convert";
import { formatSize } from "../lib/games";
import { manage, usePlayerHeight } from "../lib/manage";
import { countNames, isFixable, itemsOf, useRename, type RenameKind } from "../lib/rename";
import { session } from "../lib/session";

type Kind = Exclude<StorageFinding["kind"], "note">;

const route = useRoute();
const router = useRouter();

const views = [
  { key: "pruefung", title: "Prüfung" },
  { key: "regeln", title: "Regeln" },
  { key: "originale", title: "Originale" },
];
const view = computed(() => views.find((v) => v.key === route.query.ansicht)?.key ?? "pruefung");
const kinds: { key: Kind; title: string; heading: string; text: string }[] = [
  {
    key: "folder",
    title: "Spieleordner",
    heading: "Ordner passt nicht zum Muster",
    text: "Titel, Edition und Jahr sind die, die Archieve beim Spiel anzeigt. Geprüft werden nur zugeordnete Spiele. „Umbenennen“ ändert nur den Namen des Ordners.",
  },
  {
    key: "name",
    title: "Versionen",
    heading: "Version passt nicht zum Namensschema",
    text: "Am Namen erkennt Archieve System und Updates. Welche Namen passen, steht im Handbuch unter „Versionen und Updates“. „Umbenennen“ ändert alle diese Namen eines Spiels zusammen, weil sich Updates aufeinander beziehen. Wo Archieve keine Version lesen kann, benennst du selbst um.",
  },
  {
    key: "update",
    title: "Updates",
    heading: "Vollständig, ginge auch inkrementell",
    text: "Die älteste Version bleibt vollständig, danach folgen nur noch Updates.",
  },
  {
    key: "format",
    title: "Format",
    heading: "Nicht im vorgesehenen Format",
    text: "Diese Versionen liegen anders, als deine Regel es vorsieht. „Umwandeln“ speichert sie im vorgesehenen Format, mit demselben Inhalt.",
  },
];
const filter = computed(() => kinds.find((k) => k.key === route.query.filter)?.key);

function go(ansicht: string, wanted?: Kind) {
  router.replace({ query: { ...(ansicht !== "pruefung" && { ansicht }), ...(wanted && { filter: wanted }) } });
}

const report = ref<StorageReport | null>(null);
/** Why the report could not be loaded. */
const loadError = ref("");

// The form is filled by the first answer and after saving only: polling must not overwrite what is being edited.
const form = reactive({ format: "any" as VersionFormat, incremental: false, minSaving: 30 as StorageRules["minSaving"], pattern: "", own: "" });

const packing = ref<PackSettings>({ level: 5, dictionaryMb: 32, wordSize: 32, solid: true, threads: 2 });
const showsPacking = computed(() => form.format === "7z" || form.format === "any");

const presets = [
  { key: "edition", title: "Titel [Edition] (Jahr)", pattern: "{Titel} [{Edition}] ({Jahr})" },
  { key: "year", title: "Titel (Jahr)", pattern: "{Titel} ({Jahr})" },
  { key: "title", title: "Titel", pattern: "{Titel}" },
  { key: "own", title: "Eigenes", pattern: "" },
  { key: "any", title: "Egal", pattern: "" },
];

function fill(rules: StorageRules) {
  form.format = rules.format;
  form.incremental = rules.incremental;
  form.minSaving = rules.minSaving;
  const preset = rules.folderPattern === null ? "any" : (presets.find((p) => p.pattern === rules.folderPattern)?.key ?? "own");
  form.pattern = preset;
  form.own = preset === "own" ? rules.folderPattern! : "{Titel} ({Jahr}) [{Edition}]";
}

const pattern = computed(() => {
  if (form.pattern === "any") return null;
  return form.pattern === "own" ? form.own.trim() : presets.find((p) => p.key === form.pattern)!.pattern;
});

// Only the answer of the newest request counts.
let loads = 0;
let timer = 0;
let isGone = false;

async function load(request: () => Promise<StorageReport>) {
  const number = ++loads;
  clearTimeout(timer);
  try {
    const found = await request();
    if (number !== loads) return;
    if (!report.value) {
      fill(found.rules);
      packing.value = { ...found.packing };
    }
    report.value = found;
    loadError.value = "";
  } finally {
    // Also after a failed request, as long as a check or a job was running.
    const isWorking = report.value?.isChecking || report.value?.jobs.some(isActive);
    if (number === loads && !isGone && isWorking) timer = window.setTimeout(refresh, 2_000);
  }
}

async function refresh() {
  try {
    await load(api.storage);
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401) session.user = null;
    else loadError.value = e.message;
  }
}

onMounted(refresh);
onUnmounted(() => {
  isGone = true;
  clearTimeout(timer);
});

const checking = useAction();
const recheck = () => {
  if (!report.value?.isChecking && !busy.value) checking.run(() => load(api.checkStorage));
};

const saving = useAction();
const saved = ref(false);
const edited = () => {
  saved.value = false;
  saving.error.value = "";
};
const save = () => {
  saved.value = false;
  const packs = showsPacking.value;
  const problem = packs ? packProblem(packing.value) : "";
  if (problem) return void (saving.error.value = problem);
  return saving.run(async () => {
    const rules: StorageRules = {
      format: form.format,
      incremental: form.incremental,
      minSaving: form.minSaving,
      folderPattern: pattern.value,
    };
    const before = report.value!.packing;
    const wanted = packing.value;
    if (packs && (Object.keys(wanted) as (keyof PackSettings)[]).some((key) => wanted[key] !== before[key])) {
      await load(() => api.setPacking(wanted));
    }
    await load(() => api.setStorageRules(rules));
    saved.value = true;
  });
};

// The rules.
const formats: { value: VersionFormat; title: string; hint: string }[] = [
  { value: "7z", title: "7z", hint: "Am kleinsten, das Packen dauert am längsten." },
  { value: "zip", title: "ZIP", hint: "Schnell gepackt und überall lesbar, meist größer als 7z." },
  { value: "folder", title: "Entpackt", hint: "Jede Version liegt als Ordner mit ihren Dateien da. Das braucht am meisten Platz." },
  { value: "any", title: "Egal", hint: "Jedes Format ist in Ordnung." },
];
const savings = [10, 30, 50] as const;

/** What is wrong with the own pattern, as far as the preview needs it. The server checks all rules when saving. */
const patternProblem = computed(() => {
  const text = pattern.value;
  if (text === null) return "";
  if (text.split("{Titel}").length !== 2) return "{Titel} muss genau einmal vorkommen.";
  if (text.split("{Edition}").length > 2 || text.split("{Jahr}").length > 2) return "{Edition} und {Jahr} dürfen nur einmal vorkommen.";
  if (/[{}]/.test(text.replace(/\{(Titel|Edition|Jahr)\}/g, ""))) return "Nur {Titel}, {Edition} und {Jahr} sind Platzhalter.";
  if (/[/\\:*?"<>|]/.test(text)) return 'Diese Zeichen gehen nicht: / \\ : * ? " < > |';
  return "";
});

const folderName = (title: string, edition: string, year: string) =>
  (pattern.value ?? "")
    .replaceAll("{Titel}", () => title)
    .replaceAll("{Edition}", () => edition)
    .replaceAll("{Jahr}", () => year)
    .replace(/\[\s*\]|\(\s*\)/g, "")
    .replace(/\s+/g, " ")
    .trim();

const preview = computed(() => {
  const ending = form.format === "folder" ? "/" : form.format === "zip" ? ".zip" : ".7z";
  const newer = form.incremental ? "v1.8-to-v1.9" : "v1.9";
  return [
    `${folderName("Kilometer Null", "Gold Edition", "2021")}/`,
    `  v1.8${ending}`,
    `  ${newer}${ending}`,
    "  game.nfo",
    `${folderName("Nordlicht", "", "2019")}/`,
    `  v1.1${ending}`,
  ].join("\n");
});

// The check.
const findings = computed(() => report.value?.findings ?? []);
const of = (kind: StorageFinding["kind"]) => findings.value.filter((f) => f.kind === kind);

const savedSpace = computed(() =>
  of("update").reduce((sum, f) => sum + (f.size !== null && f.targetSize !== null ? Math.max(0, f.size - f.targetSize) : 0), 0),
);

function tileText(kind: Kind) {
  const rules = report.value!.rules;
  const count = of(kind).length;
  if (kind === "update" && savedSpace.value) return `Spart etwa ${formatSize(savedSpace.value)}`;
  if (count) return count === 1 ? "Weicht ab" : "Weichen ab";
  const unchecked =
    (kind === "folder" && rules.folderPattern === null) ||
    (kind === "update" && !rules.incremental) ||
    (kind === "format" && rules.format === "any");
  return unchecked ? "Wird nicht geprüft" : "Alles passt";
}

const checksLittle = computed(() => {
  const rules = report.value?.rules;
  return !!rules && rules.format === "any" && !rules.incremental && rules.folderPattern === null;
});
const deviates = computed(() => findings.value.some((f) => f.kind !== "note"));

const limit = 50;
const opened = reactive(new Set<string>());

/** One line of a group. The names of a game's versions that can be fixed share one. */
interface Row {
  key: string;
  gameId: string;
  title: string;
  findings: StorageFinding[];
  fix: RenameKind | null;
}

function rowsOf(list: StorageFinding[]) {
  const rows: Row[] = [];
  const shared = new Map<string, Row>();
  for (const f of list) {
    const fix = isFixable(f) ? (f.kind as RenameKind) : null;
    const key = fix ? `${fix}-${f.gameId}` : `${f.gameId}/${f.system}/${f.current}/${f.reason}/${f.target}`;
    const row = fix ? shared.get(key) : undefined;
    if (row) row.findings.push(f);
    else {
      const added = { key, gameId: f.gameId, title: f.title, findings: [f], fix };
      rows.push(added);
      if (fix) shared.set(key, added);
    }
  }
  return rows;
}

const groups = computed(() => {
  const note = { key: "note" as const, heading: "Nur zur Info", text: "Diese Punkte zählen nicht als Abweichung." };
  return [...kinds, note]
    .filter((g) => !filter.value || g.key === filter.value || (g.key === "note" && filter.value === "update"))
    .map((g) => {
      const all = rowsOf(of(g.key));
      const fix: RenameKind | null = g.key === "folder" || g.key === "name" ? g.key : null;
      const items = fix ? itemsOf(of(g.key), fix) : [];
      const converts: ConvertKind | null = g.key === "update" || g.key === "format" ? g.key : null;
      return { ...g, fix, converts, items, total: all.length, rows: opened.has(g.key) ? all : all.slice(0, limit) };
    })
    .filter((g) => g.total);
});

async function showAll(key: string) {
  opened.add(key);
  await nextTick();
  // The button is gone: on to the first new row.
  document.querySelectorAll<HTMLElement>(`[data-group="${key}"] a`)[limit]?.focus();
}

const games = computed(() => new Map(manage.data?.games.map((g) => [g.id, g])));
const gameOf = (finding: StorageFinding) => games.value.get(finding.gameId) ?? { title: finding.title, cover: null };

const formatNames = { "7z": "7z", zip: "ZIP", folder: "entpackt" };
const files = (count: number) => (count === 1 ? "1 Datei" : `${count} Dateien`);

function reasonText(f: StorageFinding) {
  switch (f.reason) {
    case "pattern":
      return "Name weicht vom Muster ab";
    case "taken":
      return "Den Namen gibt es hier schon";
    case "schema":
      return "Passt nicht zum Namensschema";
    case "unclear":
      return "Archieve kann daraus keine Version lesen";
    case "convertible":
      return `${files(f.changed ?? 0)} geändert${f.deleted ? `, ${f.deleted} gelöscht` : ""}`;
    case "format": {
      const wanted = report.value!.rules.format;
      return wanted === "any" ? "Nicht im vorgesehenen Format" : `Vorgesehen ist ${formatNames[wanted]}`;
    }
    case "baseMissing":
      return `Die Ausgangsversion ${f.target} fehlt, das Update ist so nicht nutzbar. Lege sie dazu.`;
    case "smallSaving":
      return `Bleibt vollständig: Ein Update wäre nur ${f.saving} % kleiner.`;
    case "redundant":
      return "Das Update auf diese Version liegt schon daneben.";
    case "notPossible":
      return "Bleibt vollständig: Ein Update kann den Unterschied nicht abbilden.";
    case "unreadable":
      return "Die Dateien lassen sich nicht lesen.";
  }
}

/** Why a version in another format has no button, or "" if there is none or the page cannot tell. */
function blockedText(f: StorageFinding) {
  if (f.kind !== "format" || f.canConvert) return "";
  if (!f.current) return "Sortiere die Dateien zuerst selbst in einen Versionsordner, zum Beispiel „v1.0“.";
  // The game is this one file.
  if (games.value.get(f.gameId)?.folder.split("/").at(-1) === f.current)
    return "Lege die Datei zuerst selbst in einen eigenen Ordner für das Spiel.";
  const misnamed = of("name").some((n) => n.gameId === f.gameId && n.system === f.system && n.current === f.current);
  return misnamed ? "Benenne die Version zuerst um." : "";
}

function rowText(row: Row) {
  return row.findings.length > 1 ? `${row.findings.length} Versionen passen nicht zum Namensschema` : reasonText(row.findings[0]!);
}
const systemsOf = (row: Row) => [...new Set(row.findings.flatMap((f) => (f.system && f.system !== "windows" ? [f.system] : [])))];

const nameOf = (f: StorageFinding, name: string) => (f.kind === "folder" ? `${name}/` : name);
const currentName = (f: StorageFinding) => (f.current ? nameOf(f, f.current) : "Dateien direkt im Spieleordner");
/** A note proposes no other name. */
const targetName = (f: StorageFinding) => (f.kind !== "note" && f.target ? nameOf(f, f.target) : null);

// Renaming and taking it back.
const { busy, progress, note, failures, problem, rename, undo } = useRename((found) => load(() => Promise.resolve(found)), refresh);
const heading = useTemplateRef("heading");
const player = usePlayerHeight();

/** The rows with a button, in their order. */
const order = () => groups.value.flatMap((g) => g.rows.filter((r) => r.fix).map((r) => r.key));

/** The focus goes to the next row, unless the user is somewhere else by now. */
async function focusNext(before: string[], key: string) {
  await nextTick();
  if (document.activeElement && document.activeElement !== document.body) return;
  const index = before.indexOf(key);
  const next = [key, ...before.slice(index + 1), ...before.slice(0, index).reverse()]
    .map((other) => document.getElementById(`rename-${other}`))
    .find(Boolean);
  (next ?? document.getElementById("undo-rename") ?? heading.value)?.focus();
}

async function renameOne(row: Row) {
  if (busy.value) return;
  const before = order();
  await rename(row.fix!, itemsOf(row.findings, row.fix!), false);
  await focusNext(before, row.key);
}

/** The kind whose renaming of all games waits to be confirmed. */
const confirming = ref<RenameKind | null>(null);
const pending = computed(() => (confirming.value ? itemsOf(findings.value, confirming.value) : []));
const countText = (kind: RenameKind, count: number) =>
  kind === "folder" ? `${count} Ordner` : count === 1 ? "1 Version" : `${count} Versionen`;

async function renameAll() {
  const kind = confirming.value!;
  const items = pending.value;
  confirming.value = null;
  if (!items.length) return;
  await rename(kind, items, true);
  await nextTick();
  // The button is gone with its rows.
  if (document.activeElement === document.body) (document.getElementById("undo-rename") ?? heading.value)?.focus();
}

async function takeBack() {
  if (!note.value?.undoIds.length || busy.value) return;
  const key = await undo();
  await nextTick();
  if (key) (document.getElementById(`rename-${key}`) ?? heading.value)?.focus();
}

function onKey(event: KeyboardEvent) {
  if (event.key !== "z" || !(event.ctrlKey || event.metaKey) || event.shiftKey || event.altKey) return;
  if ((event.target as HTMLElement).closest?.("input, textarea") || !note.value?.undoIds.length) return;
  event.preventDefault();
  takeBack();
}
onMounted(() => addEventListener("keydown", onKey));
onUnmounted(() => removeEventListener("keydown", onKey));

// Converting: complete versions into updates, and versions into the format of the rules.
type ConvertKind = "update" | "format";
const jobs = computed(() => report.value?.jobs ?? []);
const activeJobs = computed(() => new Map(jobs.value.filter(isActive).map((j) => [`${j.gameId}/${j.current}`, j])));
const jobOf = (f: StorageFinding) => activeJobs.value.get(`${f.gameId}/${f.current}`);
const isConvertible = (f: StorageFinding) => !!f.canConvert && f.target !== null;
const canConvert = (f: StorageFinding) => isConvertible(f) && !jobOf(f);
const convertItem = ({ gameId, current, target }: StorageFinding): ConvertItem => ({ gameId, current, target: target! });
const convertible = computed(() => ({
  update: of("update").filter(canConvert).map(convertItem),
  format: of("format").filter(canConvert).map(convertItem),
}));
const missingPacker = (kind: ConvertKind) => !report.value!.canPack && of(kind).some(isConvertible);

const converting = useAction();
/** The kind whose converting of all versions waits to be confirmed. */
const confirmingConvert = ref<ConvertKind | null>(null);
const converted = computed(() => (confirmingConvert.value ? convertible.value[confirmingConvert.value] : []));
const convertText = computed(() => {
  const count = converted.value.length;
  const one = count === 1;
  const versions = countText("name", count);
  if (confirmingConvert.value === "update") return `${versions} ${one ? "wird zu einem Update" : "werden zu Updates"}`;
  const wanted = report.value!.rules.format;
  const stored = wanted === "folder" ? "entpackt" : wanted === "any" ? "im vorgesehenen Format" : `als ${formatNames[wanted]}`;
  return `${versions} ${one ? "wird" : "werden"} ${stored} gespeichert`;
});

const convert = (items: ConvertItem[]) =>
  converting.run(async () => {
    for (let i = 0; i < items.length; i += 1000) await load(() => api.convertStorage(items.slice(i, i + 1000)));
  });

const focusJobs = () => (document.getElementById("storage-jobs") ?? heading.value)?.focus();

async function convertOne(row: Row) {
  if (converting.busy.value) return;
  const before = groups.value.flatMap((g) => g.rows.map((r) => r.key));
  await convert([convertItem(row.findings[0]!)]);
  await nextTick();
  if (document.activeElement && document.activeElement !== document.body) return;
  const index = before.indexOf(row.key);
  const next = [row.key, ...before.slice(index + 1), ...before.slice(0, index).reverse()]
    .map((key) => document.getElementById(`convert-${key}`))
    .find(Boolean);
  if (next) next.focus();
  else focusJobs();
}

async function convertAll() {
  const items = converted.value;
  confirmingConvert.value = null;
  if (!items.length) return;
  await convert(items);
  await nextTick();
  // The button is gone with what it would do.
  if (document.activeElement === document.body) focusJobs();
}

watch([view, filter], () => {
  note.value = null;
  converting.error.value = "";
});

const timeFormat = new Intl.DateTimeFormat("de-DE", { timeStyle: "short" });
const dayFormat = new Intl.DateTimeFormat("de-DE", { day: "2-digit", month: "2-digit", year: "numeric" });
const checkedText = computed(() => {
  if (!report.value?.checkedAt) return "Noch nicht geprüft.";
  const at = new Date(report.value.checkedAt);
  const yesterday = new Date();
  yesterday.setDate(yesterday.getDate() - 1);
  const day =
    at.toDateString() === new Date().toDateString()
      ? "heute"
      : at.toDateString() === yesterday.toDateString()
        ? "gestern"
        : `am ${dayFormat.format(at)}`;
  return `Zuletzt geprüft: ${day}, ${timeFormat.format(at)} Uhr`;
});
/** Before the first check there are no counts to show. */
const hasResult = computed(() => !!report.value && (!!report.value.checkedAt || findings.value.length > 0));
</script>

<template>
  <main class="page storage">
    <header class="head">
      <h1 ref="heading" tabindex="-1">Spieldateien</h1>
      <p>
        Hier legst du fest, wie Ordner und Versionen heißen und gepackt sein sollen. Archieve zeigt, was abweicht. Ohne deinen
        Klick passiert nichts: „Umbenennen“ ändert nur Namen. „Umwandeln“ macht aus vollständigen Versionen Updates oder
        speichert eine Version in einem anderen Format. Vom Inhalt geht dabei nichts verloren, und die Originale bleiben, bis du
        sie löschst.
      </p>
    </header>
    <template v-if="!report">
      <StatusNote v-if="loadError" kind="error" large>
        {{ loadError }}
        <template #actions><button type="button" class="quiet" @click="refresh">Noch einmal laden</button></template>
      </StatusNote>
      <StatusNote v-else kind="loading" large>Wird geladen …</StatusNote>
    </template>
    <template v-else>
      <div class="actions choice" role="group" aria-label="Ansicht">
        <button v-for="v in views" :key="v.key" type="button" class="quiet" :aria-pressed="view === v.key" @click="go(v.key)">
          {{ v.title }}<template v-if="v.key === 'originale'"> ({{ report.originals.count }})</template>
        </button>
      </div>
      <StatusNote v-if="loadError" kind="error">{{ loadError }}</StatusNote>

      <template v-if="view === 'pruefung'">
        <div class="bulk">
          <div class="head"><small>{{ checkedText }}</small></div>
          <button type="button" class="quiet" :aria-disabled="report.isChecking || checking.busy.value || busy" @click="recheck">
            Neu prüfen
          </button>
        </div>
        <StatusNote v-if="checking.error.value" kind="error">{{ checking.error.value }}</StatusNote>
        <StatusNote v-if="report.isChecking" kind="loading">Archieve prüft die Ordner …</StatusNote>
        <StatusNote v-if="checksLittle" kind="empty">
          Format, Updates und Ordnernamen prüft Archieve erst, wenn du dafür Regeln festlegst.
          <template #actions><button type="button" class="quiet" @click="go('regeln')">Zu den Regeln</button></template>
        </StatusNote>
        <StorageJobs v-if="jobs.length" :jobs="jobs" :update="load" @emptied="heading?.focus()" />
        <template v-if="hasResult">
          <div class="tabs" role="group" aria-label="Nach Art filtern">
            <button
              v-for="k in kinds"
              :key="k.key"
              type="button"
              class="tab"
              :aria-pressed="filter === k.key"
              @click="go(view, filter === k.key ? undefined : k.key)"
            >
              <strong>{{ of(k.key).length }}</strong>
              <span>{{ k.title }}<small>{{ tileText(k.key) }}</small></span>
            </button>
          </div>
          <StatusNote v-if="!deviates && !report.isChecking" kind="success" large>Alles passt zu deinen Regeln.</StatusNote>
          <StatusNote v-else-if="filter && !of(filter).length" kind="empty">Hier weicht nichts ab.</StatusNote>
          <section v-for="group in groups" :key="group.key" class="block" :aria-labelledby="`group-${group.key}`">
            <div class="bulk">
              <div class="head">
                <h2 :id="`group-${group.key}`">{{ group.heading }}</h2>
                <p>{{ group.text }}</p>
              </div>
              <button v-if="group.items.length > 1" type="button" :aria-disabled="busy" @click="busy || (confirming = group.fix)">
                Alle {{ countNames(group.items) }} umbenennen
              </button>
              <button
                v-if="group.converts && report.canPack && convertible[group.converts].length > 1"
                type="button"
                :aria-disabled="converting.busy.value"
                @click="converting.busy.value || (confirmingConvert = group.converts)"
              >
                Alle {{ convertible[group.converts].length }} umwandeln
              </button>
            </div>
            <StatusNote v-if="group.converts && missingPacker(group.converts)" kind="problem">
              Auf dem Server fehlt 7-Zip. Ohne 7-Zip kann Archieve keine Version umwandeln.
            </StatusNote>
            <ul class="game-rows findings" :data-group="group.key">
              <li v-for="row in group.rows" :key="row.key">
                <div class="cover"><GamePicture :game="gameOf(row.findings[0]!)" /></div>
                <div class="name">
                  <b>{{ row.title }} <SystemIcon v-for="system in systemsOf(row)" :key="system" :system="system" /></b>
                  <small>{{ rowText(row) }}</small>
                  <small v-if="blockedText(row.findings[0]!)">{{ blockedText(row.findings[0]!) }}</small>
                </div>
                <div class="say">
                  <span v-for="f in row.findings" :key="`${f.system}/${f.current}`" class="pair">
                    <span :class="{ from: targetName(f) }">
                      <span class="sr-only">{{ targetName(f) ? "Heute: " : "" }}</span>
                      <s v-if="targetName(f)">{{ currentName(f) }}</s>
                      <template v-else>{{ currentName(f) }}</template>
                      <template v-if="f.size !== null">, {{ formatSize(f.size) }}</template>
                    </span>
                    <span v-if="targetName(f)" class="to">
                      <span class="sr-only">Vorgesehen: </span>{{ targetName(f)
                      }}<template v-if="f.targetSize !== null">, etwa {{ formatSize(f.targetSize) }}</template>
                    </span>
                  </span>
                </div>
                <div class="actions">
                  <small v-if="(row.findings[0]!.kind === 'update' || row.findings[0]!.kind === 'format') && jobOf(row.findings[0]!)" class="job-state">
                    {{ activityOf(jobOf(row.findings[0]!)!) }}
                  </small>
                  <button
                    v-else-if="report.canPack && canConvert(row.findings[0]!)"
                    :id="`convert-${row.key}`"
                    type="button"
                    :aria-disabled="converting.busy.value"
                    :aria-label="`Umwandeln: ${row.title}, ${currentName(row.findings[0]!)}`"
                    @click="convertOne(row)"
                  >
                    Umwandeln
                  </button>
                  <button
                    v-if="row.fix"
                    :id="`rename-${row.key}`"
                    type="button"
                    :aria-disabled="busy"
                    :aria-label="`Umbenennen: ${row.title}, ${row.fix === 'folder' ? 'Ordner' : 'Versionen'}`"
                    @click="renameOne(row)"
                  >
                    Umbenennen
                  </button>
                  <RouterLink
                    class="button quiet"
                    :to="{ name: row.findings[0]!.kind === 'folder' ? 'admin-game' : 'admin-versions', params: { id: row.gameId } }"
                    :aria-label="`Öffnen: ${row.title}, ${row.findings.map(currentName).join(', ')}`"
                  >
                    Öffnen
                  </RouterLink>
                </div>
              </li>
            </ul>
            <div v-if="group.total > group.rows.length" class="actions">
              <button type="button" class="quiet" @click="showAll(group.key)">Alle {{ group.total }} anzeigen</button>
            </div>
          </section>
        </template>
      </template>

      <StorageOriginals
        v-else-if="view === 'originale'"
        :stamp="`${report.originals.count}/${report.originals.size}`"
        @changed="refresh"
      />

      <form v-else class="rules" @submit.prevent="save" @input="edited" novalidate>
        <section class="block" aria-labelledby="rules-format">
          <h2 id="rules-format">Format</h2>
          <div class="card">
            <div class="setting">
              <span id="format-label">Versionen liegen als</span>
              <div>
                <div class="actions choice" role="group" aria-labelledby="format-label">
                  <button
                    v-for="f in formats"
                    :key="f.value"
                    type="button"
                    class="quiet"
                    :aria-pressed="form.format === f.value"
                    @click="(form.format = f.value), edited()"
                  >
                    {{ f.title }}
                  </button>
                </div>
                <small>
                  {{ formats.find((f) => f.value === form.format)?.hint }}
                  <template v-if="form.format !== 'any'">Was abweicht, kannst du unter „Prüfung“ umwandeln.</template>
                </small>
              </div>
            </div>
          </div>
        </section>
        <PackSettingsForm v-if="showsPacking" v-model="packing" :memory="report.memory" @update:model-value="edited" />
        <section class="block" aria-labelledby="rules-updates">
          <h2 id="rules-updates">Updates</h2>
          <div class="card">
            <div class="setting">
              <span id="incremental-label">Updates immer inkrementell</span>
              <div>
                <div class="actions choice" role="group" aria-labelledby="incremental-label">
                  <button
                    v-for="on in [true, false]"
                    :key="String(on)"
                    type="button"
                    class="quiet"
                    :aria-pressed="form.incremental === on"
                    @click="(form.incremental = on), edited()"
                  >
                    {{ on ? "Ja" : "Nein" }}
                  </button>
                </div>
                <small>
                  {{
                    form.incremental
                      ? "Die älteste Version bleibt vollständig. Jede neuere soll ein Update auf die davor sein."
                      : "Vollständige und inkrementelle Versionen dürfen nebeneinander liegen."
                  }}
                </small>
              </div>
            </div>
            <div v-if="form.incremental" class="setting">
              <span id="saving-label">Nur wenn es mindestens spart</span>
              <div>
                <div class="actions choice" role="group" aria-labelledby="saving-label">
                  <button
                    v-for="percent in savings"
                    :key="percent"
                    type="button"
                    class="quiet"
                    :aria-pressed="form.minSaving === percent"
                    @click="(form.minSaving = percent), edited()"
                  >
                    {{ percent }} %
                  </button>
                </div>
                <small>Darunter bleibt die Version vollständig und gilt nicht als Abweichung.</small>
              </div>
            </div>
          </div>
        </section>
        <section class="block" aria-labelledby="rules-folders">
          <h2 id="rules-folders">Namen der Spieleordner</h2>
          <div class="card">
            <div class="setting">
              <span id="pattern-label">Muster</span>
              <div>
                <div class="actions choice" role="group" aria-labelledby="pattern-label">
                  <button
                    v-for="p in presets"
                    :key="p.key"
                    type="button"
                    class="quiet"
                    :aria-pressed="form.pattern === p.key"
                    @click="(form.pattern = p.key), edited()"
                  >
                    {{ p.title }}
                  </button>
                </div>
                <small>
                  {{ form.pattern === "any" ? "Die Namen der Ordner werden nicht geprüft." : "Edition und Jahr fallen weg, wenn das Spiel keine hat." }}
                </small>
              </div>
            </div>
            <div v-if="form.pattern === 'own'" class="setting">
              <label for="own-pattern">Eigenes Muster</label>
              <div>
                <input
                  id="own-pattern"
                  v-model="form.own"
                  maxlength="100"
                  autocapitalize="off"
                  autocomplete="off"
                  spellcheck="false"
                  aria-describedby="own-hint"
                />
                <small id="own-hint">Platzhalter: {Titel}, {Edition}, {Jahr}. {Titel} muss vorkommen.</small>
              </div>
            </div>
            <div v-if="form.pattern !== 'any'" class="setting">
              <span>So sieht es aus</span>
              <div>
                <StatusNote v-if="patternProblem" kind="problem">{{ patternProblem }}</StatusNote>
                <pre v-else class="tree">{{ preview }}</pre>
              </div>
            </div>
          </div>
        </section>
        <StatusNote v-if="saving.error.value" kind="error">{{ saving.error.value }}</StatusNote>
        <StatusNote v-if="saved" kind="success">Gespeichert. Archieve prüft die Ordner neu.</StatusNote>
        <button :disabled="saving.busy.value">Speichern</button>
      </form>

      <!-- At the lower edge, so that it is seen next to any row. -->
      <div v-if="progress || note || problem || failures.length || converting.error.value" class="rename-notes" :style="{ bottom: `${player}px` }">
        <StatusNote v-if="converting.error.value" kind="error">{{ converting.error.value }}</StatusNote>
        <StatusNote v-if="progress" kind="loading">{{ progress }}</StatusNote>
        <StatusNote v-if="note" kind="success">
          {{ note.text }}
          <template v-if="note.undoIds.length" #actions>
            <button id="undo-rename" type="button" class="quiet" :aria-disabled="busy" @click="takeBack">Rückgängig</button>
          </template>
        </StatusNote>
        <StatusNote v-if="problem || failures.length" kind="error">
          <template v-if="problem">{{ problem }}</template>
          <span v-if="failures.length" class="failures" role="list">
            <span v-for="f in failures" :key="`${f.kind}-${f.gameId}`" role="listitem"><b>{{ f.title }}:</b> {{ f.message }}</span>
          </span>
        </StatusNote>
      </div>
      <ModalDialog v-if="confirmingConvert" title="Versionen umwandeln?" @close="confirmingConvert = null">
        <p>{{ convertText }}. Das läuft im Hintergrund, eine nach der anderen, und kann Stunden dauern.</p>
        <p>
          Die Originale bleiben unter „Originale“, bis du sie löschst.<template v-if="confirmingConvert === 'update'">
            Erst dann wird Platz frei.</template>
        </p>
        <template #actions>
          <button type="button" class="quiet" @click="confirmingConvert = null">Abbrechen</button>
          <button type="button" @click="convertAll">Umwandeln</button>
        </template>
      </ModalDialog>
      <ModalDialog
        v-if="confirming"
        :title="confirming === 'folder' ? 'Ordner umbenennen?' : 'Versionen umbenennen?'"
        @close="confirming = null"
      >
        <p v-if="confirming === 'folder'">
          {{ countText(confirming, countNames(pending)) }} bekommen den Namen, der zu deinem Muster passt. Ihr Inhalt bleibt
          unverändert.
        </p>
        <p v-else>
          {{ countText(confirming, countNames(pending)) }} bekommen einen Namen, der zum Namensschema passt. Ihr Inhalt bleibt
          unverändert. Laufende Downloads dieser Spiele beginnen von vorn.
        </p>
        <template #actions>
          <button type="button" class="quiet" @click="confirming = null">Abbrechen</button>
          <button type="button" @click="renameAll">Umbenennen</button>
        </template>
      </ModalDialog>
    </template>
  </main>
</template>
