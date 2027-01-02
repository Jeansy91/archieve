<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, reactive, ref } from "vue";
import { useRoute, useRouter } from "vue-router";
import GamePicture from "../GamePicture.vue";
import StatusNote from "../StatusNote.vue";
import SystemIcon from "../SystemIcon.vue";
import { useAction } from "../lib/action";
import { api, ApiError, type StorageFinding, type StorageReport, type StorageRules, type VersionFormat } from "../lib/api";
import { formatSize } from "../lib/games";
import { manage } from "../lib/manage";
import { session } from "../lib/session";

type Kind = Exclude<StorageFinding["kind"], "note">;

const route = useRoute();
const router = useRouter();

const views = [
  { key: "pruefung", title: "Prüfung" },
  { key: "regeln", title: "Regeln" },
];
const view = computed(() => (route.query.ansicht === "regeln" ? "regeln" : "pruefung"));
const kinds: { key: Kind; title: string; heading: string; text: string }[] = [
  {
    key: "folder",
    title: "Spieleordner",
    heading: "Ordner passt nicht zum Muster",
    text: "Titel, Edition und Jahr sind die, die Archieve beim Spiel anzeigt. Geprüft werden nur zugeordnete Spiele.",
  },
  {
    key: "name",
    title: "Versionen",
    heading: "Version passt nicht zum Namensschema",
    text: "Am Namen erkennt Archieve System und Updates. Welche Namen passen, steht im Handbuch unter „Versionen und Updates“.",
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
    text: "Diese Versionen liegen anders, als deine Regel es vorsieht.",
  },
];
const filter = computed(() => kinds.find((k) => k.key === route.query.filter)?.key);

function go(ansicht: string, wanted?: Kind) {
  router.replace({ query: { ...(ansicht === "regeln" && { ansicht }), ...(wanted && { filter: wanted }) } });
}

const report = ref<StorageReport | null>(null);
/** Why the report could not be loaded. */
const loadError = ref("");

// The form is filled by the first answer and after saving only: polling must not overwrite what is being edited.
const form = reactive({ format: "any" as VersionFormat, incremental: false, minSaving: 30 as StorageRules["minSaving"], pattern: "", own: "" });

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
    if (!report.value) fill(found.rules);
    report.value = found;
    loadError.value = "";
  } finally {
    // Also after a failed request, as long as a check was running.
    if (number === loads && !isGone && report.value?.isChecking) timer = window.setTimeout(refresh, 2_000);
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
  if (!report.value?.isChecking) checking.run(() => load(api.checkStorage));
};

const saving = useAction();
const saved = ref(false);
const edited = () => {
  saved.value = false;
  saving.error.value = "";
};
const save = () => {
  saved.value = false;
  return saving.run(async () => {
    const rules: StorageRules = {
      format: form.format,
      incremental: form.incremental,
      minSaving: form.minSaving,
      folderPattern: pattern.value,
    };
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

const groups = computed(() => {
  const note = { key: "note" as const, heading: "Nur zur Info", text: "Diese Punkte zählen nicht als Abweichung." };
  return [...kinds, note]
    .filter((g) => !filter.value || g.key === filter.value || (g.key === "note" && filter.value === "update"))
    .map((g) => {
      const all = of(g.key);
      return { ...g, total: all.length, rows: opened.has(g.key) ? all : all.slice(0, limit) };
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

const nameOf = (f: StorageFinding, name: string) => (f.kind === "folder" ? `${name}/` : name);
const currentName = (f: StorageFinding) => (f.current ? nameOf(f, f.current) : "Dateien direkt im Spieleordner");
/** A note proposes no other name. */
const targetName = (f: StorageFinding) => (f.kind !== "note" && f.target ? nameOf(f, f.target) : null);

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
      <h1>Spieldateien</h1>
      <p>
        Hier legst du fest, wie Ordner und Versionen heißen und gepackt sein sollen. Archieve zeigt hier nur, was abweicht, und
        ändert keine Datei.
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
          {{ v.title }}
        </button>
      </div>
      <StatusNote v-if="loadError" kind="error">{{ loadError }}</StatusNote>

      <template v-if="view === 'pruefung'">
        <div class="bulk">
          <div class="head"><small>{{ checkedText }}</small></div>
          <button type="button" class="quiet" :aria-disabled="report.isChecking || checking.busy.value" @click="recheck">
            Neu prüfen
          </button>
        </div>
        <StatusNote v-if="checking.error.value" kind="error">{{ checking.error.value }}</StatusNote>
        <StatusNote v-if="report.isChecking" kind="loading">Archieve prüft die Ordner …</StatusNote>
        <StatusNote v-if="checksLittle" kind="empty">
          Format, Updates und Ordnernamen prüft Archieve erst, wenn du dafür Regeln festlegst.
          <template #actions><button type="button" class="quiet" @click="go('regeln')">Zu den Regeln</button></template>
        </StatusNote>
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
            <div class="head">
              <h2 :id="`group-${group.key}`">{{ group.heading }}</h2>
              <p>{{ group.text }}</p>
            </div>
            <ul class="game-rows findings" :data-group="group.key">
              <li v-for="f in group.rows" :key="`${f.gameId}/${f.system}/${f.current}/${f.reason}/${f.target}`">
                <div class="cover"><GamePicture :game="gameOf(f)" /></div>
                <div class="name">
                  <b>{{ f.title }} <SystemIcon v-if="f.system && f.system !== 'windows'" :system="f.system" /></b>
                  <small>{{ reasonText(f) }}</small>
                </div>
                <div class="say">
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
                </div>
                <div class="actions">
                  <RouterLink
                    class="button quiet"
                    :to="{ name: f.kind === 'folder' ? 'admin-game' : 'admin-versions', params: { id: f.gameId } }"
                    :aria-label="`Öffnen: ${f.title}, ${currentName(f)}`"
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
                <small>{{ formats.find((f) => f.value === form.format)?.hint }}</small>
              </div>
            </div>
          </div>
        </section>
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
    </template>
  </main>
</template>
