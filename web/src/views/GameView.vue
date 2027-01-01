<script setup lang="ts">
import { computed, nextTick, onMounted, ref } from "vue";
import DescriptionEditor from "../DescriptionEditor.vue";
import ExtrasTeaser from "../ExtrasTeaser.vue";
import GameInstall from "../GameInstall.vue";
import GamePicture from "../GamePicture.vue";
import MarkdownText from "../MarkdownText.vue";
import MatchPicker from "../MatchPicker.vue";
import MediaViewer from "../MediaViewer.vue";
import PictureStrip from "../PictureStrip.vue";
import StartEntries from "../StartEntries.vue";
import SystemIcon from "../SystemIcon.vue";
import VersionOrder from "../VersionOrder.vue";
import { formatDate, useAction } from "../lib/action";
import { api, languageNames, type GamePage, type GameVersion, type GameVersions, type MatchLink } from "../lib/api";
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
  // Another entry has other texts, so the AI may be asked again.
  queued.value = false;
  closeMatch();
}

const starting = ref(false);
async function closeStarts() {
  starting.value = false;
  await nextTick();
  document.getElementById("change-starts")?.focus();
}

const sourceNames: Record<string, string> = { steam: "Steam", gog: "GOG", wikipedia: "Wikipedia" };
const sources = computed(() => game.value?.descriptionSources?.split(" ").filter(Boolean) ?? []);

/** Where the shown description comes from. */
const origin = computed(() => {
  if (!game.value?.description) return null;
  const { descriptionLanguage: language, descriptionBy: model, hasOwnDescription } = game.value;
  const other = language && language !== session.user?.descriptionLanguage ? `Nur auf ${languageNames[language]} vorhanden.` : "";
  if (hasOwnDescription) return other ? { other } : null;

  const names = [...new Set(sources.value.flatMap((s) => sourceNames[s.split(":")[0]!] ?? []))];
  const list = new Intl.ListFormat("de-DE").format(names);
  const text = model
    ? `Geschrieben von einer KI (${model})${list && ` aus Texten von ${list}`}.`
    : list && `${names.length === 1 ? "Quelle" : "Quellen"}: ${list}`;

  // The article in the language of the text, if there is one.
  const articles = sources.value.flatMap((s) => {
    const found = /^wikipedia:(de|en):(.+)$/.exec(s);
    return found ? [{ language: found[1], address: `https://${found[1]}.wikipedia.org/wiki/${encodeURIComponent(found[2]!)}` }] : [];
  });
  const article = (articles.find((a) => a.language === language) ?? articles[0])?.address;
  return { other, text, wikipedia: names.includes("Wikipedia"), article };
});

const hasAi = ref(false);
const queued = ref(false);
const rewriting = useAction();
const rewrite = () =>
  rewriting.run(async () => {
    await api.rewriteDescription(props.id);
    queued.value = true;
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
          <MatchPicker v-if="matching" :id="id" :title="game.title" @saved="matched" @cancel="closeMatch" />
          <StartEntries v-if="starting" :id="id" :game="game" :versions="versions ?? []" @saved="(page) => (game = page)" @close="closeStarts" />
          <div v-if="manages && game.match.state === 'unsure' && !matching && !describing && !searching && !starting" class="doubt">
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
          <div v-else-if="game.description && !matching && !starting" class="description">
            <MarkdownText :text="game.description" :lang="game.descriptionLanguage ?? undefined" />
            <div v-if="origin" class="origin">
              <p v-if="origin.other">{{ origin.other }}</p>
              <p v-if="origin.text">{{ origin.text }}</p>
              <p v-if="origin.wikipedia">
                <a href="https://creativecommons.org/licenses/by-sa/4.0/deed.de" target="_blank" rel="noopener noreferrer">Wikipedia-Text unter CC BY-SA 4.0</a>
                <template v-if="origin.article">, <a :href="origin.article" target="_blank" rel="noopener noreferrer">zum Artikel</a></template>
              </p>
            </div>
          </div>
          <p v-else-if="searching && !starting" role="status">Beschreibung wird gesucht …</p>
          <p v-else-if="game.detailsPending && !matching && !starting">Die Beschreibung lässt sich gerade nicht laden. Schau in ein paar Minuten noch einmal vorbei.</p>
          <p v-else-if="!matching && !starting">Zu diesem Spiel gibt es noch keine Beschreibung.</p>
          <div v-if="manages && !describing && !searching && !matching && !starting" class="actions">
            <button class="quiet" @click="describing = true">
              {{ game.description ? "Beschreibung bearbeiten" : "Beschreibung schreiben" }}
            </button>
            <button v-if="hasAi && sources.length" class="quiet" :disabled="queued || rewriting.busy.value" @click="rewrite">
              Von der KI neu schreiben
            </button>
          </div>
          <p v-if="queued" role="status">Der neue Text wird im Hintergrund geschrieben.</p>
          <p v-if="rewriting.error.value" class="error" role="alert">{{ rewriting.error.value }}</p>
          <PictureStrip v-if="shots.length" :pictures="shots" @view="view" />
          <MediaViewer v-if="viewing !== null && shots[viewing]" v-model:index="viewing" :names="shots.map((s) => s.name)" @close="viewing = null">
            <p v-if="broken === shots[viewing]!.address" role="alert">Dieses Bild lässt sich nicht anzeigen. Versuche es später noch einmal.</p>
            <img v-else :src="shots[viewing]!.address" :alt="shots[viewing]!.name" @error="broken = shots[viewing]!.address" />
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
            <button v-if="!describing && !searching && !matching && !starting" id="change-starts" class="quiet" @click="starting = true">
              Startdateien
            </button>
            <button v-if="!describing && !searching && !matching && !starting" id="change-match" class="quiet" @click="openMatch">
              Zuordnung ändern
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
