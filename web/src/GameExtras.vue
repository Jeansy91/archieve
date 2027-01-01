<script setup lang="ts">
import { computed, nextTick, onMounted, ref } from "vue";
import ExtraViewer from "./ExtraViewer.vue";
import { useAction } from "./lib/action";
import { api, downloadExtra, extraAddress, previewAddress, type ExtraFile, type GameExtra } from "./lib/api";
import { inClient } from "./lib/client";
import { collator, formatSize } from "./lib/games";

const props = defineProps<{ id: string }>();

const names: Record<string, string> = {
  soundtrack: "Soundtrack",
  manual: "Handbuch",
  guide: "Lösungsbuch",
  artbook: "Artbook",
  artwork: "Artwork",
  wallpaper: "Wallpaper",
  avatar: "Avatare",
  poster: "Poster",
  map: "Karten",
  comic: "Comic",
  book: "Buch",
  video: "Videos",
  other: "Sonstiges",
};

const { error, run } = useAction();
const extras = ref<GameExtra[]>([]);
const open = ref(new Set<string>());
const note = ref("");

onMounted(async () => {
  // The page is complete without them, for example while the drive is not connected.
  const found = await api.extras(props.id).catch(() => []);
  extras.value = found.map((extra) => ({
    ...extra,
    files: extra.files.sort((a, b) => collator.compare(a.group, b.group) || collator.compare(a.name, b.name)),
  }));
});

function toggle(kind: string) {
  if (!open.value.delete(kind)) open.value.add(kind);
}

const titleOf = (file: ExtraFile) => file.name.replace(/\.[^.]+$/, "");

/** Pictures become tiles, everything else a list. */
const sections = computed(() =>
  extras.value.map(({ kind, files }) => ({
    kind,
    count: files.length,
    groups: [...Map.groupBy(files, (f) => f.group)].map(([name, all]) => ({
      name,
      pictures: all.filter((f) => f.view === "image"),
      others: all.filter((f) => f.view !== "image"),
    })),
  })),
);

// What the viewer can leaf through: everything of the same kind except music.
const viewing = ref<{ files: ExtraFile[]; index: number } | null>(null);
function view(kind: string, file: ExtraFile) {
  const files = extras.value.find((e) => e.kind === kind)!.files.filter((f) => f.view && f.view !== "audio");
  player.value?.pause();
  viewing.value = { files, index: files.indexOf(file) };
}

const player = ref<HTMLAudioElement | null>(null);
const playing = ref<{ files: ExtraFile[]; index: number } | null>(null);
const track = computed(() => playing.value?.files[playing.value.index]);
async function play(files: ExtraFile[], index: number) {
  if (!files[index]) return;
  playing.value = { files, index };
  await nextTick();
  // Changing the track quickly cancels the one before, which is no error.
  player.value?.play().catch(() => {});
}
const playFile = (kind: string, file: ExtraFile) => {
  const files = extras.value.find((e) => e.kind === kind)!.files.filter((f) => f.view === "audio");
  play(files, files.indexOf(file));
};
const step = (by: number) => playing.value && play(playing.value.files, playing.value.index + by);

const download = (file: ExtraFile) =>
  run(async () => {
    // Only the client waits here. A browser shows its downloads itself.
    if (inClient) note.value = `${file.name} wird heruntergeladen …`;
    const place = await downloadExtra(props.id, file);
    note.value = place ? `Gespeichert: ${place}` : "";
  });
</script>

<template>
  <section v-if="sections.length" class="extras">
    <h2>Extras</h2>
    <p v-if="error" class="error" role="alert">{{ error }}</p>
    <p v-else-if="note" class="success" role="status">{{ note }}</p>
    <div v-for="section in sections" :key="section.kind" class="extra" :class="{ open: open.has(section.kind) }">
      <button class="accordion" :aria-expanded="open.has(section.kind)" @click="toggle(section.kind)">
        <span>{{ names[section.kind] ?? section.kind }}</span>
        <small>{{ section.count === 1 ? "1 Datei" : `${section.count} Dateien` }}</small>
        <svg viewBox="0 0 24 24" aria-hidden="true"><path d="m6 9.5 6 6 6-6" /></svg>
      </button>
      <template v-if="open.has(section.kind)">
        <div v-for="group in section.groups" :key="group.name">
          <h3 v-if="group.name">{{ group.name.replaceAll("/", ", ") }}</h3>
          <ul v-if="group.pictures.length" class="tiles">
            <li v-for="file in group.pictures" :key="file.path">
              <button :aria-label="`${titleOf(file)} ansehen`" :title="titleOf(file)" @click="view(section.kind, file)">
                <img :src="previewAddress(id, file)" alt="" loading="lazy" decoding="async" />
              </button>
            </li>
          </ul>
          <ul v-if="group.others.length" class="files">
            <li v-for="file in group.others" :key="file.path" :aria-current="track?.path === file.path || undefined">
              <div>
                <strong>{{ file.view ? titleOf(file) : file.name }}</strong>
                <small>{{ formatSize(file.size) }}</small>
              </div>
              <button v-if="file.view === 'audio'" class="quiet" @click="playFile(section.kind, file)">Anhören</button>
              <button v-else-if="file.view" class="quiet" @click="view(section.kind, file)">Ansehen</button>
              <button class="quiet" :aria-label="`${file.name} herunterladen`" title="Herunterladen" @click="download(file)">↓</button>
            </li>
          </ul>
        </div>
      </template>
    </div>
    <div v-if="track" class="player">
      <strong>{{ titleOf(track) }}</strong>
      <button class="quiet" :disabled="playing!.index === 0" aria-label="Vorheriger Titel" @click="step(-1)">←</button>
      <audio ref="player" :src="extraAddress(id, track)" controls @ended="step(1)" @error="note = `${track.name} lässt sich hier nicht abspielen. Lade die Datei herunter, um sie anzuhören.`"></audio>
      <button class="quiet" :disabled="playing!.index === playing!.files.length - 1" aria-label="Nächster Titel" @click="step(1)">→</button>
      <button class="quiet" @click="playing = null">Schließen</button>
    </div>
    <ExtraViewer v-if="viewing" :id="id" v-model:index="viewing.index" :files="viewing.files" @close="viewing = null" @download="download" />
  </section>
</template>
