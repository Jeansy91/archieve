<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from "vue";
import DescriptionEditor from "../DescriptionEditor.vue";
import ExtrasTeaser from "../ExtrasTeaser.vue";
import FoldedText from "../FoldedText.vue";
import GameInstall from "../GameInstall.vue";
import GamePicture from "../GamePicture.vue";
import MatchPicker from "../MatchPicker.vue";
import MediaViewer from "../MediaViewer.vue";
import PicturePicker from "../PicturePicker.vue";
import PictureStrip from "../PictureStrip.vue";
import StartEntries from "../StartEntries.vue";
import SystemIcon from "../SystemIcon.vue";
import VersionOrder from "../VersionOrder.vue";
import { formatDate, useAction } from "../lib/action";
import {
  api, ApiError, languageNames, type GamePage, type GameVersion, type GameVersions, type MatchLink, type WritingStatus,
} from "../lib/api";
import { inClient } from "../lib/client";
import { formatSize } from "../lib/games";
import { manages, session } from "../lib/session";

const props = defineProps<{ id: string }>();

const { busy, error, run } = useAction();
const game = ref<GamePage | null>(null);
const searching = ref(false);
// The first picture is the large one at the top of the page.
const shots = computed(() => (game.value?.pictures.slice(1) ?? []).map((address, i) => ({ key: address, name: `Bild ${i + 1}`, address })));
const viewing = ref<number | null>(null);
const broken = ref("");
function view(index: number) {
  broken.value = "";
  viewing.value = index;
}
const content = ref<GameVersions | null>(null);
const versions = computed(() => content.value?.versions);
// Systems share the names, so each one is sorted once.
const versionNames = computed(() => [...new Set(versions.value?.flatMap((v) => v.version ?? []))]);
const sorting = ref(false);

const listOf = (isNewest: boolean) => {
  // A game without a version for Windows only has nothing to tell.
  const shown = versions.value?.filter((v) => v.version || v.system !== "windows" || versions.value!.length > 1);
  const list = shown?.filter((v) => v.isNewest === isNewest);
  return list?.length ? list : null;
};

const olderVersions = "Ältere Versionen";
const showOlder = ref(false);

const installRow = "Installieren";
const forWindows = computed(() => !!versions.value?.some((v) => v.system === "windows"));
/** What the browser says about installing. The client has its install button instead. */
const install = computed(() => {
  if (inClient) return "";
  if (forWindows.value) return "Mit dem Windows-Client";
  return versions.value?.length === 0 ? "Noch nicht möglich" : "";
});

const matchRow = "Zuordnung";
const picturesRow = "Bilder";
const shops: Record<string, string> = { steam: "Steam", gog: "GOG", wikidata: "Wikipedia" };
const shopOf = (entry: MatchLink) => shops[entry.source.split(":")[0]!] ?? entry.name ?? "Eintrag";

const facts = computed((): [string, string | number | GameVersion[]][] => {
  if (!game.value) return [];
  const { edition, genre, year, developer, addedAt, size, isGog, match } = game.value;
  const all: [string, string | number | GameVersion[] | null][] = [
    ["Edition", edition],
    ["Genre", genre],
    ["Erschienen", year],
    ["Entwickler", developer],
    ["Herkunft", isGog ? "GOG" : ""],
    // The links themselves come from the game, the number only decides whether the row shows.
    [matchRow, match.texts.length],
    [picturesRow, match.pictures.length],
    ["Version", listOf(true)],
    [olderVersions, listOf(false)],
    [installRow, install.value],
    ["Größe", formatSize(size)],
    ["Hinzugefügt", formatDate(addedAt)],
  ];
  return all.filter((fact): fact is [string, string | number | GameVersion[]] => !!fact[1]);
});

const describing = ref(false);
const matching = ref(false);
let opener: HTMLElement | null = null;
function openMatch(event: Event) {
  opener = event.currentTarget as HTMLElement;
  matching.value = true;
}
async function closeMatch() {
  matching.value = false;
  await nextTick();
  // The button of the note may be gone, the one next to the facts stays.
  (opener?.isConnected ? opener : document.getElementById("change-match"))?.focus();
}
function matched(page: GamePage) {
  game.value = page;
  // Another entry cancels a requested text, so ask anew.
  stopAsking();
  writing.value = null;
  written.value = false;
  if (hasAi.value) askWriting();
  closeMatch();
}

const starting = ref(false);
async function closeStarts() {
  starting.value = false;
  await nextTick();
  document.getElementById("change-starts")?.focus();
}

const picking = ref(false);
async function closePictures() {
  picking.value = false;
  await nextTick();
  document.getElementById("change-pictures")?.focus();
}
function picked(page: GamePage) {
  game.value = page;
  closePictures();
}

const sources = computed(() => game.value?.descriptionSources?.split(" ").filter(Boolean) ?? []);

/** What is to tell about the shown description. */
const origin = computed(() => {
  if (!game.value?.description) return null;
  const { descriptionLanguage: language, hasOwnDescription } = game.value;
  const other = language && language !== session.user?.descriptionLanguage ? `Nur auf ${languageNames[language]} vorhanden.` : "";

  // The Wikipedia article in the language of the text, if there is one.
  const articles = (hasOwnDescription ? [] : sources.value).flatMap((s) => {
    const found = /^wikipedia:(de|en):(.+)$/.exec(s);
    return found ? [{ language: found[1], address: `https://${found[1]}.wikipedia.org/wiki/${encodeURIComponent(found[2]!)}` }] : [];
  });
  const article = (articles.find((a) => a.language === language) ?? articles[0])?.address;
  return { other, article };
});

const hasAi = ref(false);
const rewriting = useAction();
const rewrite = () =>
  rewriting.run(async () => {
    await api.rewriteDescription(props.id);
    writing.value = { state: "writing", problem: null, pausedUntil: null };
    written.value = false;
    askWriting();
  });

/** The last known state of a requested text. */
const writing = ref<WritingStatus | null>(null);
/** A requested text arrived while the page was open. */
const written = ref(false);
const isWaiting = (status: WritingStatus | null) => status?.state === "writing" || status?.state === "paused";

let timer: number | undefined;
// Answers to older questions are dropped.
let question = 0;
let isGone = false;
function stopAsking() {
  question++;
  clearTimeout(timer);
}
const askLater = () => (timer = window.setTimeout(askWriting, writing.value?.state === "paused" ? 30_000 : 3_000));
async function askWriting() {
  stopAsking();
  if (isGone) return;
  const asked = question;
  try {
    const answer = await api.rewriteStatus(props.id);
    if (asked !== question) return;
    if (answer.state === "idle" && isWaiting(writing.value)) {
      const page = await api.game(props.id);
      if (asked !== question) return;
      // It may also end without a new text, for example if the AI was switched off.
      written.value = page.hasOwnDescription || page.description !== game.value?.description;
      game.value = page;
    }
    writing.value = answer;
    if (isWaiting(answer)) askLater();
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401) session.user = null;
    else if (asked === question) askLater();
  }
}
// Also on opening the page, a text may have been asked for before.
watch(
  () => hasAi.value && sources.value.length > 0,
  (can) => can && askWriting(),
);
onUnmounted(() => {
  isGone = true;
  stopAsking();
});

const timeFormat = new Intl.DateTimeFormat("de-DE", { timeStyle: "short" });
function continuesAt(iso: string) {
  const until = new Date(iso);
  const day = until.toDateString() === new Date().toDateString() ? "" : `am ${formatDate(iso)} `;
  return `Weiter geht es ${day}um ${timeFormat.format(until)}.`;
}

/** What is to tell about a requested text. */
const writingNote = computed(() => {
  const { state, problem, pausedUntil } = writing.value ?? {};
  if (state === "writing") return "Der neue Text erscheint hier von selbst. Das kann ein paar Minuten dauern.";
  if (state === "paused") return [problem, pausedUntil && continuesAt(pausedUntil)].filter(Boolean).join(" ");
  if (state === "failed") return ["Die KI konnte keinen neuen Text schreiben.", problem].filter(Boolean).join(" ");
  if (!written.value) return "";
  return game.value?.hasOwnDescription ? "Der neue Text ist fertig. Angezeigt wird weiter dein eigener." : "Der neue Text ist da.";
});
onMounted(() => {
  // Without an answer the button just stays away.
  if (manages.value) api.ai().then((ai) => (hasAi.value = !!ai.provider), () => {});
});
const editing = ref(false);
const edition = ref("");
function edit() {
  edition.value = game.value?.edition ?? "";
  editing.value = true;
}
const save = () =>
  run(async () => {
    game.value = await api.setEdition(props.id, edition.value);
    editing.value = false;
  });

onMounted(() =>
  run(async () => {
    game.value = await api.game(props.id);
    // The page is complete without them, for example while the drive is not connected.
    api.versions(props.id).then((found) => (content.value = found), () => {});
    if (!game.value.detailsPending) return;
    // What is known already shows at once, the rest follows.
    searching.value = true;
    try {
      game.value = await api.loadDetails(props.id);
    } finally {
      searching.value = false;
    }
  }),
);
</script>

<template>
  <main>
    <template v-if="game">
      <div class="hero">
        <img v-if="game.pictures[0]" :src="game.pictures[0]" alt="" />
        <GamePicture v-else :game="game" wide />
        <img v-if="game.logo" class="logo" :src="game.logo" alt="" />
        <RouterLink to="/">Alle Spiele</RouterLink>
        <div class="planes">
          <div>
            <div>
              <h1 :class="{ long: game.title.length > 32 }">{{ game.title }}</h1>
              <p v-if="game.edition || game.genre || game.year">{{ [game.edition, game.genre, game.year].filter(Boolean).join(", ") }}</p>
            </div>
          </div>
          <div>
            <strong>{{ formatSize(game.size) }}</strong>
          </div>
        </div>
      </div>
      <div class="about">
        <div>
          <GameInstall v-if="inClient" :id="id" :title="game.title" :versions="content" />
          <MatchPicker v-if="matching" :id="id" :title="game.title" show-folder @saved="matched" @cancel="closeMatch" />
          <StartEntries v-if="starting" :id="id" :game="game" :versions="versions ?? []" @saved="(page) => (game = page)" @close="closeStarts" />
          <PicturePicker v-if="picking" :id="id" :title="game.title" @saved="picked" @cancel="closePictures" />
          <div v-if="manages && game.match.state === 'unsure' && !matching && !describing && !searching && !starting && !picking" class="doubt">
            <p class="problem">Archieve ist nicht sicher, ob das das richtige Spiel ist.</p>
            <div class="actions">
              <button class="quiet" @click="openMatch">Zuordnung prüfen</button>
            </div>
          </div>
          <DescriptionEditor
            v-if="describing"
            :game="game"
            @changed="(saved) => (game = saved)"
            @close="describing = false"
          />
          <div v-else-if="game.description && !matching && !starting && !picking" class="description">
            <FoldedText :text="game.description" :lang="game.descriptionLanguage ?? undefined">
              <p v-if="origin?.article" class="origin">
                <a :href="origin.article" title="Wikipedia, CC BY-SA 4.0" target="_blank" rel="noopener noreferrer">Quelle</a>
              </p>
            </FoldedText>
            <p v-if="origin?.other" class="origin">{{ origin.other }}</p>
          </div>
          <p v-else-if="searching && !starting && !picking" role="status">Beschreibung wird gesucht …</p>
          <p v-else-if="game.detailsPending && !matching && !starting && !picking">Die Beschreibung lässt sich gerade nicht laden. Schau in ein paar Minuten noch einmal vorbei.</p>
          <p v-else-if="!matching && !starting && !picking">Zu diesem Spiel gibt es noch keine Beschreibung.</p>
          <div class="describing">
            <div v-if="manages && !describing && !searching && !matching && !starting && !picking" class="actions">
              <button class="quiet" @click="describing = true">
                {{ game.description ? "Beschreibung bearbeiten" : "Beschreibung schreiben" }}
              </button>
              <button
                v-if="hasAi && sources.length"
                class="quiet"
                :class="{ working: writing?.state === 'writing' }"
                :disabled="isWaiting(writing) || rewriting.busy.value"
                @click="rewrite"
              >
                <!-- Both labels share one place, so that the button keeps its width. -->
                <span class="labels">
                  <span :class="{ off: writing?.state === 'writing' }">Von der KI neu schreiben</span>
                  <span :class="{ off: writing?.state !== 'writing' }">
                    <span class="busy-bars" aria-hidden="true"><i></i><i></i><i></i></span>
                    KI schreibt …
                  </span>
                </span>
              </button>
            </div>
            <p
              v-if="writingNote"
              :key="writing?.state"
              class="writing-note"
              :class="{ failed: writing?.state === 'failed' }"
              :role="writing?.state === 'failed' ? 'alert' : 'status'"
            >
              {{ writingNote }}
            </p>
            <p v-if="rewriting.error.value" class="error" role="alert">{{ rewriting.error.value }}</p>
          </div>
          <PictureStrip v-if="shots.length" :pictures="shots" @view="view" />
          <MediaViewer v-if="viewing !== null && shots[viewing]" v-model:index="viewing" :names="shots.map((s) => s.name)" :thumbs="shots.map((s) => s.address)" @close="viewing = null">
            <p v-if="broken === shots[viewing]!.address" role="alert">Dieses Bild lässt sich nicht anzeigen. Versuche es später noch einmal.</p>
            <img v-else class="own-size" :src="shots[viewing]!.address" :alt="shots[viewing]!.name" @error="broken = shots[viewing]!.address" />
          </MediaViewer>
          <ExtrasTeaser :id="id" />
        </div>
        <aside>
          <img v-if="game.cover" :src="game.cover" alt="" />
          <dl class="facts">
            <div v-for="[name, value] in facts" :key="name">
              <dt v-if="name === olderVersions && Array.isArray(value)">
                <button class="accordion" :aria-expanded="showOlder" @click="showOlder = !showOlder">
                  {{ value.length === 1 ? "1 ältere Version" : `${value.length} ältere Versionen` }}
                  <svg viewBox="0 0 24 24" aria-hidden="true"><path d="m6 9.5 6 6 6-6" /></svg>
                </button>
              </dt>
              <dt v-else>{{ name }}</dt>
              <dd v-if="name === matchRow || name === picturesRow">
                <template v-for="(entry, i) in name === matchRow ? game.match.texts : game.match.pictures" :key="entry.source">
                  <template v-if="i">, </template>
                  <a v-if="entry.address" :href="entry.address" :title="entry.name ?? undefined" target="_blank" rel="noopener noreferrer">{{ shopOf(entry) }}</a>
                  <span v-else :title="entry.name ?? undefined">{{ shopOf(entry) }}</span>
                </template>
              </dd>
              <dd v-else-if="Array.isArray(value)" v-show="name !== olderVersions || showOlder">
                <ul>
                  <li v-for="v in value" :key="`${v.system} ${v.version}`">{{ v.version }} <SystemIcon :system="v.system" /></li>
                </ul>
              </dd>
              <dd v-else-if="name === installRow && forWindows">
                <RouterLink to="/windows-client">{{ value }}</RouterLink>
              </dd>
              <dd v-else>{{ value }}</dd>
            </div>
          </dl>
          <form v-if="editing" @submit.prevent="save">
            <label>
              Edition
              <input v-model="edition" maxlength="60" placeholder="z. B. Gold Edition" @vue:mounted="({ el }: { el: unknown }) => (el as HTMLInputElement).focus()" />
              <small>Leer lassen, um sie zu entfernen.</small>
            </label>
            <p v-if="error" class="error" role="alert">{{ error }}</p>
            <div class="actions">
              <button :disabled="busy">Speichern</button>
              <button type="button" class="quiet" @click="editing = false">Abbrechen</button>
            </div>
          </form>
          <VersionOrder
            v-else-if="sorting"
            :id="id"
            :versions="versionNames"
            :sorted-by-hand="content!.isSortedByHand"
            @saved="(saved) => ((content = saved), (sorting = false))"
            @cancel="sorting = false"
          />
          <div v-else-if="manages" class="actions">
            <button class="quiet" @click="edit">
              {{ game.edition ? "Edition ändern" : "Edition angeben" }}
            </button>
            <button v-if="versionNames.length > 1" class="quiet" @click="sorting = true">Versionen sortieren</button>
            <button v-if="!describing && !searching && !matching && !starting && !picking" id="change-starts" class="quiet" @click="starting = true">
              Startdateien
            </button>
            <button v-if="!describing && !searching && !matching && !starting && !picking" id="change-match" class="quiet" @click="openMatch">
              Zuordnung ändern
            </button>
            <button v-if="!describing && !searching && !matching && !starting && !picking" id="change-pictures" class="quiet" @click="picking = true">
              Bilder auswählen
            </button>
          </div>
        </aside>
      </div>
    </template>
    <div v-else-if="error" class="page">
      <p class="error" role="alert">{{ error }}</p>
      <RouterLink to="/">Alle Spiele</RouterLink>
    </div>
  </main>
</template>
