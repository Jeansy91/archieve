<script setup lang="ts">
import { computed, onMounted, ref } from "vue";
import AlbumList from "../AlbumList.vue";
import ExtraViewer from "../ExtraViewer.vue";
import GamePicture from "../GamePicture.vue";
import MediaIcon from "../MediaIcon.vue";
import PdfCover from "../PdfCover.vue";
import VideoStill from "../VideoStill.vue";
import { useAction } from "../lib/action";
import { api, downloadExtra, downloadGroup, previewAddress, type ExtraFile, type GameExtra, type GamePage, type Song } from "../lib/api";
import { inClient } from "../lib/client";
import { albumsOf, bestPicture, kindNames, nameOf, sortExtras } from "../lib/extras";
import { formatSize } from "../lib/games";
import { pause } from "../lib/player";

const props = defineProps<{ id: string }>();

const { error, run } = useAction();
const game = ref<GamePage | null>(null);
const extras = ref<GameExtra[] | null>(null);
const songs = ref(new Map<string, Song>());

onMounted(() =>
  run(async () => {
    const [found, all] = await Promise.all([api.game(props.id), api.extras(props.id)]);
    game.value = found;
    extras.value = sortExtras(all);
    if (!all.some((e) => e.files.some((f) => f.view === "audio"))) return;
    // Takes a moment the first time. Until then, the names of the files have to do.
    api.songs(props.id).then((list) => (songs.value = new Map(list.map((s) => [s.path, s]))), () => {});
  }),
);

const lead = computed(() => extras.value && bestPicture(extras.value));

const shape = (kind: string) => (kind === "avatar" ? "square" : kind === "poster" ? "tall" : "wide");

const sections = computed(() =>
  (extras.value ?? []).map(({ kind, files }) => {
    const albums = albumsOf(files, songs.value, game.value!.title);
    const covers = new Set(albums.map((a) => a.cover));
    const rest = files.filter((f) => f.view !== "audio" && !covers.has(f));
    return {
      kind,
      name: kindNames[kind] ?? kind,
      count: rest.length + albums.reduce((sum, a) => sum + a.tracks.length, 0),
      albums,
      groups: [...Map.groupBy(rest, (f) => f.group)].map(([name, all]) => ({
        key: `${kind}/${name}`,
        name: name.replaceAll("/", ", "),
        pictures: all.filter((f) => f.view === "image"),
        books: all.filter((f) => f.view === "pdf"),
        videos: all.filter((f) => f.view === "video"),
        others: all.filter((f) => !f.view),
      })),
    };
  }),
);

// Hundreds of pictures would bury what comes after them.
const few = 11;
const complete = ref(new Set<string>());
const shown = (key: string, pictures: ExtraFile[]) =>
  complete.value.has(key) || pictures.length <= few + 3 ? pictures : pictures.slice(0, few);

const goTo = (kind: string) => document.getElementById(kind)?.scrollIntoView();

// What the viewer can leaf through: everything of the same kind except music.
const viewing = ref<{ files: ExtraFile[]; index: number } | null>(null);
function view(kind: string, file: ExtraFile) {
  const files = extras.value!.find((e) => e.kind === kind)!.files.filter((f) => f.view && f.view !== "audio");
  if (file.view === "video") pause();
  viewing.value = { files, index: files.indexOf(file) };
}

const note = ref("");
const save = (name: string, work: () => Promise<string | null>) =>
  run(async () => {
    // Only the client waits here. A browser shows its downloads itself.
    if (inClient) note.value = `${name} wird heruntergeladen …`;
    try {
      const place = await work();
      note.value = place ? `Gespeichert: ${place}` : "";
    } catch (e) {
      note.value = "";
      throw e;
    }
  });
const download = (file: ExtraFile) => save(file.name, () => downloadExtra(props.id, file));
</script>

<template>
  <main v-if="game && extras" class="extras">
    <div class="hero">
      <img v-if="lead" :src="previewAddress(id, lead, true)" alt="" />
      <img v-else-if="game.pictures[0]" :src="game.pictures[0]" alt="" />
      <GamePicture v-else :game="game" wide />
      <RouterLink :to="{ name: 'game', params: { id } }">Zum Spiel</RouterLink>
      <div class="planes">
        <div>
          <div>
            <h1>Extras</h1>
            <p>{{ game.title }}</p>
          </div>
        </div>
      </div>
    </div>
    <div v-if="sections.length > 1" class="kinds">
      <button v-for="section in sections" :key="section.kind" @click="goTo(section.kind)">
        {{ section.name }} <small>{{ section.count }}</small>
      </button>
    </div>
    <p v-if="error" class="error notice" role="alert">{{ error }}</p>
    <p v-else-if="note" class="success notice" role="status">{{ note }}</p>
    <p v-if="!sections.length" class="notice">Zu diesem Spiel gibt es keine Extras.</p>

    <section v-for="section in sections" :id="section.kind" :key="section.kind" :class="shape(section.kind)">
      <h2>{{ section.name }}</h2>
      <AlbumList
        v-for="album in section.albums"
        :key="album.group"
        :game="game"
        :album="album"
        @download="download"
        @download-all="save(album.title, () => downloadGroup(id, section.kind, album.group, album.title))"
      />
      <div v-for="group in section.groups" :key="group.key" class="group">
        <h3 v-if="group.name">{{ group.name }}</h3>
        <ul v-if="group.books.length" class="books">
          <li v-for="file in group.books" :key="file.path">
            <button :aria-label="`${nameOf(file)} ansehen`" @click="view(section.kind, file)"><PdfCover :id="id" :file="file" /></button>
            <div>
              <strong>{{ nameOf(file) }}</strong>
              <small>{{ formatSize(file.size) }}</small>
            </div>
            <button class="icon" :aria-label="`${file.name} herunterladen`" title="Herunterladen" @click="download(file)"><MediaIcon name="download" /></button>
          </li>
        </ul>
        <ul v-if="group.videos.length" class="videos">
          <li v-for="file in group.videos" :key="file.path">
            <button :aria-label="`${nameOf(file)} ansehen`" @click="view(section.kind, file)">
              <VideoStill :id="id" :file="file" />
              <span class="format"><MediaIcon name="play" /></span>
            </button>
            <div>
              <strong>{{ nameOf(file) }}</strong>
              <small>{{ formatSize(file.size) }}</small>
            </div>
            <button class="icon" :aria-label="`${file.name} herunterladen`" title="Herunterladen" @click="download(file)"><MediaIcon name="download" /></button>
          </li>
        </ul>
        <template v-if="group.pictures.length">
          <ul class="pictures" :class="{ first: shape(section.kind) === 'wide' && group.pictures.length > 4 }">
            <li v-for="(file, index) in shown(group.key, group.pictures)" :key="file.path">
              <button :aria-label="`${nameOf(file)} ansehen`" :title="nameOf(file)" @click="view(section.kind, file)">
                <img :src="previewAddress(id, file, index === 0 && group.pictures.length > 4)" alt="" loading="lazy" decoding="async" />
              </button>
            </li>
          </ul>
          <button v-if="shown(group.key, group.pictures).length < group.pictures.length" class="quiet" @click="complete.add(group.key)">
            Alle {{ group.pictures.length }} Bilder zeigen
          </button>
        </template>
        <ul v-if="group.others.length" class="files">
          <li v-for="file in group.others" :key="file.path">
            <strong>{{ file.name }}</strong>
            <small>{{ formatSize(file.size) }}</small>
            <button class="icon" :aria-label="`${file.name} herunterladen`" title="Herunterladen" @click="download(file)"><MediaIcon name="download" /></button>
          </li>
        </ul>
      </div>
    </section>
    <ExtraViewer
      v-if="viewing"
      :id="id"
      v-model:index="viewing.index"
      :files="viewing.files"
      :note="error || note"
      @close="viewing = null"
      @download="download"
    />
  </main>
  <main v-else-if="error" class="page">
    <p class="error" role="alert">{{ error }}</p>
    <RouterLink :to="{ name: 'game', params: { id } }">Zum Spiel</RouterLink>
  </main>
</template>
