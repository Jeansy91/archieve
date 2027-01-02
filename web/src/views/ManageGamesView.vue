<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, reactive, ref, useTemplateRef, watch } from "vue";
import { useRoute, useRouter } from "vue-router";
import GamePicture from "../GamePicture.vue";
import ReleaseBar from "../ReleaseBar.vue";
import SelectBox from "../SelectBox.vue";
import ShopIcon from "../ShopIcon.vue";
import StatusNote from "../StatusNote.vue";
import SystemIcon from "../SystemIcon.vue";
import { api, ApiError, type ManagedGame, type Release } from "../lib/api";
import { collator, hasWords } from "../lib/games";
import { isUnmatched, loadManage, manage, useRelease } from "../lib/manage";
import { matchVisit, shopName } from "../lib/matching";
import { session } from "../lib/session";

type Tab = "zuordnung" | "installation" | "bibliothek";

const route = useRoute();
const router = useRouter();

const tab = computed<Tab>(() => {
  const wanted = route.query.ansicht;
  return wanted === "installation" || wanted === "bibliothek" ? wanted : "zuordnung";
});
const filters = [
  { key: "", title: "Alle" },
  { key: "startdatei", title: "Startdatei fehlt" },
  { key: "gog", title: "GOG" },
  { key: "nicht-unterstuetzt", title: "Nicht unterstützt" },
];
const filter = computed(() => filters.find((f) => f.key === route.query.filter)?.key ?? "");

function go(ansicht: Tab, wanted = "") {
  router.replace({ query: { ansicht, ...(wanted && { filter: wanted }) } });
}

const games = computed(() => [...(manage.data?.games ?? [])].sort((a, b) => collator.compare(a.title, b.title) || (a.year ?? 0) - (b.year ?? 0)));
const unmatched = computed(() => games.value.filter(isUnmatched));
const ready = computed(() => games.value.filter((g) => g.state === "ready"));
const uninstallable = computed(() => games.value.filter((g) => !isUnmatched(g) && g.state !== "ready"));
const tabs = computed(() => [
  { key: "zuordnung" as const, count: unmatched.value.length, title: "Nicht zugeordnet", text: "Kein sicherer Eintrag" },
  { key: "installation" as const, count: uninstallable.value.length, title: "Ohne Installation", text: "Zugeordnet, aber noch nicht installierbar" },
  { key: "bibliothek" as const, count: ready.value.length, title: "In der Bibliothek", text: "Für alle sichtbar" },
]);

const query = ref("");
const hits = (list: ManagedGame[]) =>
  query.value.trim() ? list.filter((g) => hasWords(`${g.title} ${g.edition ?? ""} ${g.folder}`, query.value)) : list;

interface Section {
  key: string;
  title: string;
  text: string;
  kind: "match" | "start" | "info" | "ready";
  games: ManagedGame[];
}

const sections = computed<Section[]>(() => {
  const section = (key: string, kind: Section["kind"], title: string, text: string, list: ManagedGame[]) =>
    ({ key, kind, title, text, games: hits(list) });
  const of = (state: ManagedGame["state"]) => uninstallable.value.filter((g) => g.state === state);
  const shows = (key: string) => !filter.value || filter.value === key;

  let all: Section[] = [];
  if (tab.value === "zuordnung") {
    const order = [...unmatched.value].sort((a, b) => Number(a.state === "pending") - Number(b.state === "pending"));
    all = [
      section("match", "match", "Welches Spiel ist das?",
        "Stimmt die Vermutung, genügt ein Klick. Sonst öffnet „Auswählen“ die Zuordnung.", order),
    ];
  } else if (tab.value === "bibliothek") {
    all = [
      section("ready", "ready", "Fertige Spiele",
        "Hier änderst du Angaben, Bilder, Startdateien und die Reihenfolge der Versionen.", ready.value),
    ];
  } else {
    if (shows("startdatei"))
      all.push(
        section("clear", "start", "Startdatei eindeutig",
          "In diesen Archiven passt genau eine Datei zum Titel. Sieh kurz drüber und gib alle zusammen frei.", of("clear")),
        section("choose", "start", "Startdatei wählen", "Hier ist sich Archieve nicht sicher.", of("choose")),
        section("checking", "info", "Wird geprüft", "Archieve sieht in die Archive …", of("checking")),
      );
    if (shows("gog"))
      all.push(
        section("gog", "info", "Wartet auf die GOG-Installation",
          "Hier musst du nichts tun. Sobald der Windows-Client GOG-Installer ausführen kann, kommen diese Spiele von selbst in die Bibliothek.",
          of("gog")),
      );
    if (shows("nicht-unterstuetzt"))
      all.push(
        section("unsupported", "info", "Nicht unterstützt",
          "Lege eine 7z- oder ZIP-Datei oder einen entpackten Ordner dazu, dann rückt das Spiel nach oben.", of("unsupported")),
      );
    if (!filter.value)
      all.push(
        section("hidden", "info", "Keine Version wird angeboten",
          "Bei diesen Spielen ist jede Version abgewählt. Öffne eines, um wieder eine anzubieten.", of("hidden")),
      );
  }
  return all.filter((s) => s.games.length);
});

const infoText = (game: ManagedGame) =>
  game.state === "gog"
    ? "GOG-Installer erkannt"
    : game.state === "unsupported"
      ? "Nichts, was Archieve installieren kann"
      : game.state === "hidden"
        ? "Keine Version wird angeboten"
        : "Archieve sieht in die Archive …";

const problems = {
  several: "Mehrere Dateien passen",
  none: "Nichts zum Starten gefunden",
  unreadable: "Archieve kann nicht in das Archiv sehen",
};
const canChoose = (game: ManagedGame) => !!game.system && game.startProblem !== "none" && game.startProblem !== "unreadable";

// The start files. The candidates of a game are only asked for when its box is used.
type Option = { value: string; label: string; hint?: string };
const loaded = reactive(new Map<string, Option[]>());
const loadProblems = reactive(new Map<string, string>());
const asked = new Set<string>();
const chosen = reactive(new Map<string, string>());
const guesses = new WeakMap<ManagedGame, Option[]>();

/** Another package may hold other files. */
const keyOf = (game: ManagedGame) => `${game.id} ${game.system} ${game.package}`;
const fileOf = (game: ManagedGame) => chosen.get(keyOf(game)) ?? game.startFile ?? "";

function optionsOf(game: ManagedGame) {
  const found = loaded.get(keyOf(game));
  if (found) return found;
  let guess = guesses.get(game);
  if (!guess) guesses.set(game, (guess = game.startFile ? [{ value: game.startFile, label: game.startFile }] : []));
  return guess;
}

async function need(game: ManagedGame) {
  const key = keyOf(game);
  if (asked.has(key)) return;
  asked.add(key);
  loadProblems.delete(key);
  try {
    const { files, isComplete } = await api.startCandidates(game.id, game.system!);
    const options: Option[] = [
      ...files.filter((f) => !f.isHelper).map((f) => ({ value: f.path, label: f.path })),
      ...files.filter((f) => f.isHelper).map((f) => ({ value: f.path, label: f.path, hint: "Installer oder Helfer" })),
    ];
    if (game.startFile && !options.some((o) => o.value === game.startFile))
      options.unshift({ value: game.startFile, label: game.startFile });
    if (!options.length)
      loadProblems.set(key, isComplete ? problems.none : problems.unreadable);
    loaded.set(key, options);
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    // The next use of the box asks again.
    asked.delete(key);
    if (e.status === 401) session.user = null;
    else loadProblems.set(key, e.message);
  }
}

// Confirming a guess.
const confirming = reactive(new Set<string>());
const rowErrors = reactive(new Map<string, string>());
const done = ref("");

/** What to tell when the view has nothing to show. */
const nothing = computed(() => {
  if (query.value.trim()) return { kind: "empty", icon: "search", title: "Kein Treffer", text: "Prüfe die Schreibweise oder sieh in den anderen Ansichten nach." } as const;
  if (games.value.length) return { kind: "success", icon: "check", title: "Alles erledigt", text: "In dieser Ansicht wartet kein Spiel auf dich." } as const;
  return { kind: "empty", icon: "folder", title: "Noch keine Spiele", text: "Lege Spiele in den Spieleordner und lies ihn in der Übersicht ein." } as const;
});

const heading = useTemplateRef("heading");

/** The rows that are shown, in their order. */
const order = () => sections.value.flatMap((s) => s.games.map((g) => g.id));

/** The focus goes to the next game, unless the user is somewhere else by now. */
async function focusNext(before: string[], id: string, controls: string[], fallback?: string) {
  await nextTick();
  const here = document.activeElement;
  if (here && here !== document.body && !here.closest(`#row-${id}`)) return;
  const index = before.indexOf(id);
  const next = [...before.slice(index + 1), ...before.slice(0, index).reverse()]
    .flatMap((other) => controls.map((c) => document.getElementById(`${c}-${other}`)))
    .find(Boolean);
  (next ?? (fallback ? document.getElementById(fallback) : null) ?? heading.value)?.focus();
}

async function fits(game: ManagedGame) {
  if (confirming.has(game.id)) return;
  confirming.add(game.id);
  rowErrors.delete(game.id);
  try {
    // The same as saving the guess unchanged on the page for matching.
    await api.setMatch(game.id, { source: null, mode: "entries", texts: [game.suggestionSource!], pictures: [], replacePictures: false });
    const before = order();
    await loadManage();
    done.value = `„${game.title}“ ist zugeordnet.`;
    if (!manage.data?.games.some((g) => g.id === game.id && isUnmatched(g)))
      await focusNext(before, game.id, ["fit", "choose"]);
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401) session.user = null;
    else rowErrors.set(game.id, e.message);
  } finally {
    confirming.delete(game.id);
  }
}

function choose(id: string) {
  const ids = order();
  const index = ids.indexOf(id);
  matchVisit.value = { id, next: [...ids.slice(index + 1), ...ids.slice(0, index).reverse()] };
  router.push({ name: "match", params: { id } });
}

// Releasing.
const { note, busy, release, undo } = useRelease();

const releaseOf = (game: ManagedGame): Release => ({ id: game.id, system: game.system!, path: fileOf(game) });

async function releaseOne(game: ManagedGame) {
  if (!fileOf(game) || busy.has(game.id)) return;
  const before = order();
  if (await release([releaseOf(game)])) await focusNext(before, game.id, ["release", "start", "open"], "undo-release");
}

const releasingAll = ref(false);
async function releaseAll(list: ManagedGame[]) {
  if (releasingAll.value) return;
  releasingAll.value = true;
  try {
    if (await release(list.filter(fileOf).map(releaseOf))) {
      await nextTick();
      // The button is gone with its section.
      if (document.activeElement === document.body) document.getElementById("undo-release")?.focus();
    }
  } finally {
    releasingAll.value = false;
  }
}

async function takeBack() {
  const first = note.value?.undo?.[0]?.id;
  if (!first || !(await undo())) return;
  await nextTick();
  (document.getElementById(`release-${first}`) ?? document.getElementById(`start-${first}`) ?? heading.value)?.focus();
}

function onKey(event: KeyboardEvent) {
  if (event.key !== "z" || !(event.ctrlKey || event.metaKey) || event.shiftKey || event.altKey) return;
  if ((event.target as HTMLElement).closest?.("input, textarea") || !note.value?.undo) return;
  event.preventDefault();
  takeBack();
}

watch([tab, filter], () => {
  note.value = null;
  done.value = "";
});

// A new answer can move a row into another section. The focus goes with it.
watch(
  () => manage.data,
  async () => {
    const id = document.activeElement?.id;
    if (!id) return;
    await nextTick();
    if (document.activeElement === document.body) document.getElementById(id)?.focus({ preventScroll: true });
  },
);

/** Back from a game: tell that it was saved and go on with the next one, or stay at the same. */
async function returned() {
  const visit = matchVisit.value;
  matchVisit.value = null;
  if (!visit) return;
  if (visit.savedTitle !== undefined) done.value = `„${visit.savedTitle}“ ist gespeichert.`;
  await nextTick();
  const ids = visit.savedTitle === undefined ? [visit.id] : (visit.next ?? []);
  ids.map((id) => document.getElementById(`choose-${id}`)).find(Boolean)?.focus();
}

let isGone = false;
onMounted(async () => {
  addEventListener("keydown", onKey);
  await loadManage();
  if (!isGone) await returned();
});
onUnmounted(() => {
  isGone = true;
  removeEventListener("keydown", onKey);
});
</script>

<template>
  <main class="page manage-page">
    <header class="head">
      <h1 ref="heading" tabindex="-1">Spiele</h1>
      <p v-if="manage.data">
        {{ ready.length === 1 ? "1 Spiel ist" : `${ready.length} Spiele sind` }} in der Bibliothek. Die übrigen sehen nur Admins,
        bis sie zugeordnet und installierbar sind.
      </p>
    </header>
    <StatusNote v-if="manage.error" kind="error" large>{{ manage.error }}</StatusNote>
    <StatusNote v-else-if="!manage.data" kind="loading" large>Wird geladen …</StatusNote>
    <template v-else>
      <div class="tabs" role="group" aria-label="Ansicht">
        <button v-for="t in tabs" :key="t.key" type="button" class="tab" :aria-pressed="tab === t.key" @click="go(t.key)">
          <strong>{{ t.count }}</strong>
          <span>{{ t.title }}<small>{{ t.text }}</small></span>
        </button>
      </div>
      <div class="tools">
        <input v-model="query" type="search" aria-label="Titel oder Ordner suchen" placeholder="Titel oder Ordner suchen" />
        <div v-if="tab === 'installation'" class="actions choice" role="group" aria-label="Filter">
          <button v-for="f in filters" :key="f.key" type="button" class="quiet" :aria-pressed="filter === f.key" @click="go(tab, f.key)">
            {{ f.title }}
          </button>
        </div>
      </div>
      <StatusNote v-if="tab === 'zuordnung' && manage.data.problem" kind="error">{{ manage.data.problem }}</StatusNote>
      <StatusNote v-if="done" kind="success">{{ done }}</StatusNote>

      <section v-for="section in sections" :key="section.key" class="block" :aria-labelledby="`section-${section.key}`">
        <div class="bulk">
          <div class="head">
            <h2 :id="`section-${section.key}`">{{ section.title }}</h2>
            <p>{{ section.text }}</p>
          </div>
          <button v-if="section.key === 'clear'" type="button" :aria-disabled="releasingAll" @click="releaseAll(section.games)">
            {{ section.games.length === 1 ? "Dieses Spiel freigeben" : `Alle ${section.games.length} freigeben` }}
          </button>
        </div>
        <ul class="game-rows">
          <li v-for="game in section.games" :id="`row-${game.id}`" :key="game.id" :class="section.kind">
            <div class="cover"><GamePicture :game="game" /></div>
            <div class="name">
              <b>{{ game.title }}<template v-if="game.edition">, {{ game.edition }}</template></b>
              <small v-if="section.kind === 'match'">Ordner: {{ game.folder }}</small>
              <small v-else>
                {{ [game.year, game.package].filter(Boolean).join(", ") }}
                <SystemIcon v-if="game.system && game.system !== 'windows'" :system="game.system" />
              </small>
              <small v-if="section.kind === 'start' && (loadProblems.get(keyOf(game)) ?? (game.startProblem && problems[game.startProblem]))">
                {{ loadProblems.get(keyOf(game)) ?? problems[game.startProblem!] }}
              </small>
            </div>

            <template v-if="section.kind === 'match'">
              <div class="say">
                <span v-if="game.state === 'pending'">Archieve sucht noch nach diesem Spiel …</span>
                <template v-else-if="game.suggestion">
                  <span>
                    <ShopIcon :name="shopName(game.suggestionSource ?? '') ?? ''" labelled class="before" />
                    <a v-if="game.suggestionAddress" :href="game.suggestionAddress" target="_blank" rel="noopener noreferrer">{{ game.suggestion }}</a>
                    <template v-else>{{ game.suggestion }}</template>
                  </span>
                  <small>Vermutung, Jahr oder Titel weicht ab</small>
                </template>
                <span v-else>Nichts gefunden</span>
              </div>
              <div class="actions">
                <button
                  v-if="game.state === 'match' && game.suggestionSource"
                  :id="`fit-${game.id}`"
                  type="button"
                  :aria-disabled="confirming.has(game.id)"
                  :aria-label="`Vermutung für ${game.title} stimmt`"
                  @click="fits(game)"
                >
                  {{ confirming.has(game.id) ? "Wird geladen …" : "Stimmt" }}
                </button>
                <button :id="`choose-${game.id}`" type="button" class="quiet" :aria-label="`Auswählen für ${game.title}`" @click="choose(game.id)">
                  Auswählen
                </button>
              </div>
              <StatusNote v-if="rowErrors.has(game.id)" class="row-error" kind="error">{{ rowErrors.get(game.id) }}</StatusNote>
            </template>

            <template v-else-if="section.kind === 'start'">
              <SelectBox
                v-if="canChoose(game)"
                :id="`start-${game.id}`"
                class="start-pick"
                :name="`Startdatei von ${game.title}`"
                :model-value="fileOf(game)"
                :options="optionsOf(game)"
                placeholder="Startdatei wählen"
                @update:model-value="chosen.set(keyOf(game), $event)"
                @need="need(game)"
              />
              <div class="actions">
                <button
                  v-if="canChoose(game)"
                  :id="`release-${game.id}`"
                  type="button"
                  :class="{ quiet: game.state === 'clear' }"
                  :disabled="!fileOf(game)"
                  :aria-disabled="busy.has(game.id)"
                  :aria-label="`${game.title} freigeben`"
                  @click="releaseOne(game)"
                >
                  Freigeben
                </button>
                <RouterLink :id="`open-${game.id}`" class="button quiet" :to="{ name: 'admin-versions', params: { id: game.id } }" :aria-label="`${game.title} öffnen`">
                  Öffnen
                </RouterLink>
              </div>
            </template>

            <template v-else-if="section.kind === 'info'">
              <div class="say"><span>{{ infoText(game) }}</span></div>
              <div class="actions">
                <RouterLink :id="`open-${game.id}`" class="button quiet" :to="{ name: 'admin-versions', params: { id: game.id } }" :aria-label="`${game.title} öffnen`">
                  Öffnen
                </RouterLink>
              </div>
            </template>

            <template v-else>
              <div class="say"><span>{{ game.startFile ? `Startet ${game.startFile}` : "" }}</span></div>
              <div class="actions">
                <RouterLink class="button quiet" :to="{ name: 'admin-game', params: { id: game.id } }" :aria-label="`${game.title} bearbeiten`">
                  Bearbeiten
                </RouterLink>
              </div>
            </template>
          </li>
        </ul>
      </section>
      <StatusNote v-if="!sections.length" :kind="nothing.kind" :icon="nothing.icon" :title="nothing.title" role="status">
        {{ nothing.text }}
      </StatusNote>
      <ReleaseBar :note="note" :busy="busy.size > 0" @undo="takeBack" />
    </template>
  </main>
</template>
